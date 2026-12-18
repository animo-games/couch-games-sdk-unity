using System;
using System.Collections.Generic;

namespace Animo.CouchGames.Net
{
    /// <summary>The link the session sends through. Each send answers whether the link took it.</summary>
    public interface ISessionTransport
    {
        bool SendToAuthority(CouchEnvelope envelope);
        bool SendToPeer(string peerId, CouchEnvelope envelope);
        bool Broadcast(CouchEnvelope envelope);
        Action OnEnvelope(Action<CouchEnvelope, string> handler);
        Action OnTransportGap(Action<string, string> handler);
    }

    /// <summary>The session's limits and choices.</summary>
    public sealed class SessionPolicy
    {
        /// <summary>Guests that may hold an input slot.</summary>
        public int MaxInputPlayers = CouchSession.DefaultMaxInputPlayers;
        /// <summary>How long a guest holds an intent it couldn't send, in ms; 0 holds none.</summary>
        public int IntentHoldMs = CouchSession.IntentHoldDefaultMs;
        /// <summary>The most intents held at once.</summary>
        public int IntentHoldLimit = CouchSession.IntentHoldLimitDefault;
        /// <summary>The most unconfirmed state moves kept.</summary>
        public int StateHoldLimit = CouchSession.StateHoldLimitDefault;
        /// <summary>With more than one slot, a host left alone keeps its session, epoch and world.</summary>
        public bool DropIn;
        /// <summary>Guest: whether a snapshot from the host is its whole world. Default: every snapshot is.</summary>
        public Func<Dictionary<string, object>, bool> IsWorld;

        public SessionPolicy Clone() => (SessionPolicy)MemberwiseClone();
    }

    /// <summary>
    /// The host-authoritative session: a port of the web SDK's CouchSession
    /// (packages/couch-sdk src/net/session.ts), itself a port of the Godot
    /// SDK's (netcode/couch_session.gd), the reference. Read the Godot file's
    /// header for the reasoning behind each rule.
    ///
    /// <list type="bullet">
    /// <item>Epoch: the host mints it (unix ms, rising). A guest adopts any
    /// epoch different from the one it tracks; an active guest that adopts one
    /// stops host-restarted first.</item>
    /// <item>Ready barrier: the host is active the moment it mints; a guest
    /// once the host's hello arrives, and it says its own hello every 500 ms
    /// until then.</item>
    /// <item>Input slots: with one, the host pins one guest and stops
    /// authorized-peer-left when it goes; with more, the slots follow the
    /// roster. Only a guest holds a slot.</item>
    /// <item>Link resets: the host asks the guest for a fresh hello
    /// (handshake-required until then) and sends it the world.</item>
    /// <item>Held intents and state moves wait for the world.</item>
    /// </list>
    ///
    /// Time is explicit: <see cref="Evaluate"/> on every roster change and
    /// <see cref="Poll"/> every frame. Every send answers "accepted for send",
    /// never "delivered".
    /// </summary>
    public sealed class CouchSession
    {
        public const int SlotHost = 0;
        public const int SlotGuest = 1;
        public const int SlotSpectator = -1;

        public const int IntentHoldLimitDefault = 256;
        public const int StateHoldLimitDefault = 4096;
        /// <summary>The largest single state move, in bytes of its JSON.</summary>
        public const int StateMoveMaxBytes = 32768;
        /// <summary>State moves to an envelope; a replay of more is split, in order.</summary>
        public const int StateReplayMaxMoves = 64;
        /// <summary>And bytes of moves to an envelope.</summary>
        public const int StateReplayMaxBytes = 65536;
        public const int DefaultMaxInputPlayers = 1;
        /// <summary>A host answers one guest's hello at most this often.</summary>
        public const int HelloAnswerMinIntervalMs = 250;
        /// <summary>How long state moves wait for the world after a (re)start before going anyway.</summary>
        public const int StateWorldWaitMs = 2000;
        public const int IntentHoldDefaultMs = 3000;
        public static readonly IReadOnlyList<string> HeldIntentDropReasons = new[] { "expired", "host-restarted", "slot-lost" };
        public static readonly IReadOnlyList<string> RefusalReasons = new[] { "handshake-required" };

        private const int HelloRetryMs = 500;
        private const string StopSteamLinkGap = "steam-link-gap";
        private const string StopLinkReset = "link-reset";
        private const int StateReceiveMax = 256;
        private static readonly string[] StateKeptStops = { "host-left", "roster-too-small", "lobby-unavailable" };
        private static readonly string[] LinkResetGaps = { "peer-reconnected", "peer-rejoined", "link-rebuild" };

        private sealed class StateMove
        {
            public object Value;
            public long N;
            public int Size;
        }

        private sealed class HeldIntent
        {
            public Dictionary<string, object> Body;
            public long AtMs;
        }

        private readonly ISessionRoster roster;
        private readonly ISessionTransport transport;
        private readonly Func<long> clock;
        private readonly List<Action> unsubscribe = new List<Action>();
        private readonly int maxInputPlayers;
        private readonly int intentHoldLimit;
        private readonly int intentHoldMs;
        private readonly int stateHoldLimit;
        private readonly bool dropIn;
        private readonly Func<Dictionary<string, object>, bool> isWorld;
        private readonly CouchLeftGame leftGame = new CouchLeftGame();

