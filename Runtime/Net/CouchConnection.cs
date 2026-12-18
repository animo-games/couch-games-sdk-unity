using System;
using System.Collections.Generic;

namespace Animo.CouchGames.Net
{
    /// <summary>What the game reports when its session starts.</summary>
    public sealed class SessionStart
    {
        /// <summary>Whether this copy runs the world (host) or follows it (guest).</summary>
        public bool IsHost;
        /// <summary>The player whose world a guest follows. Default: the roster's host.</summary>
        public string AuthorityId = "";
        /// <summary>Their name, for "&lt;name&gt; left the game". Default: their roster name.</summary>
        public string AuthorityName = "";
        /// <summary>False for a session that plays from its start with no world to wait for.</summary>
        public bool BaselineRequired = true;
    }

    /// <summary>
    /// The one connection state every Couch game reports, as the SDK
    /// connection contract describes it (platform-dev
    /// docs/sdk-connection-contract.md, sections 3 to 5 and rule 6.1). A port
    /// of the web SDK's CouchConnection (packages/couch-sdk src/connection.ts),
    /// itself a port of the Godot SDK's, the reference.
    ///
    /// It reads two things and sends nothing: the lobby (every other player's
    /// state, the host going away or handing over its role, the reserved
    /// reconnect events), and the game's session, which the standard driver
    /// (<see cref="CouchLobbySession"/>) or the game reports:
    /// <see cref="SessionStarted"/>, <see cref="WorldArrived"/>,
    /// <see cref="SessionStopped"/>.
    ///
    /// <list type="bullet">
    /// <item>connecting: no session yet</item>
    /// <item>syncing: a guest's session started; waiting for the host's whole world</item>
    /// <item>live: playing. A host is live from its session start</item>
    /// <item>reconnecting: the session is being rebuilt, or the host is away; <see cref="Reason"/> says why</item>
    /// <item>ended: over; <see cref="EndReason"/> says why. Final</item>
    /// </list>
    ///
    /// Time is explicit: <see cref="Poll"/> runs the quiet stretch, the overlay
    /// delay and the hold. Facts that arrive between polls are stamped with
    /// the last poll's time.
    /// </summary>
    public sealed class CouchConnection
    {
        private const int RecentlyLost = 64;

        private sealed class Tracked
        {
            public string State = "";
            public string Name = "";
            /// <summary>When the row went quiet; -1 while it isn't.</summary>
            public long QuietSince = -1;
        }

        private int? holdOverride;
        private string state = CouchConnectionWords.StateConnecting;
        private string reason = "";
        private string endReason = "";
        private long now;
        private long since;
        private bool host;
        private bool sessionUp;
        private bool hasBaseline;
        private bool hostAway;
        private string hostId = "";
        private string hostName = "";
        private string rosterHostId = "";
        private bool seeding;
        private bool bound;
        private IConnectionLobby lobby;
        private List<CouchRow> rows = new List<CouchRow>();
        private readonly OrderedMap<string, Tracked> players = new OrderedMap<string, Tracked>();
        private CouchLeftGame leftGame = new CouchLeftGame();
        private readonly List<Action> afterEnd = new List<Action>();
        private readonly List<Action> unsubscribe = new List<Action>();
        private OrderedSet<string> known = new OrderedSet<string>();
        private readonly HashSet<string> away = new HashSet<string>();
        private readonly HashSet<string> resyncedThisAway = new HashSet<string>();
        private readonly OrderedSet<string> recentlyLost = new OrderedSet<string>();

        /// <summary>Every change of the local player's state, with its reason.</summary>
        public readonly CouchSignal<string, string> StateChanged = new CouchSignal<string, string>("stateChanged");
        /// <summary>Another player became connected, away or gone.</summary>
        public readonly CouchSignal<string, string> PlayerStateChanged = new CouchSignal<string, string>("playerStateChanged");
        /// <summary>
        /// A player came back and the copy that owns the world should send it
        /// all of it (rule 6.1): <c>peer-reconnected</c> or <c>peer-rejoined</c>.
        /// Once per return.
        /// </summary>
        public readonly CouchSignal<string, string> ResyncNeeded = new CouchSignal<string, string>("resyncNeeded");

        /// <summary>True on couchgames.com, where the platform draws the notices: <see cref="OverlayLines"/> is empty.</summary>
        public bool PlatformUi;
        /// <summary>One log line per change.</summary>
        public bool LogEnabled = true;
        /// <summary>The game can't live with a stream path. Recorded for the WebRTC routes; nothing reads paths yet.</summary>
        public bool RequireDatagram;

