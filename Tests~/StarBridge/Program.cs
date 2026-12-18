using System;
using System.Collections.Generic;
using System.Linq;
using Animo.CouchGames.Net;

/// <summary>
/// Checks CouchStarBridge, the seam between the C# session driver and the web
/// SDK's star in a WebGL page, with no browser: a fake IStarNative stands in
/// for CouchGamesStar.jspre (whose own test, WebGL~/star/test.mjs, runs the
/// real star in Chromium). A host and a guest each run a CouchLobbySession
/// over an in-memory lobby, with WebRTC through the bridge, and the checks
/// follow a snapshot and an intent across the star rather than the lobby.
/// </summary>
internal static class Program
{
    private static readonly List<string> Failures = new List<string>();

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) Failures.Add(what);
    }

    private static int Main()
    {
        CouchNetLog.Info = _ => { };
        CouchNetLog.Warn = line => Console.WriteLine("  warn: " + line);
        CouchNetLog.Error = line => Console.WriteLine("  error: " + line);

        BridgeAlone();
        SessionOverTheStar();
        Unavailable();

        if (Failures.Count > 0)
        {
            Console.Error.WriteLine($"STAR_BRIDGE: {Failures.Count} check(s) failed");
            return 1;
        }
        Console.WriteLine("STAR_BRIDGE_OK");
        return 0;
    }

    /// <summary>The bridge's own plumbing: start and probe answers, news, close.</summary>
    private static void BridgeAlone()
    {
        var net = new FakeNet();
        var native = net.Join("host-1");
        var lobby = new MemoryLobby("host-1", net.Rows);
        var bridge = new CouchStarBridge(native);
        var star = bridge.CreateStar(lobby, () => 0);
        Check(native.Roster.Contains("\"isHost\":true") && native.Roster.Contains("\"userId\":\"host-1\""), "bridge: the roster reaches the page");

        var start = star.Start();
        Check(!start.IsCompleted, "bridge: start waits for the page");
        bridge.Drain();
        Check(start.IsCompleted && start.Result.Key, "bridge: start answers once drained");

        var probe = bridge.Probe(1500);
        bridge.Drain();
        Check(probe.IsCompleted && probe.Result.Key && probe.Result.Value == "", "bridge: the probe answers");

        string readyPeer = null, lostPeer = null, gapReason = null;
        star.OnPeerReady(p => readyPeer = p);
        star.OnPeerLost(p => lostPeer = p);
        star.OnTransportGap((p, r) => gapReason = r);
        native.Push(native.Handle, "ready", "guest-1");
        native.Push(native.Handle, "gap", "guest-1", "peer-limit");
        native.Push(native.Handle, "envelope", "guest-1", "{\"v\":9}");
        native.Push(native.Handle, "lost", "guest-1");
        var envelopes = 0;
        star.OnEnvelope((e, s) => envelopes++);
        bridge.Drain();
        Check(readyPeer == "guest-1" && lostPeer == "guest-1" && gapReason == "peer-limit", "bridge: ready, lost and gap arrive");
        Check(envelopes == 0, "bridge: a frame the envelope check refuses is dropped");

        star.Close();
        Check(native.Closed, "bridge: close reaches the page");
        native.Push(native.Handle, "ready", "guest-2");
        readyPeer = null;
        bridge.Drain();
        Check(readyPeer == null, "bridge: nothing arrives after close");
        Check(!star.SendToAuthority(CouchEnvelope.Make(CouchEnvelope.KindIntent, 1, 1, new Dictionary<string, object>())), "bridge: a closed star sends nothing");
    }

    /// <summary>A host and a guest whose session frames ride the star.</summary>
    private static void SessionOverTheStar()
    {
        var net = new FakeNet();
        net.Rows = new List<CouchRow>
        {
            new CouchRow("host-1", "Host", "host", -1),
            new CouchRow("guest-1", "Guest", "guest", 0),
        };
        var sides = new[] { "host-1", "guest-1" }.Select(id =>
        {
            var lobby = new MemoryLobby(id, net.Rows) { Sink = net.LobbySend };
            net.Lobbies[id] = lobby;
            var connection = new CouchConnection();
            var bridge = new CouchStarBridge(net.Join(id));
            var driver = new CouchLobbySession(lobby, connection, bridge);
            return (id, lobby, connection, bridge, driver);
        }).ToArray();
        var (host, guest) = (sides[0], sides[1]);

        var snapshots = new List<Dictionary<string, object>>();
        var intents = new List<string>();
        var refused = new List<string>();
        guest.driver.SnapshotReceived.On(s => snapshots.Add(s));
        host.driver.IntentReceived.On((body, from) => intents.Add(from));
        foreach (var s in sides) s.driver.TransportRefused.On(r => refused.Add($"{s.id}: {r}"));
        var trace = Environment.GetEnvironmentVariable("STAR_TRACE") == "1";
        if (trace)
            foreach (var s in sides)
            {
                s.driver.Started.On((epoch, isHost, slot, a, b) => Console.WriteLine($"  {s.id}: started epoch {epoch} host {isHost} slot {slot} {a} {b}"));
                s.driver.Stopped.On(r => Console.WriteLine($"  {s.id}: stopped {r}"));
                s.connection.StateChanged.On((st, r) => Console.WriteLine($"  {s.id}: connection {st} {r}"));
            }

        long now = 1000;
        void Tick(int times = 1)
        {
            for (var i = 0; i < times; i++)
            {
                now += 50;
                foreach (var s in sides)
                {
                    s.bridge.Drain();
                    s.driver.Poll(now);
                    s.connection.Poll(now);
                }
                net.Flush();
            }
        }

        foreach (var s in sides) s.connection.Bind(s.lobby, platformUi: false);
        Tick();
        var hostStart = host.driver.Start(new LobbySessionOptions { ProbeTimeoutMs = 1500 });
        var guestStart = guest.driver.Start(new LobbySessionOptions { ProbeTimeoutMs = 1500 });
        Tick(40);
        if (trace)
        {
            var field = typeof(CouchLobbySession).GetField("phase", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            foreach (var s in sides)
            {
                var ph = field.GetValue(s.driver);
                Console.WriteLine($"  {s.id}: phase {ph.GetType().GetField("Name").GetValue(ph)}");
            }
            Console.WriteLine($"  starts done: {hostStart.Status} {guestStart.Status}");
        }
        Check(refused.Count == 0, "session: neither side refuses the transport" + (refused.Count > 0 ? $" ({string.Join(", ", refused)})" : ""));
        Check(net.Native("host-1").Starts == 1 && net.Native("guest-1").Starts == 1, "session: each side starts one star");

        var lobbySnapshotsBefore = net.LobbyFrames("snapshot");
        var starSnapshotsBefore = net.StarFrames("snapshot");
        Check(host.driver.SendSnapshot(new Dictionary<string, object> { ["x"] = 3.0 }), "session: the host's snapshot is taken");
        Tick(5);
        Check(snapshots.Count > 0 && snapshots.Last().TryGetValue("x", out var x) && CouchJson.ToDouble(x) == 3, "session: the guest gets the host's world");
        Check(net.StarFrames("snapshot") > starSnapshotsBefore, "session: the snapshot rode the star");
        Check(net.LobbyFrames("snapshot") == lobbySnapshotsBefore, "session: no snapshot rode the lobby");

        Check(guest.driver.SendIntent(new Dictionary<string, object> { ["jump"] = true }), "session: the guest's intent is taken");
        Tick(5);
        Check(intents.Contains("guest-1"), "session: the host gets the guest's intent");
        Check(net.StarFrames("intent") > 0, "session: the intent rode the star");

        guest.driver.Stop();
        Tick(5);
        Check(net.Native("guest-1").Closed, "session: stopping closes the guest's star");
    }

    /// <summary>A page that can't run a star: the guest rides the lobby.</summary>
    private static void Unavailable()
    {
        var net = new FakeNet();
        var native = net.Join("host-1");
        native.Reason = "signaling-unavailable";
        var bridge = new CouchStarBridge(native);
        Check(bridge.UnavailableReason() == "signaling-unavailable", "unavailable: the page's reason reaches the driver");
    }

    /// <summary>Two lobbies and the star's wire, in memory, delivered on Flush.</summary>
    private sealed class FakeNet
    {
        public List<CouchRow> Rows = new List<CouchRow> { new CouchRow("host-1", "Host", "host", -1) };
        public readonly Dictionary<string, MemoryLobby> Lobbies = new Dictionary<string, MemoryLobby>();
        private readonly Dictionary<string, FakeNative> natives = new Dictionary<string, FakeNative>();
        private readonly List<(string from, string to, string eventName, string json)> lobbyQueue = new List<(string, string, string, string)>();
        private readonly List<string> lobbyKinds = new List<string>();
        private readonly List<string> starKinds = new List<string>();

        public FakeNative Join(string id) => natives[id] = new FakeNative(this, id);
        public FakeNative Native(string id) => natives[id];
        public int LobbyFrames(string kind) => lobbyKinds.Count(k => k == kind);
        public int StarFrames(string kind) => starKinds.Count(k => k == kind);

        public void LobbySend(string from, string eventName, object data, CouchTarget target)
        {
            var json = CouchJson.Stringify(data);
            if (Environment.GetEnvironmentVariable("STAR_TRACE") == "1") Console.WriteLine($"  lobby {from} -> {target?.UserId ?? target?.Role ?? "all"}: {eventName} {json}");
            if (eventName == CouchLobbyEvents.Net && data is IDictionary<string, object> frame && frame.TryGetValue("kind", out var kind))
                lobbyKinds.Add(kind as string);
            foreach (var to in Lobbies.Keys.Where(id => id != from))
            {
                if (target?.UserId != null && target.UserId != to) continue;
                if (target?.Role == "host" && Lobbies[to].Me()?.Role != "host") continue;
                lobbyQueue.Add((from, to, eventName, json));
            }
        }

        public bool StarSend(FakeNative from, string peer, string frameJson)
        {
            var to = peer == "" ? Rows.FirstOrDefault(r => r.Role == "host")?.UserId : peer;
            if (to == null || to == from.Id || !natives.TryGetValue(to, out var target) || !target.Up || !from.Up) return false;
            var frame = CouchJson.Parse(frameJson) as Dictionary<string, object>;
            if (frame == null || CouchEnvelope.FromJsonFrame(frame, out _) == null) return false;
            starKinds.Add(frame["kind"] as string);
            target.Push(target.Handle, "envelope", from.Id, frameJson);
            return true;
        }

        /// <summary>Links come up once both ends have started.</summary>
        public void Started(FakeNative native)
        {
            foreach (var other in natives.Values.Where(n => n != native && n.Up))
            {
                native.Push(native.Handle, "ready", other.Id);
                other.Push(other.Handle, "ready", native.Id);
            }
        }

        public IEnumerable<string> UpPeers(FakeNative native) =>
            native.Up ? natives.Values.Where(n => n != native && n.Up).Select(n => n.Id) : Enumerable.Empty<string>();

        public void Closed(FakeNative native)
        {
            foreach (var other in natives.Values.Where(n => n != native && n.Up)) other.Push(other.Handle, "lost", native.Id);
        }

        public void Flush()
        {
            var batch = lobbyQueue.ToList();
            lobbyQueue.Clear();
            foreach (var (from, to, eventName, json) in batch) Lobbies[to].Receive(eventName, CouchJson.Parse(json), from);
        }
    }

    private sealed class FakeNative : IStarNative
    {
        private readonly FakeNet net;
        private readonly List<object> queue = new List<object>();
        public readonly string Id;
        public string Reason = "";
        public string Roster = "";
        public int Handle;
        public int Starts;
        public bool Up;
        public bool Closed;

        public FakeNative(FakeNet net, string id)
        {
            this.net = net;
            Id = id;
        }

        public void Push(params object[] item) => queue.Add(item.ToList());

        public string Unavailable() => Reason;
        public int Create(string rosterJson, double nowMs)
        {
            Roster = rosterJson;
            Closed = false;
            return Handle = Handle + 1;
        }
        void IStarNative.Roster(int handle, string rosterJson) => Roster = rosterJson;
        public void Start(int handle)
        {
            Starts++;
            Up = true;
            Push(handle, "started", true, "");
            net.Started(this);
        }
        public bool Send(int handle, string peer, string frameJson) => handle == Handle && !Closed && net.StarSend(this, peer, frameJson);
        public string Connected(int handle) => CouchJson.Stringify(net.UpPeers(this).Cast<object>().ToList());
        public void Poll(int handle, double nowMs) { }
        public void Close(int handle)
        {
            if (Closed) return;
            Closed = true;
            Up = false;
            net.Closed(this);
        }
        public void Probe(int id, int timeoutMs) => Push(0, "probe", id, true, "");
        public string Drain()
        {
            if (queue.Count == 0) return "";
            var json = CouchJson.Stringify(queue.ToList());
            queue.Clear();
            return json;
        }
    }

    private sealed class MemoryLobby : INetLobby
    {
        private readonly string id;
        private readonly List<CouchRow> rows;
        private readonly List<Action<string, object, string>> eventHandlers = new List<Action<string, object, string>>();
        private readonly List<Action<IReadOnlyList<CouchRow>>> rowHandlers = new List<Action<IReadOnlyList<CouchRow>>>();

        public MemoryLobby(string id, List<CouchRow> rows)
        {
            this.id = id;
            this.rows = rows;
        }

        public bool IsAvailable() => true;
        public IReadOnlyList<CouchRow> Players() => rows.ToList();
        public CouchRow Me() => rows.FirstOrDefault(r => r.UserId == id);
        public CouchRow Host() => rows.FirstOrDefault(r => r.Role == "host");
        public IReadOnlyList<CouchRow> Guests() => rows.Where(r => r.Role == "guest").ToList();
        public bool IsHost() => Me()?.Role == "host";

        public bool SendNet(object data, CouchTarget target)
        {
            Sink?.Invoke(id, CouchLobbyEvents.Net, data, target);
            return true;
        }

        public void Send(string eventName, object data, CouchTarget target) => Sink?.Invoke(id, eventName, data, target);

        public Action<string, string, object, CouchTarget> Sink;

        public Action OnAny(Action<string, object, string> handler)
        {
            eventHandlers.Add(handler);
            return () => eventHandlers.Remove(handler);
        }

        public Action OnPlayersChanged(Action<IReadOnlyList<CouchRow>> handler)
        {
            rowHandlers.Add(handler);
            return () => rowHandlers.Remove(handler);
        }

        public void Receive(string eventName, object data, string sender)
        {
            foreach (var h in eventHandlers.ToArray()) h(eventName, data, sender);
        }
    }
}