        private bool baselinePending;
        private int stops;
        private bool closed;
        private string keptHostId;
        private Dictionary<string, long> keptOutSeq;
        private string halted;
        private bool hostless;
        private readonly OrderedSet<string> peerHandshakes = new OrderedSet<string>();
        private bool engaged;
        private bool active;
        private long epoch = CouchEnvelope.UnknownEpoch;
        private bool isHost;
        private int localSlot = SlotSpectator;
        private bool slotLost;
        private string authorizedPeerId = "";
        private string hostId = "";
        private string peerName = "";
        private long lastMintedEpoch;
        private Dictionary<string, long> outSeq = new Dictionary<string, long>();
        private readonly Dictionary<string, ReceiveTracker> trackers = new Dictionary<string, ReceiveTracker>();
        private readonly OrderedMap<string, int> slots = new OrderedMap<string, int>();
        private long now;
        private long nextHelloRetryMs;
        private readonly Dictionary<string, long> lastHelloStateRequestMs = new Dictionary<string, long>();
        private bool warnedReservedKind;
        private readonly List<HeldIntent> heldIntents = new List<HeldIntent>();
        private bool holdOk;
        private readonly OrderedMap<string, StateMove> stateMoves = new OrderedMap<string, StateMove>();
        private long stateSeq;
        private bool stateUnsent;
        private bool stateArmed;
        private bool stateResendDue;
        private string stateHostId = "";
        private long stateDueAtMs;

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

        public CouchSession(ISessionRoster roster, ISessionTransport transport, SessionPolicy policy = null, Func<long> clock = null)
        {
            this.roster = roster;
            this.transport = transport;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            policy = policy ?? new SessionPolicy();
            maxInputPlayers = Math.Max(1, policy.MaxInputPlayers);
            intentHoldLimit = Math.Max(0, policy.IntentHoldLimit);
            intentHoldMs = Math.Max(0, policy.IntentHoldMs);
            stateHoldLimit = Math.Max(0, policy.StateHoldLimit);
            dropIn = policy.DropIn && maxInputPlayers > 1;
            isWorld = policy.IsWorld ?? (_ => true);
            unsubscribe.Add(transport.OnEnvelope(Receive));
            unsubscribe.Add(transport.OnTransportGap(OnTransportGap));
        }

        /// <summary>
        /// Whether the roster makes this player the host. <paramref name="hosting"/>
        /// says it is the host of what runs now, and it stays the host while
        /// the roster names no host.
        /// </summary>
        public static bool IsHostNow(ISessionRoster roster, bool hosting) => roster.IsHost() || (hosting && roster.Host() == null);

        public bool Active => active;
        public long Epoch => epoch;
        public bool IsHost => isHost;
        /// <summary>0 for the host, 1.. for a guest with an input slot, -1 for a spectator.</summary>
        public int LocalSlot => localSlot;
        public string AuthorizedPeerId => authorizedPeerId;
        public int MaxInputPlayers => maxInputPlayers;
        public string HostId => hostId;
        public string PeerName => peerName;
        public int GapCount { get; private set; }
        public int RejectedCount { get; private set; }
        public int HeldIntentCount => heldIntents.Count;
        public int UnconfirmedStateCount => stateMoves.Count;

        /// <summary>A copy of the host-assigned playerId to slot map, in order.</summary>
        public List<KeyValuePair<string, int>> Slots() => slots.PairList();

        /// <summary>Stops listening to the transport. The session sends nothing more.</summary>
        public void Close()
        {
            closed = true;
            foreach (var off in unsubscribe) off();
            unsubscribe.Clear();
        }

        private void NoteHostless()
        {
            var nowHostless = engaged && isHost && roster.Host() == null;
            if (nowHostless && !hostless)
            {
                foreach (var id in slots.KeyList())
                {
                    if (id == hostId) continue;
                    peerHandshakes.Add(id);
                    lastHelloStateRequestMs.Remove(id);
                }
            }
            hostless = nowHostless;
        }

        private bool Still(int mark) => !closed && stops == mark;

        /// <summary>Call on every roster change and once at boot.</summary>
        public void Evaluate(long nowMs)
        {
            now = nowMs;
            if (!roster.IsAvailable())
            {
                Stop("lobby-unavailable");
                return;
            }
            var players = InGame(new List<CouchRow>(roster.Players()));
            if (players.Count < 2)
            {
                var myId = roster.Me()?.UserId ?? "";
                if (dropIn && engaged && isHost && Has(players, hostId))
                {
                    ReconcileSlots(players);
                    return;
                }
                if (engaged && !isHost && hostId != "" && !Has(players, hostId) && Has(players, myId)) Stop("host-left");
                else if (maxInputPlayers == 1 && engaged && isHost && authorizedPeerId != "" && Has(players, hostId) && !Has(players, authorizedPeerId)) Stop("authorized-peer-left");
                else Stop("roster-too-small");
                return;
            }
            var iAmHost = IsHostNow(roster, engaged && isHost);
            if (engaged && iAmHost != isHost)
            {
                var mark = stops;
                Stop("role-changed");
                if (!Still(mark + 1)) return;
            }
            NoteHostless();
            if (iAmHost)
            {
                var mark = stops;
                if (stateArmed || stateMoves.Count > 0) DropStateMoves("role-changed");
                if (!Still(mark)) return;
                EvaluateAsHost(players);
            }
            else
            {
                EvaluateAsGuest(nowMs);
            }
        }