        /// <summary>The longest reconnecting lasts before the connection ends reconnect-timed-out, in ms.</summary>
        public int HoldMs
        {
            get => holdOverride ?? (PlatformUi ? CouchConnectionWords.HoldWebMs : CouchConnectionWords.HoldOtherMs);
            set => holdOverride = value;
        }

        public string State => state;
        /// <summary>Why it is reconnecting, the end reason once ended, '' otherwise.</summary>
        public string Reason => reason;
        /// <summary>Why it ended, or '' before it has.</summary>
        public string EndReason => endReason;
        /// <summary>Whether the session the game reported runs the world.</summary>
        public bool IsHost => host;

        /// <summary>
        /// Starts reading <paramref name="lobby"/>. The roster as it stands is
        /// the starting point, not a list of arrivals. A new bind starts from
        /// connecting.
        /// </summary>
        public void Bind(IConnectionLobby lobby, bool? platformUi = null, int? holdMs = null, bool? log = null)
        {
            Release();
            if (platformUi.HasValue) PlatformUi = platformUi.Value;
            if (holdMs.HasValue) holdOverride = holdMs.Value;
            if (log.HasValue) LogEnabled = log.Value;
            Reset();
            bound = true;
            this.lobby = lobby;
            if (lobby != null)
            {
                unsubscribe.Add(lobby.OnPlayersChanged(OnPlayers));
                unsubscribe.Add(lobby.OnAny((name, data, sender) => OnLobbyEvent(name, data)));
                seeding = true;
                OnPlayers(lobby.Players());
                seeding = false;
            }
            since = now;
            Log($"bound ({(PlatformUi ? "couchgames.com" : "off the platform")}, hold {HoldMs} ms)");
        }

        /// <summary>Lets go of the lobby. States stay as they are; nothing more is reported.</summary>
        public void Release()
        {
            foreach (var off in unsubscribe) off();
            unsubscribe.Clear();
            lobby = null;
            bound = false;
            rows = new List<CouchRow>();
            leftGame = new CouchLeftGame();
            known.Clear();
            away.Clear();
            resyncedThisAway.Clear();
            recentlyLost.Clear();
        }

        private void Reset()
        {
            state = CouchConnectionWords.StateConnecting;
            reason = "";
            endReason = "";
            host = false;
            sessionUp = false;
            hasBaseline = false;
            hostAway = false;
            hostId = "";
            hostName = "";
            rosterHostId = "";
            players.Clear();
        }

        // --- the session, as the game reports it ---------------------------------

        /// <summary>The game's session started: a host is live now, a guest syncs until <see cref="WorldArrived"/>.</summary>
        public void SessionStarted(SessionStart start)
        {
            // Over. A session that starts after the end must not rename the host the end names.
            if (state == CouchConnectionWords.StateEnded) return;
            host = start.IsHost;
            sessionUp = true;
            hostAway = false;
            if (!host)
            {
                var rosterHost = RosterHost(rows);
                hostId = First(start.AuthorityId, hostId, rosterHost?.UserId, rosterHostId);
                var row = Find(rows, hostId);
                hostName = First(start.AuthorityName, row?.Username, hostName);
                hasBaseline = !start.BaselineRequired;
            }
            Settle();
            // A guest whose host is already missing: away on couchgames.com, left elsewhere.
            FollowHost(rows);
        }

        /// <summary>A guest has the host's whole world: it is live. Later calls change nothing.</summary>
        public void WorldArrived()
        {
            hasBaseline = true;
            Settle();
        }

