using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Animo.CouchGames.Net
{
    /// <summary>A WebRTC star the driver can start.</summary>
    public interface ISessionStar : IRouteWire
    {
        /// <summary>Joins signaling; the error is '' on success.</summary>
        Task<KeyValuePair<bool, string>> Start();
    }

    /// <summary>How the driver reaches WebRTC. Unity's WebGL player has none of its own: a WebGL build uses <see cref="CouchStarBridge"/> over the web SDK's star in the page.</summary>
    public interface ISessionWebRtc
    {
        /// <summary>Why this player can't run a star ('' when it can).</summary>
        string UnavailableReason();
        ISessionStar CreateStar(INetLobby lobby, Func<long> clock);
        /// <summary>The preflight probe: ok, and the reason when not.</summary>
        Task<KeyValuePair<bool, string>> Probe(int timeoutMs);
    }

    /// <summary>The options of <see cref="CouchLobbySession.Start"/>.</summary>
    public sealed class LobbySessionOptions
    {
        /// <summary>
        /// <c>routed</c> (default): WebRTC per guest, the lobby tunnel for a
        /// guest who can't use it. <c>lobby</c>: everyone on the lobby tunnel.
        /// Every player in a lobby must pass the same value.
        /// </summary>
        public string Transport = CouchLobbySession.TransportRouted;
        /// <summary>Refuse a player who can't use WebRTC instead of tunnelling them.</summary>
        public bool RequireDatagram;
        /// <summary>How long the host's first session start waits for every guest to be routed, in ms.</summary>
        public int ReadyTimeoutMs = CouchLobbySession.ReadyTimeoutDefaultMs;
        /// <summary>The WebRTC preflight probe's bound, in ms; 0 skips it.</summary>
        public int ProbeTimeoutMs = 5000;
        /// <summary>Host: the whole world, sent on session start and to each guest that says hello.</summary>
        public Func<Dictionary<string, object>> Snapshot;
        /// <summary>maxInputPlayers, intentHoldMs and the other limits.</summary>
        public SessionPolicy Policy;
        /// <summary>A host whose last guest leaves keeps its session and world. Needs Policy.MaxInputPlayers &gt; 1.</summary>
        public bool DropIn;
        /// <summary>Pause while a player the game needs is missing (<see cref="CouchLobbySession.PauseChanged"/>).</summary>
        public bool PauseOnDrop;
    }

    /// <summary>The session's wire over the lobby tunnel, with link resets from the connection.</summary>
    public sealed class CouchLobbyTransport : ISessionTransport, IRouteWire
    {
        private readonly INetLobby lobby;
        private readonly HashSet<string> warned = new HashSet<string>();
        private readonly List<Action> off = new List<Action>();
        private readonly CouchSignal<CouchEnvelope, string> envelopeSignal = new CouchSignal<CouchEnvelope, string>("envelope");
        private readonly CouchSignal<string, string> gapSignal = new CouchSignal<string, string>("transportGap");

        public CouchLobbyTransport(INetLobby lobby, CouchConnection connection)
        {
            this.lobby = lobby;
            off.Add(lobby.OnAny((name, data, sender) =>
            {
                if (name == CouchLobbyEvents.Net) Receive(data, sender);
            }));
            // One resync per return (rule 6.1): the connection already dedupes the roster and the reserved events.
            off.Add(connection.ResyncNeeded.On((id, reason) => gapSignal.Emit(id, reason)));
        }

        private void Receive(object data, string sender)
        {
            var envelope = CouchEnvelope.FromJsonFrame(data, out var error);
            if (envelope == null)
            {
                // A hostile or broken peer must not fill the log: once per kind of error.
                if (warned.Add(error))
                {
                    var line = $"CouchGames SDK: dropped a session frame from {sender}: {error}";
                    if (error == "oversized-body") CouchNetLog.E(line);
                    else CouchNetLog.W(line);
                }
                return;
            }
            envelopeSignal.Emit(envelope, sender);
        }

        private bool Send(CouchEnvelope envelope, CouchTarget target) => lobby.SendNet(CouchEnvelope.ToJsonFrame(envelope), target);

        /// <summary>The host never sends to itself: false.</summary>
        public bool SendToAuthority(CouchEnvelope envelope) => !lobby.IsHost() && Send(envelope, CouchTarget.Host);
        public bool SendToPeer(string peerId, CouchEnvelope envelope) => Send(envelope, CouchTarget.Player(peerId));
        public bool Broadcast(CouchEnvelope envelope) => Send(envelope, null);
        public Action OnEnvelope(Action<CouchEnvelope, string> handler) => envelopeSignal.On(handler);
        public Action OnTransportGap(Action<string, string> handler) => gapSignal.On(handler);
        public Action OnPeerReady(Action<string> handler) => null;
        public Action OnPeerLost(Action<string> handler) => null;
        public IReadOnlyList<string> ConnectedPeers() => new string[0];
        public void Poll(long nowMs) { }

        public void Close()
        {
            foreach (var o in off) o();
            off.Clear();
        }
    }

    /// <summary>
    /// The standard driver for host-authoritative games. A port of the web
    /// SDK's CouchLobbySession (packages/couch-sdk src/net/lobby-session.ts),
    /// itself a port of the Godot SDK's (core/lobby_session.gd).
    ///
    /// It owns a <see cref="CouchSession"/> over the lobby, reports it to the
    /// <see cref="CouchConnection"/> (started, world arrived, stopped),
    /// re-evaluates on every roster change, and applies the baseline rules:
    /// the host sends the whole world from <c>Snapshot</c> when its session
    /// starts and to each guest that says hello, so a guest that comes back is
    /// always resynced.
    ///
    /// A snapshot's body on the wire is the driver's frame around the game's:
    /// <c>{couch: "world", body}</c> for the whole world, <c>{couch: "update",
    /// body}</c> for what the game sends beside its Snapshot, <c>{couch:
    /// "none"}</c> from a host with no Snapshot. A guest's session is without a
    /// world until one of its own epoch arrives: until then nothing is
    /// delivered, the connection is syncing, and the guest asks by saying hello
    /// again, <see cref="BaselineAskLimit"/> times, each wait twice the last;
    /// then the connection ends connection-lost.
    ///
    /// Time: call <see cref="Poll"/> with one clock, in ms, every frame or so.
    /// </summary>
    public sealed class CouchLobbySession
    {
        public const string TransportRouted = "routed";
        public const string TransportLobby = "lobby";
        public const string ErrorNoWebRtc = "no-webrtc-implementation";
        public const string ErrorWebRtcBlocked = "webrtc-blocked";
        public const string ErrorUnknownPreference = "unknown-preference";
        public const string ErrorStartFailed = "start-failed";
        /// <summary>How long a guest without the host's world waits before it asks for it, in ms. Each later wait is twice the last.</summary>
        public const int BaselineAskFirstMs = 500;
        /// <summary>How many times it asks. One more wait without the world and the connection ends connection-lost: 63.5 s after the session started.</summary>
        public const int BaselineAskLimit = 6;
        public const int ReadyTimeoutDefaultMs = 5000;
        public const string PauseReconnecting = "reconnecting";
        public const string PausePlayerAway = "player-away";

        private const string Frame = "couch";
        private const string FrameWorld = "world";
        private const string FrameUpdate = "update";
        private const string FrameNone = "none";

        private enum PhaseName { Idle, Picking, Running, Turning }

        private sealed class Waiter
        {
            private readonly TaskCompletionSource<bool> source = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task Task => source.Task;
            public void Done() => source.TrySetResult(true);
        }

        private sealed class Pick
        {
            public LobbySessionOptions Options;
            public bool? AsHost;
            public ISessionStar Star;
            public Waiter Waiter;
            public bool Asked;
        }

        private sealed class Phase
        {
            public PhaseName Name;
            public Pick Pick;
            public bool? AsHost;
        }

        private sealed class Syncing
        {
            public CouchSession Session;
            public int Asks;
            public long AtMs;
            public bool Quiet;
        }

        private static readonly Phase Idle = new Phase { Name = PhaseName.Idle };

        private readonly INetLobby lobby;
        private readonly CouchConnection connection;
        private readonly ISessionWebRtc webrtc;
        private CouchSession session;
        private ISessionTransport transport;
        private string kind = "";
        private Phase phase = Idle;
        private Syncing syncing;
        private bool waitingReady;
        private long readyDeadline;
        private bool reroutePending;
        private List<Action> off = new List<Action>();
        private LobbySessionOptions options = new LobbySessionOptions();
        private long now;
        private bool polled;
        private bool paused;
        private string pauseReason = "";
        private bool warnedNoSnapshot;
        private bool attached;
        private bool available;
        private bool telling;
        private LobbySessionOptions queuedOptions;
        /// <summary>The counts the last session let go of kept for its host (rule 6.restart.1), for the next one.</summary>
        private KeyValuePair<string, Dictionary<string, long>>? carried;
        private Waiter queuedWaiter;

        public readonly CouchSignal<long, bool, int, string, string> Started = new CouchSignal<long, bool, int, string, string>("started");
        public readonly CouchSignal<string> Stopped = new CouchSignal<string>("stopped");
        public readonly CouchSignal<string> HelloReceived = new CouchSignal<string>("helloReceived");
        public readonly CouchSignal<Dictionary<string, object>, string> IntentReceived = new CouchSignal<Dictionary<string, object>, string>("intentReceived");
        public readonly CouchSignal<Dictionary<string, object>, string> InputReceived = new CouchSignal<Dictionary<string, object>, string>("inputReceived");
        public readonly CouchSignal<Dictionary<string, object>> SnapshotReceived = new CouchSignal<Dictionary<string, object>>("snapshotReceived");
        public readonly CouchSignal<string, string, long> SequenceGap = new CouchSignal<string, string, long>("sequenceGap");
        public readonly CouchSignal<string, string> TransportGap = new CouchSignal<string, string>("transportGap");
        public readonly CouchSignal<string, string> Rejected = new CouchSignal<string, string>("rejected");
        public readonly CouchSignal<string, int> PlayerJoined = new CouchSignal<string, int>("playerJoined");
        public readonly CouchSignal<string, int> PlayerLeft = new CouchSignal<string, int>("playerLeft");
        public readonly CouchSignal<int, int> LocalSlotChanged = new CouchSignal<int, int>("localSlotChanged");
        public readonly CouchSignal<int, string> HeldIntentsDropped = new CouchSignal<int, string>("heldIntentsDropped");
        public readonly CouchSignal<string, object, string> StateReceived = new CouchSignal<string, object, string>("stateReceived");
        public readonly CouchSignal<string> StateConfirmed = new CouchSignal<string>("stateConfirmed");
        public readonly CouchSignal<string, object> StateReplayed = new CouchSignal<string, object>("stateReplayed");
        public readonly CouchSignal<int, string> StateMovesDropped = new CouchSignal<int, string>("stateMovesDropped");
        /// <summary>PauseOnDrop only: paused, and why (reconnecting or player-away; '' when resumed).</summary>
        public readonly CouchSignal<bool, string> PauseChanged = new CouchSignal<bool, string>("pauseChanged");
        /// <summary>This player can't play on this transport. Nothing runs after it.</summary>
        public readonly CouchSignal<string> TransportRefused = new CouchSignal<string>("transportRefused");

        public CouchLobbySession(INetLobby lobby, CouchConnection connection, ISessionWebRtc webrtc = null)
        {
            this.lobby = lobby;
            this.connection = connection;
            this.webrtc = webrtc;
            // Registered here, before the game can listen to the connection: its ended handlers then find the session already stopped.
            connection.StateChanged.On((_, __) => OnConnectionState());
            // And told stopped once every handler has heard ended.
            connection.AfterEnded(() =>
            {
                var current = session;
                if (current != null && connection.State == CouchConnectionWords.StateEnded) Tell(() => current.Stop(EndReasonOr()));
            });
        }

        private string EndReasonOr() => connection.EndReason != "" ? connection.EndReason : "ended";

        private void OnConnectionState()
        {
            var current = session;
            if (current == null || connection.State != CouchConnectionWords.StateEnded) return;
            var reason = EndReasonOr();
            current.DropUnconfirmedState(reason);
            current.Halt(reason);
        }

        private void Tell(Action fn)
        {
            var outer = telling;
            telling = true;
            try
            {
                fn();
            }
            finally
            {
                telling = outer;
            }
            if (outer || queuedWaiter == null) return;
            var queued = queuedWaiter;
            var queuedWith = queuedOptions;
            queuedWaiter = null;
            queuedOptions = null;
            Start(queuedWith).ContinueWith(_ => queued.Done(), TaskContinuationOptions.ExecuteSynchronously);
        }

        /// <summary>The transport in use; null before Start and after Stop.</summary>
        public ISessionTransport Transport => transport;
        /// <summary><c>routed</c> or <c>lobby</c> while running, else ''.</summary>
        public string TransportKind => transport != null ? kind : "";
        /// <summary>The running CouchSession, for finer control; null before Start and after Stop.</summary>
        public CouchSession Session => session;
        public bool Active => session?.Active ?? false;
        public bool IsHost => Active && session.IsHost;
        /// <summary>This player is a guest in another player's room, as the lobby says its role is.</summary>
        public bool IsGuest => lobby.IsAvailable() && lobby.Me()?.Role == "guest";
        public bool Paused => paused;
        public string PauseReason => pauseReason;

        /// <summary>
        /// Starts driving a session over the lobby. Does nothing if one is
        /// running or starting. A refusal is reported on
        /// <see cref="TransportRefused"/> and nothing starts. The session reads
        /// the roster from the next <see cref="Poll"/> on.
        /// </summary>
        public Task Start(LobbySessionOptions startOptions = null)
        {
            startOptions = startOptions ?? new LobbySessionOptions();
            if (telling)
            {
                if (queuedWaiter == null)
                {
                    queuedWaiter = new Waiter();
                    queuedOptions = startOptions;
                }
                return queuedWaiter.Task;
            }
            var ended = connection.State == CouchConnectionWords.StateEnded;
            if (phase.Name == PhaseName.Picking)
            {
                if (ended) phase.Pick.Asked = true;
                return phase.Pick.Waiter.Task;
            }
            if (phase.Name == PhaseName.Running)
            {
                if (!ended) return Task.CompletedTask;
                End(connection.EndReason);
                if (phase.Name != PhaseName.Idle) return phase.Name == PhaseName.Picking ? phase.Pick.Waiter.Task : Task.CompletedTask;
            }
            return Begin(startOptions, new Waiter(), connection.State == CouchConnectionWords.StateEnded).Task;
        }

        private void Enter(Phase next)
        {
            var prev = phase;
            phase = next;
            if (prev.Name != PhaseName.Picking) return;
            var pick = prev.Pick;
            pick.Star?.Close();
            pick.Star = null;
            if (next.Name != PhaseName.Picking || next.Pick.Waiter != pick.Waiter) pick.Waiter.Done();
        }

        private bool IsCurrent(Pick pick) => phase.Name == PhaseName.Picking && phase.Pick == pick;

        private Waiter Begin(LobbySessionOptions startOptions, Waiter wait, bool asked)
        {
            var pick = new Pick { Options = startOptions, Waiter = wait, Asked = asked };
            options = startOptions;
            Enter(new Phase { Name = PhaseName.Picking, Pick = pick });
            Choose(pick);
            return wait;
        }

        private void Choose(Pick pick)
        {
            var pickOptions = pick.Options;
            var transportKind = pickOptions.Transport ?? TransportRouted;
            Func<CouchLobbyTransport> tunnel = () => new CouchLobbyTransport(lobby, connection);
            if (transportKind == TransportLobby)
            {
                Bind(pick, tunnel, transportKind);
                return;
            }
            if (transportKind != TransportRouted)
            {
                Refuse(pick, $"{ErrorUnknownPreference}:{transportKind}");
                return;
            }
            pick.AsHost = lobby.IsHost();
            Func<ISessionStar, string, Func<ISessionTransport>> routed = (star, reason) => () =>
                new CouchRoutedTransport(lobby, tunnel(), star, star != null, reason, pickOptions.RequireDatagram);
            var unavailable = webrtc != null ? webrtc.UnavailableReason() : ErrorNoWebRtc;
            if (!string.IsNullOrEmpty(unavailable))
            {
                if (pickOptions.RequireDatagram)
                {
                    Refuse(pick, unavailable);
                    return;
                }
                Bind(pick, routed(null, unavailable), transportKind);
                return;
            }
            RunStar(pick, routed, transportKind);
        }

        private async void RunStar(Pick pick, Func<ISessionStar, string, Func<ISessionTransport>> routed, string transportKind)
        {
            try
            {
                var started = await StartStar(pick);
                if (!IsCurrent(pick)) return;
                if (RoleMoved())
                {
                    Repick();
                    return;
                }
                if (started.Key == null && pick.Options.RequireDatagram)
                {
                    Refuse(pick, started.Value);
                    return;
                }
                Bind(pick, routed(started.Key, started.Value), transportKind);
            }
            catch (Exception err)
            {
                CouchNetLog.E($"CouchGames SDK: the session could not be bound: {err}");
                if (IsCurrent(pick)) Refuse(pick, ErrorStartFailed);
            }
        }

        private async Task<KeyValuePair<ISessionStar, string>> StartStar(Pick pick)
        {
            KeyValuePair<ISessionStar, string> Without(string reason)
            {
                pick.Star?.Close();
                pick.Star = null;
                return new KeyValuePair<ISessionStar, string>(null, reason);
            }
            try
            {
                var star = pick.Star = webrtc.CreateStar(lobby, () => polled ? now : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                var res = await star.Start();
                if (!IsCurrent(pick)) return Without("stopped");
                if (!res.Key) return Without(string.IsNullOrEmpty(res.Value) ? ErrorStartFailed : res.Value);
                if (pick.Options.ProbeTimeoutMs > 0)
                {
                    var probe = await webrtc.Probe(pick.Options.ProbeTimeoutMs);
                    if (!IsCurrent(pick)) return Without("stopped");
                    if (!probe.Key) return Without($"{ErrorWebRtcBlocked}:{probe.Value}");
                }
                return new KeyValuePair<ISessionStar, string>(star, "");
            }
            catch (Exception err)
            {
                CouchNetLog.W($"CouchGames SDK: WebRTC could not start: {err}");
                return Without(ErrorStartFailed);
            }
        }

        private void Refuse(Pick pick, string error)
        {
            if (!IsCurrent(pick)) return;
            Enter(Idle);
            CouchNetLog.E($"CouchGames SDK: the session can't start: {error}");
            TransportRefused.Emit(error);
        }

        private static bool IsWorld(Dictionary<string, object> wire) => Unframe(wire).Key == FrameWorld;

        /// <summary>Reads the driver's frame off a snapshot's body. A body with none is delivered as it is, and is no world.</summary>
        private static KeyValuePair<string, Dictionary<string, object>> Unframe(Dictionary<string, object> wire)
        {
            wire.TryGetValue(Frame, out var frameKind);
            if ((frameKind as string) == FrameNone) return new KeyValuePair<string, Dictionary<string, object>>(FrameNone, new Dictionary<string, object>());
            wire.TryGetValue("body", out var body);
            if (((frameKind as string) == FrameWorld || (frameKind as string) == FrameUpdate) && body is Dictionary<string, object> map) return new KeyValuePair<string, Dictionary<string, object>>((string)frameKind, map);
            return new KeyValuePair<string, Dictionary<string, object>>(FrameUpdate, wire);
        }

        private void Bind(Pick pick, Func<ISessionTransport> make, string transportKind)
        {
            var pickOptions = pick.Options;
            if (EndedUnder()) return;
            connection.RestartForSession();
            if (!IsCurrent(pick)) return;
            if (RoleMoved())
            {
                Repick();
                return;
            }
            var policy = (pickOptions.Policy ?? new SessionPolicy()).Clone();
            policy.IsWorld = IsWorld;
            if (pickOptions.DropIn)
            {
                if (policy.MaxInputPlayers <= 1) CouchNetLog.W("CouchGames SDK: DropIn needs Policy.MaxInputPlayers > 1; a host left alone will still stop");
                policy.DropIn = true;
            }
            pick.Star = null; // the transport's from here
            var made = make();
            var current = new CouchSession(lobby, made, policy);
            // A guest that starts again in the same room numbers on from where its last session left off.
            current.CarryCounts(carried);
            connection.RequireDatagram = pickOptions.RequireDatagram;
            transport = made;
            kind = transportKind;
            session = current;
            current.HelloReceived.On(a => HelloReceived.Emit(a));
            current.IntentReceived.On((a, b) => IntentReceived.Emit(a, b));
            current.InputReceived.On((a, b) => InputReceived.Emit(a, b));
            current.SequenceGap.On((a, b, c) => SequenceGap.Emit(a, b, c));
            current.TransportGap.On((a, b) => TransportGap.Emit(a, b));
            current.Rejected.On((a, b) => Rejected.Emit(a, b));
            current.LocalSlotChanged.On((a, b) => LocalSlotChanged.Emit(a, b));
            current.HeldIntentsDropped.On((a, b) => HeldIntentsDropped.Emit(a, b));
            current.StateReceived.On((a, b, c) => StateReceived.Emit(a, b, c));
            current.StateConfirmed.On(a => StateConfirmed.Emit(a));
            current.StateReplayed.On((a, b) => StateReplayed.Emit(a, b));
            current.StateMovesDropped.On((a, b) => StateMovesDropped.Emit(a, b));
            // Guest: the host's world that arrived while this session was not running (before the host's hello), and its epoch.
            long earlyEpoch = 0;
            Dictionary<string, object> earlyWorld = null;
            var told = 0;
            current.Started.On((epoch, isHost, slot, peerId, peerName) =>
            {
                var world = earlyWorld != null && earlyEpoch == epoch ? earlyWorld : null;
                earlyWorld = null;
                if (session != current) return;
                syncing = isHost ? null : new Syncing { Session = current, Asks = 0, AtMs = now + BaselineAskFirstMs, Quiet = false };
                bool StillCurrent() => session == current && current.Active && current.Epoch == epoch;
                connection.SessionStarted(isHost ? new SessionStart { IsHost = true } : new SessionStart { IsHost = false, AuthorityId = peerId, AuthorityName = peerName });
                if (!StillCurrent()) return;
                Started.Emit(epoch, isHost, slot, peerId, peerName);
                if (!StillCurrent()) return;
                if (isHost) SendWorld("");
                if (world != null)
                {
                    TakeSnapshot(current, FrameWorld, world);
                    if (StillCurrent()) current.WorldDelivered();
                }
            });
            current.Stopped.On(reason =>
            {
                earlyWorld = null;
                if (syncing?.Session == current) syncing = null;
                var before = told;
                Tell(() =>
                {
                    if (session == null || session == current) connection.SessionStopped(reason);
                    if (told > before) return;
                    told += 1;
                    Stopped.Emit(reason);
                });
            });
            current.SnapshotReceived.On(wire =>
            {
                var framed = Unframe(wire);
                if (current.Active)
                {
                    TakeSnapshot(current, framed.Key, framed.Value);
                    return;
                }
                // Of an epoch the session has adopted but not started: its hello is still on the way. A world waits for it.
                if (framed.Key == FrameWorld)
                {
                    earlyEpoch = current.Epoch;
                    earlyWorld = framed.Value;
                }
                else if (framed.Key == FrameUpdate && earlyWorld != null && earlyEpoch == current.Epoch)
                {
                    earlyWorld = null;
                }
            });
            current.HelloReceived.On(SendWorld);
            current.PlayerJoined.On((id, slot) =>
            {
                PlayerJoined.Emit(id, slot);
                UpdatePause();
            });
            current.PlayerLeft.On((id, slot) =>
            {
                PlayerLeft.Emit(id, slot);
                UpdatePause();
            });
            off = new List<Action>
            {
                connection.StateChanged.On((_, __) => UpdatePause()),
                connection.PlayerStateChanged.On((_, __) => UpdatePause()),
            };
            if (made is CouchRoutedTransport routedTransport)
            {
                off.Add(routedTransport.ReroutePending.On(_ => reroutePending = true));
                off.Add(routedTransport.RouteRefused.On(reason => TransportRefused.Emit(reason)));
            }
            waitingReady = true;
            Enter(new Phase { Name = PhaseName.Running, AsHost = pick.AsHost });
            if (polled) Attach();
        }

        private void Attach()
        {
            if (session == null || attached) return;
            attached = true;
            available = lobby.IsAvailable();
            off.Add(lobby.OnPlayersChanged(_ =>
            {
                if (EndedUnder()) return;
                if (RoleMoved()) Repick();
                else if (!waitingReady) session?.Evaluate(now);
            }));
            readyDeadline = now + options.ReadyTimeoutMs;
            CheckReady();
        }

        private void AskForWorld()
        {
            var sync = syncing;
            if (sync == null || sync.Quiet || sync.Session != session || now < sync.AtMs) return;
            if (sync.Asks >= BaselineAskLimit)
            {
                sync.Quiet = true;
                CouchNetLog.W($"CouchGames SDK: the host's world did not arrive in {BaselineAskLimit} asks; the connection is lost");
                connection.Fail();
                return;
            }
            sync.Asks += 1;
            sync.AtMs = now + BaselineAskFirstMs * (1L << sync.Asks);
            sync.Session.HelloAgain();
        }

        private void TakeSnapshot(CouchSession from, string frameKind, Dictionary<string, object> body)
        {
            if (connection.State == CouchConnectionWords.StateEnded) return;
            var sync = syncing?.Session == from ? syncing : null;
            if (frameKind == FrameNone)
            {
                if (sync != null) sync.Quiet = true;
                return;
            }
            if (frameKind == FrameWorld)
            {
                if (sync != null) syncing = null;
                connection.WorldArrived();
                if (session != from || !from.Active) return;
            }
            else if (sync != null)
            {
                return; // a change to a world this session does not have
            }
            SnapshotReceived.Emit(body);
        }

        private void CheckReady()
        {
            if (!waitingReady || session == null) return;
            if (transport is CouchRoutedTransport routedTransport && !routedTransport.IsReady() && now < readyDeadline) return;
            waitingReady = false;
            session.Evaluate(now);
        }

        private bool RoleMoved()
        {
            bool? asHost = phase.Name == PhaseName.Picking ? phase.Pick.AsHost : phase.Name == PhaseName.Running ? phase.AsHost : null;
            if (asHost == null) return false;
            return CouchSession.IsHostNow(lobby, phase.Name == PhaseName.Running && asHost.Value) != asHost.Value;
        }

        private void Repick()
        {
            if (phase.Name == PhaseName.Picking)
            {
                Begin(phase.Pick.Options, phase.Pick.Waiter, phase.Pick.Asked);
                return;
            }
            if (phase.Name != PhaseName.Running) return;
            var repickOptions = options;
            var turning = new Phase { Name = PhaseName.Turning };
            LeaveRunning("role-changed", turning);
            if (phase == turning) Begin(repickOptions, new Waiter(), false);
        }

        private void ApplyReroutes()
        {
            if (session == null || !(transport is CouchRoutedTransport routedTransport)) return;
            session.Stop("reroute");
            routedTransport.ApplyPendingReroutes();
            if (!waitingReady) session?.Evaluate(now);
        }

        /// <summary>Ends the session, and the connection with left (an ended connection keeps its end). Safe to call again.</summary>
        public void Stop()
        {
            queuedWaiter?.Done();
            queuedWaiter = null;
            queuedOptions = null;
            End("stopped");
        }

        private static void CloseTransport(ISessionTransport wire)
        {
            if (wire is CouchRoutedTransport routedWire) routedWire.Close();
            else (wire as IRouteWire)?.Close();
        }

        private static void PollTransport(ISessionTransport wire, long nowMs)
        {
            if (wire is CouchRoutedTransport routedWire) routedWire.Poll(nowMs);
            else (wire as IRouteWire)?.Poll(nowMs);
        }

        private bool EndedUnder()
        {
            if (connection.State != CouchConnectionWords.StateEnded) return false;
            if (phase.Name != PhaseName.Running && !(phase.Name == PhaseName.Picking && !phase.Pick.Asked)) return false;
            End(connection.EndReason);
            return true;
        }

        private void End(string reason)
        {
            if (phase.Name == PhaseName.Idle) return;
            if (phase.Name == PhaseName.Running)
            {
                LeaveRunning(reason, Idle);
                return;
            }
            Enter(Idle);
            if (reason == "stopped") connection.EndForSession();
        }

        private void LeaveRunning(string reason, Phase next)
        {
            var current = session;
            foreach (var o in off) o();
            off = new List<Action>();
            attached = false;
            session = null;
            CloseTransport(transport);
            transport = null;
            waitingReady = false;
            reroutePending = false;
            syncing = null;
            Enter(next);
            Tell(() =>
            {
                if (reason == "stopped") connection.EndForSession();
                SetPause("");
                current.Close();
                current.Stop(reason);
                carried = current.Counts();
            });
        }

        /// <summary>Runs the hello retries, the world asks and the hold timers. Use one clock for every call.</summary>
        public void Poll(long nowMs)
        {
            now = nowMs;
            polled = true;
            EndedUnder();
            if (RoleMoved()) Repick();
            if (session == null) return;
            PollTransport(transport, nowMs);
            if (session == null) return;
            if (!attached)
            {
                Attach();
            }
            else if (lobby.IsAvailable() != available)
            {
                available = !available;
                if (!waitingReady) session.Evaluate(nowMs);
            }
            if (reroutePending)
            {
                reroutePending = false;
                ApplyReroutes();
            }
            CheckReady();
            AskForWorld();
            session?.Poll(nowMs);
            EndedUnder();
        }

        /// <summary>
        /// Host: send a snapshot to every guest. With no Snapshot in the
        /// options each must be the whole world; with one, this is a part or a
        /// change, and a guest gets it only once it has the world.
        /// </summary>
        public bool SendSnapshot(Dictionary<string, object> body)
        {
            if (session == null) return false;
            return session.BroadcastSnapshot(new Dictionary<string, object> { [Frame] = options.Snapshot != null ? FrameUpdate : FrameWorld, ["body"] = body });
        }

        /// <summary>Guest: ask the host to change shared state, once. Held through a short drop.</summary>
        public bool SendIntent(Dictionary<string, object> body) => session?.SendIntent(body) ?? false;
        /// <summary>Guest: input the next one supersedes. Never held.</summary>
        public bool SendInput(Dictionary<string, object> body) => session?.SendInput(body) ?? false;
        /// <summary>Guest: set something with a key where the latest value wins, kept until the host confirms it.</summary>
        public bool SendState(string key, object value) => session?.SendState(key, value) ?? false;
        public bool CancelState(string key) => session?.CancelState(key) ?? false;
        public void CancelAllState() => session?.CancelAllState();
        public Dictionary<string, object> UnconfirmedState() => session?.UnconfirmedState() ?? new Dictionary<string, object>();

        private void SendWorld(string to)
        {
            var current = session;
            if (current == null) return;
            bool SendFrame(Dictionary<string, object> frame) => to == "" ? current.BroadcastSnapshot(frame) : current.SendSnapshotTo(to, frame);
            var snapshot = options.Snapshot;
            if (snapshot == null)
            {
                if (!warnedNoSnapshot)
                {
                    warnedNoSnapshot = true;
                    CouchNetLog.W("CouchGames SDK: the host has no session Snapshot; guests get the world only when the game sends it");
                }
                SendFrame(new Dictionary<string, object> { [Frame] = FrameNone });
                return;
            }
            var world = snapshot();
            if (world == null)
            {
                CouchNetLog.E("CouchGames SDK: the session Snapshot must return an object");
                return;
            }
            SendFrame(new Dictionary<string, object> { [Frame] = FrameWorld, ["body"] = world });
        }

        private void UpdatePause()
        {
            var why = "";
            var current = session;
            if (options.PauseOnDrop && current != null)
            {
                var state = connection.State;
                if (state == CouchConnectionWords.StateReconnecting)
                {
                    why = PauseReconnecting;
                }
                else if (state == CouchConnectionWords.StateLive || state == CouchConnectionWords.StateSyncing)
                {
                    foreach (var pair in current.Slots())
                    {
                        if (pair.Value >= CouchSession.SlotHost && connection.PlayerState(pair.Key) == CouchConnectionWords.PlayerAway)
                        {
                            why = PausePlayerAway;
                            break;
                        }
                    }
                }
            }
            SetPause(why);
        }

        private void SetPause(string why)
        {
            var nowPaused = why != "";
            if (nowPaused == paused && why == pauseReason) return;
            paused = nowPaused;
            pauseReason = why;
            PauseChanged.Emit(nowPaused, why);
        }
    }
}