        /// <summary>Call every frame: the hello retries, held-intent expiry, the state-move wait.</summary>
        public void Poll(long nowMs)
        {
            now = nowMs;
            if (leftGame.Tick(nowMs)) Evaluate(nowMs);
            ExpireHeldIntents();
            if (stateResendDue && active && !isHost && !baselinePending && nowMs - stateDueAtMs >= StateWorldWaitMs) ReplayStateMoves();
            if (engaged && isHost && nowMs >= nextHelloRetryMs && peerHandshakes.Count > 0)
            {
                nextHelloRetryMs = nowMs + HelloRetryMs;
                foreach (var peer in peerHandshakes.ToList()) SendHostHello(peer, true);
            }
            var waiting = !active || (slotLost && ListedAsGuest());
            if (engaged && !isHost && waiting && nowMs >= nextHelloRetryMs)
            {
                SendGuestHello();
                nextHelloRetryMs = nowMs + HelloRetryMs;
            }
        }

        public void Stop(string reason)
        {
            if (!engaged)
            {
                // Halted earlier, and not told yet: the stop is told now, with the halt's reason.
                var wasHalted = halted;
                halted = null;
                if (wasHalted != null) Stopped.Emit(wasHalted);
                return;
            }
            Halt(reason);
            // A handler of what the halt dropped stopped the session again, and told it then.
            if (halted == null) return;
            halted = null;
            Stopped.Emit(reason);
        }

        /// <summary>
        /// Stops the session as <see cref="Stop"/> does, but tells Stopped only
        /// at the next Stop. The standard driver halts it the moment its
        /// connection ends, before the game hears ended.
        /// </summary>
        public void Halt(string reason)
        {
            if (!engaged) return;
            var wasGuestOf = isHost ? "" : hostId;
            halted = reason;
            engaged = false;
            stops += 1;
            hostless = false;
            baselinePending = baselinePending && reason == "lobby-unavailable";
            peerHandshakes.Clear();
            active = false;
            epoch = CouchEnvelope.UnknownEpoch;
            isHost = false;
            localSlot = SlotSpectator;
            slotLost = false;
            authorizedPeerId = "";
            // Rule 6.restart.1: a guest keeps its count for the host it followed, whatever stopped it, so a
            // session that starts again under the same host (this one, or the next one the driver carries it
            // to) numbers on from there and the host, which may never have seen the stop, takes it.
            if (wasGuestOf != "")
            {
                keptHostId = wasGuestOf;
                keptOutSeq = outSeq;
            }
            else
            {
                keptHostId = null;
                keptOutSeq = null;
            }
            hostId = "";
            peerName = "";
            outSeq = new Dictionary<string, long>();
            trackers.Clear();
            slots.Clear();
            nextHelloRetryMs = 0;
            lastHelloStateRequestMs.Clear();
            warnedReservedKind = false;
            DropHeldIntents(reason);
            if (Array.IndexOf(StateKeptStops, reason) < 0) DropStateMoves(reason);
        }

        /// <summary>
        /// Guest: the host this session counts its messages for, and the
        /// count of each kind, as a copy: the live one while it runs, the one
        /// it kept since it stopped. Null for a host, or with nothing to keep.
        /// The standard driver hands it to the next session
        /// (<see cref="CarryCounts"/>) so a guest that restarts in the same
        /// room never starts again at 1 (rule 6.restart.1).
        /// </summary>
        public KeyValuePair<string, Dictionary<string, long>>? Counts()
        {
            if (engaged)
            {
                if (isHost || hostId == "") return null;
                return new KeyValuePair<string, Dictionary<string, long>>(hostId, new Dictionary<string, long>(outSeq));
            }
            if (string.IsNullOrEmpty(keptHostId) || keptOutSeq == null) return null;
            return new KeyValuePair<string, Dictionary<string, long>>(keptHostId, new Dictionary<string, long>(keptOutSeq));
        }

        /// <summary>
        /// Before its first evaluate: go on counting from <paramref name="counts"/>
        /// (an earlier session's <see cref="Counts"/>) if this session follows
        /// the same host. Does nothing once it has engaged.
        /// </summary>
        public void CarryCounts(KeyValuePair<string, Dictionary<string, long>>? counts)
        {
            if (engaged || counts == null || string.IsNullOrEmpty(counts.Value.Key)) return;
            keptHostId = counts.Value.Key;
            keptOutSeq = new Dictionary<string, long>(counts.Value.Value);
        }

        /// <summary>Guest, in a running session: says hello to the host again, which a standard host answers with its world.</summary>
        public bool HelloAgain()
        {
            if (!engaged || isHost || !active) return false;
            return SendGuestHello();
        }

        /// <summary>Guest: something that happens once (fire, buy). Held through a short drop.</summary>
        public bool SendIntent(Dictionary<string, object> body)
        {
            if (isHost || !engaged) return Send(CouchEnvelope.KindIntent, body, false);
            var live = active && !baselinePending && localSlot >= SlotGuest;
            if (live && heldIntents.Count == 0) return SendIntentNow(body) || HoldIntent(body);
            if (live || (holdOk && (!active || baselinePending))) return HoldIntent(body);
            return Send(CouchEnvelope.KindIntent, body, false);
        }

        /// <summary>Guest: input; the next one supersedes it, so it is never held.</summary>
        public bool SendInput(Dictionary<string, object> body) => Send(CouchEnvelope.KindInput, body, false);

        /// <summary>Host: the whole world.</summary>
        public bool BroadcastSnapshot(Dictionary<string, object> body) => Send(CouchEnvelope.KindSnapshot, body, true);