        /// <summary>
        /// The game's session stopped. link-reset, host-restarted, role-changed
        /// and link-rebuild resync (reconnecting); host-left ends host-left
        /// (on couchgames.com, a host still in the room is only away);
        /// roster-too-small, authorized-peer-left and reroute leave a host live;
        /// stopped ends left; anything else ends connection-lost. A stop before
        /// any start changes nothing.
        /// </summary>
        public void SessionStopped(string stopReason)
        {
            if (state == CouchConnectionWords.StateEnded || state == CouchConnectionWords.StateConnecting) return;
            sessionUp = false;
            if (host && CouchConnectionWords.Contains(CouchConnectionWords.HostStaysLiveStops, stopReason))
            {
                sessionUp = true; // the host's world runs on; the next start finds it live
                return;
            }
            if (CouchConnectionWords.Contains(CouchConnectionWords.ReconnectingStops, stopReason))
            {
                Enter(CouchConnectionWords.StateReconnecting, stopReason);
            }
            else if (stopReason == "host-left" && HostRoleUnheld())
            {
                // The roster names no host, but this guest's host is still in it: nothing has changed hands.
                Enter(CouchConnectionWords.StateReconnecting, "host-away");
            }
            else if (stopReason == "host-left" || (!host && stopReason == "roster-too-small"))
            {
                if (PlatformUi && !HostHandedOver())
                {
                    // On couchgames.com a host who left hands the role on, which the roster shows; until it does, a host the game lost is only away.
                    Enter(CouchConnectionWords.StateReconnecting, stopReason == "host-left" ? "host-away" : stopReason);
                }
                else if (stopReason == "host-left")
                {
                    End("host-left");
                }
                else
                {
                    End("connection-lost");
                }
            }
            else if (stopReason == "stopped")
            {
                End("left");
            }
            else
            {
                End("connection-lost");
            }
        }

        /// <summary>The standard driver is starting a new session: a connection that ended starts over at connecting, keeping the lobby and the player states.</summary>
        public void RestartForSession()
        {
            if (state != CouchConnectionWords.StateEnded) return;
            state = CouchConnectionWords.StateConnecting;
            reason = "";
            endReason = "";
            host = false;
            sessionUp = false;
            hasBaseline = false;
            hostAway = false;
            hostId = "";
            since = now;
            Log("ended -> connecting (new session)");
            StateChanged.Emit(CouchConnectionWords.StateConnecting, "");
        }

        /// <summary>The standard driver's stop: the player is done with the session, so it ends left.</summary>
        public void EndForSession() => End("left");

        /// <summary>Ends now with connection-lost, for a game that knows the connection is over.</summary>
        public void Fail() => End("connection-lost");

        /// <summary>The local player is done: ends left and lets go of the lobby.</summary>
        public void Leave()
        {
            End("left");
            Release();
        }

        // --- reading it ----------------------------------------------------------

        /// <summary>Runs the timers. Call it every frame or so with one clock, in ms.</summary>
        public void Poll(long nowMs)
        {
            now = nowMs;
            if (state == CouchConnectionWords.StateReconnecting && nowMs - since >= HoldMs) End("reconnect-timed-out");
            if (bound && leftGame.Tick(nowMs)) OnPlayers(rows);
            if (!bound) return;
            foreach (var pair in players.PairList())
            {
                var p = pair.Value;
                if (p.State == CouchConnectionWords.PlayerConnected && p.QuietSince >= 0 && nowMs - p.QuietSince >= CouchConnectionWords.AwayQuietMs) SetPlayer(pair.Key, CouchConnectionWords.PlayerAway);
            }
        }

        /// <summary>Another player's state: connected, away, or gone for one not (or no longer) in the room.</summary>
        public string PlayerState(string playerId)
        {
            return players.TryGetValue(playerId, out var p) && p.State != "" ? p.State : CouchConnectionWords.PlayerGone;
        }

        /// <summary>playerId to state, for every other player still tracked.</summary>
        public Dictionary<string, string> PlayersState()
        {
            var result = new Dictionary<string, string>();
            foreach (var pair in players.PairList()) if (pair.Value.State != "") result[pair.Key] = pair.Value.State;
            return result;
        }

        /// <summary>The lines an overlay shows now, in the platform's words; empty when it shows nothing, and always on couchgames.com.</summary>
        public List<string> OverlayLines()
        {
            var lines = new List<string>();
            if (PlatformUi) return lines;
            if (state == CouchConnectionWords.StateEnded)
            {
                lines.Add(CouchConnectionWords.DescribeEnd(endReason, hostName));
                return lines;
            }
            if (state == CouchConnectionWords.StateReconnecting && now - since >= CouchConnectionWords.OverlayDelayMs) lines.Add(CouchConnectionWords.Reconnecting);
            foreach (var pair in players.PairList()) if (pair.Value.State == CouchConnectionWords.PlayerAway) lines.Add(CouchConnectionWords.DescribeAway(pair.Value.Name));
            return lines;
        }

        /// <summary>Runs <paramref name="fn"/> each time the connection ends, after every <see cref="StateChanged"/> handler heard it. Returns the unsubscribe function.</summary>
        public Action AfterEnded(Action fn)
        {
            afterEnd.Add(fn);
            return () => afterEnd.Remove(fn);
        }

