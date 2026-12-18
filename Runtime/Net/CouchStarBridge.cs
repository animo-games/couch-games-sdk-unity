using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Animo.CouchGames.Net
{
    /// <summary>
    /// The calls a star in another runtime answers. In a Unity WebGL build
    /// they reach the web SDK's star in the page (CouchGamesStar.jspre, through
    /// CouchGamesUnity.jslib); a test can answer them itself.
    ///
    /// Calls go one way. What the star reports back waits in a queue that
    /// <see cref="Drain"/> returns as JSON: a list of
    /// <c>[handle, kind, ...]</c> items, where kind is <c>envelope</c>
    /// (sender, frame JSON), <c>ready</c> / <c>lost</c> (peer),
    /// <c>gap</c> (peer, reason), <c>started</c> (ok, error), or, with handle
    /// 0, <c>probe</c> (id, ok, reason).
    /// </summary>
    public interface IStarNative
    {
        /// <summary>Why this player can't run a star, or ''.</summary>
        string Unavailable();
        int Create(string rosterJson, double nowMs);
        void Roster(int handle, string rosterJson);
        void Start(int handle);
        /// <summary>peer '' sends to the authority (the host).</summary>
        bool Send(int handle, string peer, string frameJson);
        string Connected(int handle);
        void Poll(int handle, double nowMs);
        void Close(int handle);
        void Probe(int id, int timeoutMs);
        /// <summary>Everything queued since the last drain, or '' / null when nothing is.</summary>
        string Drain();
    }

    /// <summary>
    /// <see cref="ISessionWebRtc"/> over a star that lives behind
    /// <see cref="IStarNative"/>: the session driver's way to WebRTC in a Unity
    /// WebGL build. <see cref="Drain"/> must run every frame, before the
    /// session polls, to hand the star's news to the driver.
    /// </summary>
    public sealed class CouchStarBridge : ISessionWebRtc
    {
        private readonly IStarNative native;
        private readonly Dictionary<int, BridgedStar> stars = new Dictionary<int, BridgedStar>();
        private readonly Dictionary<int, TaskCompletionSource<KeyValuePair<bool, string>>> probes =
            new Dictionary<int, TaskCompletionSource<KeyValuePair<bool, string>>>();
        private int nextProbe = 1;

        public CouchStarBridge(IStarNative native)
        {
            this.native = native ?? throw new ArgumentNullException(nameof(native));
        }

        public string UnavailableReason() => native.Unavailable() ?? CouchLobbySession.ErrorNoWebRtc;

        public ISessionStar CreateStar(INetLobby lobby, Func<long> clock)
        {
            var star = new BridgedStar(this, lobby);
            star.Handle = native.Create(RosterJson(lobby), clock());
            if (star.Handle > 0) stars[star.Handle] = star;
            return star;
        }

        public Task<KeyValuePair<bool, string>> Probe(int timeoutMs)
        {
            var id = nextProbe++;
            var done = new TaskCompletionSource<KeyValuePair<bool, string>>();
            probes[id] = done;
            native.Probe(id, timeoutMs);
            return done.Task;
        }

        /// <summary>Hands everything the star queued to the driver. Run every frame.</summary>
        public void Drain()
        {
            var json = native.Drain();
            if (string.IsNullOrEmpty(json)) return;
            if (!CouchJson.TryParse(json, out var parsed) || !(parsed is List<object> items))
            {
                CouchNetLog.Warn?.Invoke("CouchGames star: unreadable news from the page: " + json);
                return;
            }
            foreach (var raw in items)
            {
                if (!(raw is List<object> item) || item.Count < 2) continue;
                var handle = (int)CouchJson.Trunc(item[0]);
                var kind = item[1] as string ?? "";
                if (handle == 0)
                {
                    if (kind == "probe" && item.Count >= 5 && probes.TryGetValue((int)CouchJson.Trunc(item[2]), out var probe))
                    {
                        probes.Remove((int)CouchJson.Trunc(item[2]));
                        probe.TrySetResult(new KeyValuePair<bool, string>(item[3] is bool ok && ok, item[4] as string ?? ""));
                    }
                    continue;
                }
                if (stars.TryGetValue(handle, out var star)) star.Deliver(kind, item);
            }
        }

        internal static string RosterJson(INetLobby lobby)
        {
            return CouchJson.Stringify(new Dictionary<string, object>
            {
                ["isHost"] = lobby.IsHost(),
                ["me"] = RowJson(lobby.Me()),
                ["host"] = RowJson(lobby.Host()),
            });
        }

        private static object RowJson(CouchRow row)
        {
            if (row == null) return null;
            return new Dictionary<string, object>
            {
                ["userId"] = row.UserId,
                ["username"] = row.Username,
                ["role"] = row.Role,
                ["controllerSlot"] = (double)row.ControllerSlot,
                ["status"] = row.Status,
            };
        }

        private sealed class BridgedStar : ISessionStar
        {
            private readonly CouchStarBridge bridge;
            private readonly INetLobby lobby;
            private readonly CouchSignal<CouchEnvelope, string> envelope = new CouchSignal<CouchEnvelope, string>("star envelope");
            private readonly CouchSignal<string, string> gap = new CouchSignal<string, string>("star gap");
            private readonly CouchSignal<string> ready = new CouchSignal<string>("star peer ready");
            private readonly CouchSignal<string> lost = new CouchSignal<string>("star peer lost");
            private TaskCompletionSource<KeyValuePair<bool, string>> starting;
            private bool closed;
            internal int Handle;

            internal BridgedStar(CouchStarBridge bridge, INetLobby lobby)
            {
                this.bridge = bridge;
                this.lobby = lobby;
            }

            private IStarNative Native => bridge.native;

            public Task<KeyValuePair<bool, string>> Start()
            {
                if (Handle <= 0 || closed) return Task.FromResult(new KeyValuePair<bool, string>(false, Handle <= 0 ? CouchLobbySession.ErrorNoWebRtc : "closed"));
                if (starting != null) return Task.FromResult(new KeyValuePair<bool, string>(false, "already-started"));
                starting = new TaskCompletionSource<KeyValuePair<bool, string>>();
                Native.Roster(Handle, RosterJson(lobby));
                Native.Start(Handle);
                return starting.Task;
            }

            internal void Deliver(string kind, List<object> item)
            {
                if (closed) return;
                string At(int i) => item.Count > i ? item[i] as string ?? "" : "";
                switch (kind)
                {
                    case "envelope":
                        if (!CouchJson.TryParse(At(3), out var frame)) return;
                        var decoded = CouchEnvelope.FromJsonFrame(frame, out var error);
                        if (decoded == null)
                        {
                            CouchNetLog.Warn?.Invoke($"CouchGames star: dropped a frame from {At(2)}: {error}");
                            return;
                        }
                        envelope.Emit(decoded, At(2));
                        break;
                    case "ready": ready.Emit(At(2)); break;
                    case "lost": lost.Emit(At(2)); break;
                    case "gap": gap.Emit(At(2), At(3)); break;
                    case "started":
                        var ok = item.Count > 2 && item[2] is bool b && b;
                        starting?.TrySetResult(new KeyValuePair<bool, string>(ok, At(3)));
                        break;
                }
            }

            private bool Send(string peer, CouchEnvelope env)
            {
                if (closed || Handle <= 0) return false;
                return Native.Send(Handle, peer, CouchJson.Stringify(CouchEnvelope.ToJsonFrame(env)));
            }

            public bool SendToAuthority(CouchEnvelope env) => Send("", env);
            public bool SendToPeer(string peerId, CouchEnvelope env) => !string.IsNullOrEmpty(peerId) && Send(peerId, env);
            public Action OnEnvelope(Action<CouchEnvelope, string> handler) => envelope.On(handler);
            public Action OnTransportGap(Action<string, string> handler) => gap.On(handler);
            public Action OnPeerReady(Action<string> handler) => ready.On(handler);
            public Action OnPeerLost(Action<string> handler) => lost.On(handler);

            public IReadOnlyList<string> ConnectedPeers()
            {
                var peers = new List<string>();
                if (closed || Handle <= 0) return peers;
                if (CouchJson.TryParse(Native.Connected(Handle), out var parsed) && parsed is List<object> list)
                    foreach (var p in list) if (p is string s) peers.Add(s);
                return peers;
            }

            public void Poll(long nowMs)
            {
                if (closed || Handle <= 0) return;
                Native.Roster(Handle, RosterJson(lobby));
                Native.Poll(Handle, nowMs);
            }

            public void Close()
            {
                if (closed) return;
                closed = true;
                if (Handle > 0)
                {
                    bridge.stars.Remove(Handle);
                    Native.Close(Handle);
                }
                starting?.TrySetResult(new KeyValuePair<bool, string>(false, "closed"));
                envelope.Clear();
                gap.Clear();
                ready.Clear();
                lost.Clear();
            }
        }
    }
}