        /// <summary>Host: a snapshot for one player alone.</summary>
        public bool SendSnapshotTo(string peerId, Dictionary<string, object> body)
        {
            if (!active || !isHost) return false;
            return transport.SendToPeer(peerId, CouchEnvelope.Make(CouchEnvelope.KindSnapshot, epoch, NextSeq(CouchEnvelope.KindSnapshot), body));
        }

        /// <summary>
        /// Guest: set something with a key where the latest value wins. Kept
        /// until the host confirms it. False for the host, a guest with no
        /// slot, a full set, or a move over 32 KiB.
        /// </summary>
        public bool SendState(string key, object value)
        {
            if (isHost || !stateArmed) return false;
            object kept;
            int size;
            try
            {
                kept = CouchJson.Copy(value);
                size = CouchJson.ByteSize(new List<object> { key, kept });
            }
            catch (FormatException)
            {
                return false;
            }
            if (size > StateMoveMaxBytes) return false;
            if (stateMoves.ContainsKey(key)) stateMoves.Remove(key);
            else if (stateMoves.Count >= stateHoldLimit) return false;
            stateMoves[key] = new StateMove { Value = kept, N = 0, Size = size };
            stateUnsent = true;
            FlushStateMoves();
            return true;
        }

        /// <summary>Guest: forget an unconfirmed state move. Reports no drop.</summary>
        public bool CancelState(string key) => stateMoves.Remove(key);

        /// <summary>Guest: forget every unconfirmed state move. Reports no drop.</summary>
        public void CancelAllState()
        {
            stateMoves.Clear();
            stateUnsent = false;
        }

        /// <summary>Guest: a copy of the unconfirmed state moves, in order.</summary>
        public Dictionary<string, object> UnconfirmedState()
        {
            var result = new Dictionary<string, object>();
            foreach (var pair in stateMoves.PairList()) result[pair.Key] = CouchJson.Copy(pair.Value.Value);
            return result;
        }

        /// <summary>Guest: the host's world reached the game outside this session's receive; held intents go and state moves are sent again.</summary>
        public void WorldDelivered()
        {
            if (!engaged || !active || isHost) return;
            baselinePending = false;
            FlushHeldIntents();
            ReplayStateMoves();
        }

        /// <summary>Drops every unconfirmed state move and reports it. The connection's end calls this.</summary>
        public void DropUnconfirmedState(string reason) => DropStateMoves(reason);

        // --- bootstrap -------------------------------------------------------------

        private void EvaluateAsHost(List<CouchRow> players)
        {
            if (maxInputPlayers > 1)
            {
                if (engaged)
                {
                    ReconcileSlots(players);
                    return;
                }
            }
            else if (engaged && !MayHoldSlot(authorizedPeerId, players, SortedGuests()))
            {
                var mark = stops;
                Stop("authorized-peer-left");
                if (!Still(mark + 1)) return;
            }
            if (engaged) return;
            var guests = SortedGuests();
            if (guests.Count == 0) return;
            var guest = guests[0];
            var me = roster.Me()?.UserId ?? "";
            authorizedPeerId = guest.UserId;
            epoch = MintEpoch();
            outSeq.Clear();
            trackers.Clear();
            var slotted = new List<string>();
            slots.Clear();
            slots[me] = SlotHost;
            if (maxInputPlayers > 1)
            {
                for (var n = 0; n < Math.Min(maxInputPlayers, guests.Count); n++)
                {
                    slots[guests[n].UserId] = SlotGuest + n;
                    slotted.Add(guests[n].UserId);
                }
            }
            else
            {
                slots[authorizedPeerId] = SlotGuest;
                slotted.Add(authorizedPeerId);
            }
            foreach (var id in slotted)
            {
                var tracker = new ReceiveTracker();
                tracker.Reset(epoch);
                trackers[id] = tracker;
            }
            foreach (var p in players) if (!slots.ContainsKey(p.UserId)) slots[p.UserId] = SlotSpectator;
            isHost = true;
            hostId = me;
            localSlot = SlotHost;
            peerName = guest.Username;
            engaged = true;
            SendHostHello("");
            active = true;
            var startMark = stops;
            Started.Emit(epoch, true, SlotHost, authorizedPeerId, peerName);
            if (maxInputPlayers > 1)
            {
                foreach (var id in slotted)
                {
                    if (Still(startMark)) PlayerJoined.Emit(id, slots[id]);
                }
            }
        }