        // --- facts ---------------------------------------------------------------

        private string MyId() => lobby?.Me()?.UserId ?? "";

        /// <summary>A guest's host is still in the roster, which names no host.</summary>
        private bool HostRoleUnheld()
        {
            return !host && hostId != "" && RosterHost(rows) == null && !leftGame.HasLeft(hostId) && Find(rows, hostId) != null;
        }

        private bool HostHandedOver()
        {
            var rosterHost = RosterHost(rows);
            return rosterHost != null && hostId != "" && rosterHost.UserId != hostId && Find(rows, hostId) == null;
        }

        private void OnPlayers(IReadOnlyList<CouchRow> input)
        {
            var current = new List<CouchRow>(input);
            var me = MyId();
            rows = current;
            var statuses = new List<KeyValuePair<string, string>>();
            foreach (var r in current) if (r.UserId != "" && r.UserId != me) statuses.Add(new KeyValuePair<string, string>(r.UserId, r.Status));
            leftGame.Observe(statuses, now);
            if (!seeding) ResyncFromRoster(current, me);
            else SeedResync(current, me);

            var rosterHost = RosterHost(current);
            var previousHost = rosterHostId;
            if (rosterHost != null) rosterHostId = rosterHost.UserId;
            // Rule 3.4c: the host role on another member's row while a session runs.
            var moved = HostMoved(rosterHost);
            var movedFrom = moved ? hostId : "";
            if (moved && hostName == "") hostName = players.TryGetValue(hostId, out var oldHost) ? oldHost.Name : "";
            var localHost = Find(current, me)?.Role == "host" || host;
            var awayHostId = hostId != "" ? hostId : previousHost;

            var present = new HashSet<string>();
            foreach (var r in current)
            {
                var id = r.UserId;
                if (id == "" || id == me || leftGame.HasLeft(id)) continue;
                present.Add(id);
                if (!players.TryGetValue(id, out var p))
                {
                    p = new Tracked { Name = r.Username };
                    players[id] = p;
                    SetPlayer(id, CouchConnectionWords.PlayerConnected);
                }
                if (r.Username != "") p.Name = r.Username;
                if (r.Status == CouchConnectionWords.RosterAway)
                {
                    if (p.QuietSince < 0) p.QuietSince = now;
                }
                else
                {
                    p.QuietSince = -1;
                    if (p.State == CouchConnectionWords.PlayerAway) SetPlayer(id, CouchConnectionWords.PlayerConnected);
                }
            }
            foreach (var pair in players.PairList())
            {
                var id = pair.Key;
                if (present.Contains(id)) continue;
                if (PlatformUi && !localHost && id == awayHostId && id != movedFrom && state != CouchConnectionWords.StateEnded && !leftGame.HasLeft(id))
                {
                    // An away host is left out of the roster, not marked (decision 0078).
                    if (pair.Value.QuietSince < 0) pair.Value.QuietSince = now;
                    continue;
                }
                players.Remove(id);
                if (!seeding)
                {
                    PlayerStateChanged.Emit(id, CouchConnectionWords.PlayerGone);
                    Log($"{id} is gone");
                }
            }
            if (moved)
            {
                // The match was the old host's world, and nothing carries it to the new host, so it is over for every member, named for the old host.
                Log($"the host role moved from {movedFrom}");
                End("host-left");
                return;
            }
            FollowHost(current);
        }

        private CouchRow RosterHost(List<CouchRow> current)
        {
            var named = lobby?.Host();
            if (named != null) return Find(current, named.UserId) ?? named;
            foreach (var r in current) if (r.Role == "host") return r;
            return null;
        }

        private bool HostMoved(CouchRow rosterHost)
        {
            return hostId != "" && state != CouchConnectionWords.StateEnded && rosterHost != null && rosterHost.UserId != hostId;
        }

        private void FollowHost(List<CouchRow> current)
        {
            if (host || hostId == "" || current.Count == 0 || state == CouchConnectionWords.StateConnecting || state == CouchConnectionWords.StateEnded) return;
            var present = Find(current, hostId) != null;
            if (!present && !hostAway)
            {
                if (PlatformUi)
                {
                    hostAway = true;
                    Enter(CouchConnectionWords.StateReconnecting, "host-away");
                }
                else
                {
                    End("host-left");
                }
            }
            else if (present && hostAway)
            {
                hostAway = false;
                Settle();
            }
        }