        private void ReconcileSlots(List<CouchRow> players)
        {
            var changed = false;
            var departed = new List<KeyValuePair<string, int>>();
            foreach (var pair in slots.PairList()) if (pair.Key != hostId && !Has(players, pair.Key)) departed.Add(pair);
            departed.Sort((a, b) => a.Value.CompareTo(b.Value));
            foreach (var pair in departed)
            {
                var id = pair.Key;
                var old = pair.Value;
                slots.Remove(id);
                trackers.Remove(id);
                lastHelloStateRequestMs.Remove(id);
                peerHandshakes.Remove(id);
                changed = true;
                if (old >= SlotGuest)
                {
                    var mark = stops;
                    PlayerLeft.Emit(id, old);
                    if (!Still(mark)) return;
                }
            }
            var guests = SortedGuests();
            var demoted = new List<KeyValuePair<string, int>>();
            foreach (var pair in slots.PairList()) if (pair.Value >= SlotGuest && !MayHoldSlot(pair.Key, players, guests)) demoted.Add(pair);
            demoted.Sort((a, b) => a.Value.CompareTo(b.Value));
            foreach (var pair in demoted)
            {
                slots[pair.Key] = SlotSpectator;
                changed = true;
                var mark = stops;
                PlayerLeft.Emit(pair.Key, pair.Value);
                if (!Still(mark)) return;
            }
            var held = new HashSet<int>();
            foreach (var pair in slots.PairList()) if (pair.Value >= SlotGuest) held.Add(pair.Value);
            var free = new List<int>();
            for (var s = SlotGuest; s < SlotGuest + maxInputPlayers; s++) if (!held.Contains(s)) free.Add(s);
            var waiting = new List<string>();
            foreach (var g in guests) if (!slots.ContainsKey(g.UserId) || slots[g.UserId] == SlotSpectator) waiting.Add(g.UserId);
            foreach (var id in waiting)
            {
                if (free.Count == 0)
                {
                    if (!slots.ContainsKey(id))
                    {
                        slots[id] = SlotSpectator;
                        changed = true;
                    }
                    continue;
                }
                var slot = free[0];
                free.RemoveAt(0);
                slots[id] = slot;
                changed = true;
                if (!trackers.TryGetValue(id, out var tracker) || tracker.Epoch != epoch)
                {
                    var fresh = new ReceiveTracker();
                    fresh.Reset(epoch);
                    trackers[id] = fresh;
                }
                var mark = stops;
                PlayerJoined.Emit(id, slot);
                if (!Still(mark)) return;
            }
            if (changed) SendHostHello("");
        }

        private void EvaluateAsGuest(long nowMs)
        {
            var host = roster.Host();
            var rosterHostId = host?.UserId ?? "";
            if (engaged && (host == null || rosterHostId != hostId))
            {
                var mark = stops;
                Stop("host-left");
                if (!Still(mark + 1)) return;
            }
            if (engaged)
            {
                // The roster no longer lists this player as a guest: its slot goes, without a word from the host.
                if (active && localSlot >= SlotGuest && !ListedAsGuest())
                {
                    slotLost = true;
                    TakeSlot(SlotSpectator);
                }
                return;
            }
            if (host == null) return;
            var dropMark = stops;
            if (stateHostId != "" && rosterHostId != stateHostId) DropStateMoves("host-changed");
            if (!Still(dropMark)) return;
            hostId = rosterHostId;
            epoch = CouchEnvelope.UnknownEpoch;
            // The same host again, after a stop for a roster that named none: both sides keep counting.
            var kept = keptHostId == rosterHostId ? keptOutSeq : null;
            keptHostId = null;
            keptOutSeq = null;
            outSeq = kept ?? new Dictionary<string, long>();
            trackers.Clear();
            isHost = false;
            localSlot = SlotSpectator;
            slotLost = false;
            active = false;
            engaged = true;
            SendGuestHello();
            nextHelloRetryMs = nowMs + HelloRetryMs;
        }

        private static bool MayHoldSlot(string id, List<CouchRow> players, List<CouchRow> guests) => Has(players, id) && Has(guests, id);

        private List<CouchRow> SortedGuests()
        {
            var list = new List<CouchRow>();
            foreach (var g in roster.Guests()) if (!leftGame.HasLeft(g.UserId)) list.Add(g);
            // A stable sort, as JavaScript's: lowest controllerSlot, then ascending player id.
            var indexed = new List<KeyValuePair<int, CouchRow>>();
            for (var i = 0; i < list.Count; i++) indexed.Add(new KeyValuePair<int, CouchRow>(i, list[i]));
            indexed.Sort((a, b) =>
            {
                var sa = a.Value.ControllerSlot;
                var sb = b.Value.ControllerSlot;
                if (sa != sb) return sa.CompareTo(sb);
                var byId = string.CompareOrdinal(a.Value.UserId, b.Value.UserId);
                return byId != 0 ? byId : a.Key.CompareTo(b.Key);
            });
            var sorted = new List<CouchRow>(indexed.Count);
            foreach (var pair in indexed) sorted.Add(pair.Value);
            return sorted;
        }

        private List<CouchRow> InGame(List<CouchRow> players)
        {
            var myId = roster.Me()?.UserId ?? "";
            var rosterHostId = roster.Host()?.UserId ?? "";
            var statuses = new List<KeyValuePair<string, string>>();
            foreach (var p in players) if (p.UserId != myId && p.UserId != rosterHostId) statuses.Add(new KeyValuePair<string, string>(p.UserId, p.Status));
            leftGame.Observe(statuses, now);
            return players.FindAll(p => !leftGame.HasLeft(p.UserId));
        }

        private long MintEpoch()
        {
            var minted = Math.Max(clock(), lastMintedEpoch + 1);
            lastMintedEpoch = minted;
            return minted;
        }

        // --- hello -----------------------------------------------------------------

        private long NextSeq(string kind)
        {
            outSeq.TryGetValue(kind, out var seq);
            seq += 1;
            outSeq[kind] = seq;
            return seq;
        }

        private void SendHostHello(string target, bool reconnect = false)
        {
            var slotMap = new Dictionary<string, object>();
            foreach (var pair in slots.PairList()) slotMap[pair.Key] = (double)pair.Value;
            var body = new Dictionary<string, object>
            {
                ["role"] = "host",
                ["slots"] = slotMap,
                ["authorizedGuest"] = authorizedPeerId,
                ["name"] = roster.Me()?.Username ?? "",
            };
            if (reconnect) body["reconnect"] = true;
            var envelope = CouchEnvelope.Make(CouchEnvelope.KindHello, epoch, NextSeq(CouchEnvelope.KindHello), body);
            if (target == "") transport.Broadcast(envelope);
            else transport.SendToPeer(target, envelope);
        }

        private bool SendGuestHello()
        {
            var body = new Dictionary<string, object> { ["role"] = "guest", ["name"] = roster.Me()?.Username ?? "" };
            return transport.SendToAuthority(CouchEnvelope.Make(CouchEnvelope.KindHello, CouchEnvelope.UnknownEpoch, NextSeq(CouchEnvelope.KindHello), body));
        }

        private void OnHelloAtHost(string sender)
        {
            peerHandshakes.Remove(sender);
            var last = lastHelloStateRequestMs.TryGetValue(sender, out var at) ? at : -HelloAnswerMinIntervalMs;
            if (now - last < HelloAnswerMinIntervalMs) return;
            lastHelloStateRequestMs[sender] = now;
            SendHostHello(sender);
            HelloReceived.Emit(sender);
        }

        private void OnHelloAtGuest(Dictionary<string, object> body)
        {
            if (body.TryGetValue("reconnect", out var reconnect) && CouchJson.Truthy(reconnect))
            {
                baselinePending = true;
                var mark = stops;
                RestartAsGuest(StopLinkReset);
                if (!Still(mark + 1) || !engaged) return;
                SendGuestHello();
            }
            var myId = roster.Me()?.UserId ?? "";
            var given = SlotSpectator;
            if (body.TryGetValue("slots", out var rawSlots) && rawSlots is IDictionary<string, object> slotMap && slotMap.TryGetValue(myId, out var raw) && CouchJson.IsNumber(raw)) given = (int)CouchJson.Trunc(raw);
            peerName = body.TryGetValue("name", out var name) && name != null ? NameText(name) : "";
            slotLost = given >= SlotGuest && !ListedAsGuest();
            var slotMark = stops;
            TakeSlot(slotLost ? SlotSpectator : given);
            if (!Still(slotMark) || !engaged) return;
            if (!active)
            {
                active = true;
                stateResendDue = true;
                stateDueAtMs = now;
                Started.Emit(epoch, false, localSlot, hostId, peerName);
            }
        }

        private static string NameText(object name) => name is string s ? s : CouchJson.Stringify(name);

        private bool ListedAsGuest() => Has(roster.Guests(), roster.Me()?.UserId ?? "");

        private void TakeSlot(int newSlot)
        {
            var oldSlot = localSlot;
            localSlot = newSlot;
            if (active && newSlot != oldSlot) LocalSlotChanged.Emit(oldSlot, newSlot);
            if (newSlot < SlotGuest)
            {
                DropHeldIntents("slot-lost");
                DropStateMoves("slot-lost");
            }
            else
            {
                stateArmed = true;
                stateHostId = hostId;
            }
        }

        // --- receive ---------------------------------------------------------------

        /// <summary>An envelope off the transport, with the sender it stamped.</summary>
        public void Receive(CouchEnvelope envelope, string sender)
        {
            if (!engaged) return;
            var kind = envelope.Kind;
            if (!isHost && baselinePending && !active && kind != CouchEnvelope.KindHello) return;
            var gameplay = kind == CouchEnvelope.KindIntent || kind == CouchEnvelope.KindInput || kind == CouchEnvelope.KindState;
            if (isHost && peerHandshakes.Contains(sender) && gameplay)
            {
                Reject(sender, "handshake-required");
                return;
            }
            if (!CouchEnvelope.IsImplemented(kind))
            {
                if (CouchEnvelope.IsKind(kind) && !warnedReservedKind)
                {
                    warnedReservedKind = true;
                    CouchNetLog.W($"CouchSession: reserved kind '{kind}' received and ignored");
                }
                return;
            }
            if (isHost)
            {
                if (kind == CouchEnvelope.KindHello || gameplay)
                {
                    if (maxInputPlayers > 1)
                    {
                        var slot = slots.TryGetValue(sender, out var s) ? s : SlotSpectator;
                        var allowed = kind == CouchEnvelope.KindHello ? slots.ContainsKey(sender) && slot != SlotHost : slot >= SlotGuest;
                        if (!allowed)
                        {
                            Reject(sender, "unauthorized-sender");
                            return;
                        }
                    }
                    else if (sender != authorizedPeerId && !(kind == CouchEnvelope.KindHello && peerHandshakes.Contains(sender)))
                    {
                        Reject(sender, "unauthorized-sender");
                        return;
                    }
                }
                else if (kind == CouchEnvelope.KindSnapshot || kind == CouchEnvelope.KindStateAck)
                {
                    Reject(sender, "authority-kind-from-peer");
                    return;
                }
            }
            else if (kind == CouchEnvelope.KindSnapshot || kind == CouchEnvelope.KindHello || kind == CouchEnvelope.KindStateAck)
            {
                if (sender != hostId)
                {
                    Reject(sender, "unauthorized-sender");
                    return;
                }
            }
            else if (gameplay)
            {
                Reject(sender, "participant-kind-at-peer");
                return;
            }
            if ((kind == CouchEnvelope.KindState || kind == CouchEnvelope.KindStateAck) && !StateBodyIsValid(kind, envelope.Body))
            {
                Reject(sender, "malformed-state-body");
                return;
            }
            if (isHost && kind == CouchEnvelope.KindHello && envelope.Epoch != CouchEnvelope.UnknownEpoch && envelope.Epoch != epoch)
            {
                Reject(sender, "epoch-mismatch");
                return;
            }
            if (!isHost && kind == CouchEnvelope.KindHello && !HelloBodyIsValid(envelope.Body))
            {
                Reject(sender, "malformed-hello-body");
                return;
            }

            if (!trackers.TryGetValue(sender, out var tracker))
            {
                tracker = new ReceiveTracker();
                trackers[sender] = tracker;
            }
            if (isHost && kind == CouchEnvelope.KindHello && peerHandshakes.Contains(sender)) tracker.Rebase(epoch);
            var observed = envelope;
            if (isHost && kind == CouchEnvelope.KindHello)
            {
                if (tracker.Epoch != epoch) tracker.Reset(epoch);
                observed = envelope.WithEpoch(epoch);
            }
            var result = tracker.Observe(observed, !isHost);
            if (!result.Accept)
            {
                Reject(sender, result.Reason);
                return;
            }
            if (!isHost && result.Reset)
            {
                epoch = tracker.Epoch;
                if (active)
                {
                    var mark = stops;
                    RestartAsGuest("host-restarted");
                    if (!Still(mark + 1) || !engaged) return;
                }
            }
            if (result.Gap > 0 && !CouchEnvelope.GapIsIgnorable(kind))
            {
                GapCount += 1;
                SequenceGap.Emit(kind, sender, result.Gap);
            }
            Dispatch(kind, envelope.Body, sender);
        }