        private void OnLobbyEvent(string name, object data)
        {
            if (name == CouchLobbyEvents.PeerReconnected)
            {
                var id = data is IDictionary<string, object> map && map.TryGetValue("userId", out var raw) ? raw as string : null;
                if (string.IsNullOrEmpty(id) || id == MyId()) return;
                if (resyncedThisAway.Remove(id)) return; // the roster already raised this return
                if (away.Contains(id)) resyncedThisAway.Add(id); // absorb the row coming back
                Resync(id, "peer-reconnected");
            }
            else if (name == CouchLobbyEvents.Reconnected)
            {
                var me = MyId();
                foreach (var id in known.ToList()) if (id != me) Resync(id, "peer-reconnected");
            }
        }

        private void SeedResync(List<CouchRow> current, string me)
        {
            known = new OrderedSet<string>();
            foreach (var r in current) if (r.UserId != "") known.Add(r.UserId);
            foreach (var r in current) if (r.UserId != "" && r.UserId != me && r.Status == CouchConnectionWords.RosterAway) away.Add(r.UserId);
        }

        private void ResyncFromRoster(List<CouchRow> current, string me)
        {
            var statuses = new OrderedMap<string, string>();
            foreach (var r in current) if (r.UserId != "") statuses[r.UserId] = r.Status;
            foreach (var id in known.ToList())
            {
                if (statuses.ContainsKey(id)) continue;
                away.Remove(id);
                resyncedThisAway.Remove(id);
                recentlyLost.Add(id);
                if (recentlyLost.Count > RecentlyLost) recentlyLost.Remove(recentlyLost.First());
            }
            foreach (var pair in statuses.PairList())
            {
                var id = pair.Key;
                if (id == me) continue;
                var isAway = pair.Value == CouchConnectionWords.RosterAway;
                if (isAway && !away.Contains(id))
                {
                    away.Add(id);
                    resyncedThisAway.Remove(id);
                }
                else if (!isAway && away.Contains(id))
                {
                    away.Remove(id);
                    if (!resyncedThisAway.Remove(id))
                    {
                        resyncedThisAway.Add(id); // absorb the event if it follows
                        Resync(id, "peer-reconnected");
                    }
                }
            }
            foreach (var id in statuses.KeyList())
            {
                if (known.Contains(id) || !recentlyLost.Remove(id)) continue;
                Resync(id, "peer-rejoined");
            }
            known = new OrderedSet<string>(statuses.KeyList());
        }

        private void Resync(string id, string why)
        {
            ResyncNeeded.Emit(id, why);
            Log($"{id} needs a resync ({why})");
        }

        // --- state ---------------------------------------------------------------

        private void Settle()
        {
            if (state == CouchConnectionWords.StateEnded || hostAway || !sessionUp) return;
            Enter(host || hasBaseline ? CouchConnectionWords.StateLive : CouchConnectionWords.StateSyncing, "");
        }

        private void Enter(string next, string why)
        {
            if (state == CouchConnectionWords.StateEnded || (state == next && reason == why)) return;
            var old = state;
            state = next;
            reason = why;
            since = now;
            Log($"{old} -> {next}{(why != "" ? $" ({why})" : "")}");
            StateChanged.Emit(next, why);
        }

        private void End(string why)
        {
            if (state == CouchConnectionWords.StateEnded) return;
            endReason = why;
            Enter(CouchConnectionWords.StateEnded, why);
            // Once every state handler has heard it, and only if none started a new session meanwhile.
            if (state == CouchConnectionWords.StateEnded) foreach (var fn in afterEnd.ToArray()) CouchNetLog.Guard("afterEnded", fn);
        }

        private void SetPlayer(string id, string playerState)
        {
            var p = players[id];
            if (p.State == playerState) return;
            p.State = playerState;
            if (seeding) return;
            PlayerStateChanged.Emit(id, playerState);
            Log($"{id} is {playerState}");
        }

        private void Log(string line)
        {
            if (LogEnabled) CouchNetLog.I($"CouchConnection: {line}");
        }

        private static CouchRow Find(IReadOnlyList<CouchRow> list, string id)
        {
            foreach (var r in list) if (r.UserId == id) return r;
            return null;
        }

        /// <summary>The first non-empty string, as JavaScript's || chain reads them.</summary>
        private static string First(params string[] values)
        {
            foreach (var v in values) if (!string.IsNullOrEmpty(v)) return v;
            return "";
        }
    }
}