        private void Dispatch(string kind, Dictionary<string, object> body, string sender)
        {
            switch (kind)
            {
                case CouchEnvelope.KindHello:
                    if (isHost) OnHelloAtHost(sender);
                    else OnHelloAtGuest(body);
                    return;
                case CouchEnvelope.KindIntent:
                    IntentReceived.Emit(body, sender);
                    return;
                case CouchEnvelope.KindInput:
                    InputReceived.Emit(body, sender);
                    return;
                case CouchEnvelope.KindSnapshot:
                {
                    var world = isWorld(body);
                    if (world) baselinePending = false;
                    var mark = stops;
                    SnapshotReceived.Emit(body);
                    if (!world || !Still(mark)) return;
                    FlushHeldIntents();
                    ReplayStateMoves();
                    return;
                }
                case CouchEnvelope.KindState:
                    foreach (var raw in (List<object>)body["m"])
                    {
                        if (!active) break; // a handler stopped the session
                        var pair = (List<object>)raw;
                        StateReceived.Emit((string)pair[0], pair[1], sender);
                    }
                    ConfirmState(sender, CouchJson.Trunc(body["n"]));
                    return;
                case CouchEnvelope.KindStateAck:
                    foreach (var raw in (List<object>)body["n"]) OnStateConfirmed(CouchJson.Trunc(raw));
                    return;
            }
        }

        private void RestartAsGuest(string reason)
        {
            stops += 1;
            var wasActive = active;
            var linkReset = reason == StopSteamLinkGap || reason == StopLinkReset;
            if (linkReset)
            {
                if (wasActive && localSlot >= SlotGuest) holdOk = true;
            }
            else
            {
                DropHeldIntents(reason);
            }
            active = false;
            localSlot = SlotSpectator;
            slotLost = false;
            peerName = "";
            nextHelloRetryMs = 0;
            if (wasActive || !linkReset) Stopped.Emit(reason);
        }

        private void OnTransportGap(string peerId, string reason)
        {
            var steam = reason.StartsWith("steam:", StringComparison.Ordinal);
            if (engaged && (steam || Array.IndexOf(LinkResetGaps, reason) >= 0))
            {
                if (isHost && slots.ContainsKey(peerId))
                {
                    peerHandshakes.Add(peerId);
                    lastHelloStateRequestMs.Remove(peerId);
                }
                else if (steam && !isHost && peerId == hostId)
                {
                    baselinePending = true;
                    RestartAsGuest(StopSteamLinkGap);
                }
            }
            TransportGap.Emit(peerId, reason);
        }

        private void Reject(string sender, string reason)
        {
            RejectedCount += 1;
            Rejected.Emit(reason, sender);
        }

        private bool HelloBodyIsValid(Dictionary<string, object> body)
        {
            object rawSlots = new Dictionary<string, object>();
            if (body.ContainsKey("slots")) rawSlots = body["slots"];
            if (!(rawSlots is IDictionary<string, object> slotMap)) return false;
            var myId = roster.Me()?.UserId ?? "";
            if (!slotMap.ContainsKey(myId)) return true;
            return CouchJson.IsNumber(slotMap[myId]);
        }

        // --- send ------------------------------------------------------------------

        private bool Send(string kind, Dictionary<string, object> body, bool requiresHost)
        {
            if (!active || (!isHost && baselinePending)) return false;
            if (requiresHost != isHost) return false;
            if (!requiresHost && localSlot < SlotGuest) return false;
            var envelope = CouchEnvelope.Make(kind, epoch, NextSeq(kind), body);
            return isHost ? transport.Broadcast(envelope) : transport.SendToAuthority(envelope);
        }

        private bool SendIntentNow(Dictionary<string, object> body)
        {
            outSeq.TryGetValue(CouchEnvelope.KindIntent, out var seq);
            seq += 1;
            if (!transport.SendToAuthority(CouchEnvelope.Make(CouchEnvelope.KindIntent, epoch, seq, body))) return false;
            outSeq[CouchEnvelope.KindIntent] = seq;
            return true;
        }

        private bool HoldIntent(Dictionary<string, object> body)
        {
            if (intentHoldMs <= 0 || heldIntents.Count >= intentHoldLimit) return false;
            heldIntents.Add(new HeldIntent { Body = (Dictionary<string, object>)CouchJson.Copy(body), AtMs = now });
            holdOk = true;
            return true;
        }

        private void FlushHeldIntents()
        {
            if (heldIntents.Count == 0 || isHost || !engaged || !active) return;
            while (heldIntents.Count > 0)
            {
                if (!SendIntentNow(heldIntents[0].Body)) return;
                heldIntents.RemoveAt(0);
            }
        }

        private void ExpireHeldIntents()
        {
            var expired = 0;
            while (heldIntents.Count > 0 && now - heldIntents[0].AtMs > intentHoldMs)
            {
                heldIntents.RemoveAt(0);
                expired++;
            }
            if (expired > 0) HeldIntentsDropped.Emit(expired, "expired");
        }

        private void DropHeldIntents(string reason)
        {
            holdOk = false;
            if (heldIntents.Count == 0) return;
            var count = heldIntents.Count;
            heldIntents.Clear();
            HeldIntentsDropped.Emit(count, reason);
        }

        // --- state moves -----------------------------------------------------------

        private bool StateLive() => active && !isHost && !baselinePending && !stateResendDue && localSlot >= SlotGuest;

        private void FlushStateMoves()
        {
            if (!stateUnsent || !StateLive()) return;
            var keys = new List<string>();
            var bytes = 0;
            foreach (var pair in stateMoves.PairList())
            {
                if (pair.Value.N != 0) continue;
                if (keys.Count > 0 && (keys.Count == StateReplayMaxMoves || bytes + pair.Value.Size > StateReplayMaxBytes))
                {
                    if (!SendStateBatch(keys)) return;
                    keys = new List<string>();
                    bytes = 0;
                }
                keys.Add(pair.Key);
                bytes += pair.Value.Size;
            }
            if (keys.Count > 0 && !SendStateBatch(keys)) return;
            stateUnsent = false;
        }

        private bool SendStateBatch(List<string> keys)
        {
            var n = stateSeq + 1;
            var pairs = new List<object>();
            foreach (var key in keys) pairs.Add(new List<object> { key, stateMoves[key].Value });
            foreach (var key in keys) stateMoves[key].N = n;
            var body = new Dictionary<string, object> { ["n"] = (double)n, ["m"] = pairs };
            if (!transport.SendToAuthority(CouchEnvelope.Make(CouchEnvelope.KindState, epoch, n, body)))
            {
                foreach (var key in keys) if (stateMoves.TryGetValue(key, out var move) && move.N == n) move.N = 0;
                return false;
            }
            stateSeq = n;
            return true;
        }

        private void ReplayStateMoves()
        {
            if (isHost || !active) return;
            if (!stateResendDue)
            {
                FlushStateMoves();
                return;
            }
            var keys = stateMoves.KeyList();
            foreach (var key in keys) stateMoves[key].N = 0;
            foreach (var key in keys) if (stateMoves.TryGetValue(key, out var move)) StateReplayed.Emit(key, CouchJson.Copy(move.Value));
            stateResendDue = false;
            stateUnsent = stateMoves.Count > 0;
            FlushStateMoves();
        }

        private void ConfirmState(string peerId, long n)
        {
            if (!active || !isHost) return;
            var body = new Dictionary<string, object> { ["n"] = new List<object> { (double)n } };
            transport.SendToPeer(peerId, CouchEnvelope.Make(CouchEnvelope.KindStateAck, epoch, NextSeq(CouchEnvelope.KindStateAck), body));
        }

        private void OnStateConfirmed(long n)
        {
            foreach (var pair in stateMoves.PairList())
            {
                if (stateMoves.TryGetValue(pair.Key, out var move) && move == pair.Value && move.N == n)
                {
                    stateMoves.Remove(pair.Key);
                    StateConfirmed.Emit(pair.Key);
                }
            }
        }

        private void DropStateMoves(string reason)
        {
            stateArmed = false;
            stateHostId = "";
            stateUnsent = false;
            if (stateMoves.Count == 0) return;
            var count = stateMoves.Count;
            stateMoves.Clear();
            StateMovesDropped.Emit(count, reason);
        }

        private static bool Has(IReadOnlyList<CouchRow> players, string id)
        {
            foreach (var p in players) if (p.UserId == id) return true;
            return false;
        }

        /// <summary>state: {n &gt;= 1, m: 1..256 [key, value] pairs}; state-ack: {n: up to 256 numbers &gt;= 1}.</summary>
        private static bool StateBodyIsValid(string kind, Dictionary<string, object> body)
        {
            body.TryGetValue("n", out var n);
            if (kind == CouchEnvelope.KindStateAck)
            {
                if (!(n is List<object> list) || list.Count > StateReceiveMax) return false;
                foreach (var raw in list) if (!CouchJson.IsNumber(raw) || CouchJson.Trunc(raw) < 1) return false;
                return true;
            }
            if (!CouchJson.IsNumber(n) || CouchJson.Trunc(n) < 1) return false;
            if (!body.TryGetValue("m", out var m) || !(m is List<object> moves) || moves.Count == 0 || moves.Count > StateReceiveMax) return false;
            foreach (var pair in moves) if (!(pair is List<object> p) || p.Count != 2 || !(p[0] is string)) return false;
            return true;
        }
    }
}
