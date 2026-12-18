using System.Collections.Generic;

namespace Animo.CouchGames.Net
{
    /// <summary>
    /// The connection contract's constants and words (platform-dev
    /// docs/sdk-connection-contract.md, sections 3 to 5). The words are the
    /// platform's own, so a game off couchgames.com reads what players read on
    /// it. scripts/check_connection_conformance.py checks every value here
    /// against the contract's manifest.
    /// </summary>
    public static class CouchConnectionWords
    {
        public const string StateConnecting = "connecting";
        public const string StateSyncing = "syncing";
        public const string StateLive = "live";
        public const string StateReconnecting = "reconnecting";
        public const string StateEnded = "ended";
        public static readonly IReadOnlyList<string> ConnectionStates = new[] { "connecting", "syncing", "live", "reconnecting", "ended" };

        public const string PlayerConnected = "connected";
        public const string PlayerAway = "away";
        public const string PlayerGone = "gone";
        public static readonly IReadOnlyList<string> PlayerStates = new[] { "connected", "away", "gone" };

        /// <summary>Why a connection ended. <c>player-left</c> is a rollback match's, which this SDK doesn't run.</summary>
        public static readonly IReadOnlyList<string> EndReasons = new[] { "host-left", "connection-lost", "reconnect-timed-out", "left", "player-left" };

        /// <summary>Why a connection is reconnecting: a session stop the game reported, or one the SDK saw itself.</summary>
        public static readonly IReadOnlyList<string> ReconnectingReasons = new[] { "host-away", "own-connection", "link-reset", "host-restarted", "role-changed", "steam-link-gap", "link-rebuild", "roster-too-small" };

        /// <summary>Session stops that resync rather than end.</summary>
        public static readonly IReadOnlyList<string> ReconnectingStops = new[] { "link-reset", "host-restarted", "steam-link-gap", "role-changed", "link-rebuild" };

        /// <summary>Session stops a host's world runs on through: it stays live.</summary>
        public static readonly IReadOnlyList<string> HostStaysLiveStops = new[] { "roster-too-small", "authorized-peer-left", "reroute" };

        /// <summary>The roster status a row reads while its game runs.</summary>
        public const string RosterInGame = "playing";
        /// <summary>The roster status of a row whose player dropped.</summary>
        public const string RosterAway = "disconnected";

        /// <summary>A disconnected row is away only after this long, in ms.</summary>
        public const int AwayQuietMs = 10_000;
        /// <summary>"Reconnecting…" shows only after this long, so a quick resync shows nothing.</summary>
        public const int OverlayDelayMs = 1000;
        /// <summary>A row that read playing and now reads lobby or browsing has left the game after this long.</summary>
        public const int LeftGameSettleMs = 3000;
        /// <summary>Leaving the game this soon after coming back from disconnected is a reload...</summary>
        public const int LeftGameReloadWindowMs = 5000;
        /// <summary>...which counts as left only after this long (the platform's away limit).</summary>
        public const int LeftGameReloadSettleMs = 60_000;
        /// <summary>The longest reconnecting lasts on couchgames.com.</summary>
        public const int HoldWebMs = 65_000;
        /// <summary>The longest reconnecting lasts anywhere else.</summary>
        public const int HoldOtherMs = 60_000;

        public const string Reconnecting = "Reconnecting…";
        public const string PlayerAwayWords = "{name}'s away";
        public const string PlayerAwayNoName = "A player";
        public const string HostLeft = "{name} left the game";
        public const string HostLeftNoName = "The host";
        public const string ConnectionLost = "Lost the connection to the game";
        public const string ReconnectTimedOut = "Couldn't reconnect in time";
        public const string Left = "You left the game";
        public const string PlayerLeft = "{name} left the game";
        public const string PlayerLeftNoName = "A player";

        private static string Fill(string words, string name) => words.Replace("{name}", name);

        /// <summary>Player-facing text for an end reason. <paramref name="name"/> is the player who left: the host for host-left. An unknown reason reads as connection-lost.</summary>
        public static string DescribeEnd(string reason, string name = "")
        {
            switch (reason)
            {
                case "host-left": return Fill(HostLeft, string.IsNullOrEmpty(name) ? HostLeftNoName : name);
                case "player-left": return Fill(PlayerLeft, string.IsNullOrEmpty(name) ? PlayerLeftNoName : name);
                case "reconnect-timed-out": return ReconnectTimedOut;
                case "left": return Left;
                default: return ConnectionLost;
            }
        }

        /// <summary>"&lt;name&gt;'s away", or "A player's away" without a name.</summary>
        public static string DescribeAway(string name = "")
        {
            return Fill(PlayerAwayWords, string.IsNullOrEmpty(name) ? PlayerAwayNoName : name);
        }

        internal static bool Contains(IReadOnlyList<string> list, string value)
        {
            for (var i = 0; i < list.Count; i++) if (list[i] == value) return true;
            return false;
        }
    }

    /// <summary>
    /// Who left the running game but stayed in the room (contract rule 4.3,
    /// platform decision 0078). A port of the web SDK's LeftGame and the Godot
    /// SDK's CouchLeftGame.
    ///
    /// A row that read "playing" and now reads anything but "disconnected"
    /// left the game. Away is never leaving, and it cancels a wait. A row that
    /// never read "playing" is arriving, not leaving. A row that leaves the
    /// game within <see cref="CouchConnectionWords.LeftGameReloadWindowMs"/> of
    /// coming back from "disconnected" is reloading and counts as left only
    /// after <see cref="CouchConnectionWords.LeftGameReloadSettleMs"/>.
    /// </summary>
    public sealed class CouchLeftGame
    {
        private readonly HashSet<string> played = new HashSet<string>();
        private readonly HashSet<string> away = new HashSet<string>();
        private readonly Dictionary<string, long> backAt = new Dictionary<string, long>();
        private readonly List<KeyValuePair<string, long>> leftAt = new List<KeyValuePair<string, long>>();
        private readonly HashSet<string> left = new HashSet<string>();

        /// <summary>One roster, as playerId to status for every row but the local one, in roster order. Returns whether who has left changed.</summary>
        public bool Observe(IReadOnlyList<KeyValuePair<string, string>> statuses, long nowMs)
        {
            var changed = false;
            var ids = new HashSet<string>();
            foreach (var pair in statuses) ids.Add(pair.Key);
            foreach (var id in new List<string>(played))
            {
                if (ids.Contains(id)) continue;
                Forget(id);
                if (left.Remove(id)) changed = true;
            }
            foreach (var pair in statuses)
            {
                var id = pair.Key;
                var status = pair.Value;
                if (status == CouchConnectionWords.RosterAway)
                {
                    away.Add(id);
                    RemoveLeftAt(id);
                    continue;
                }
                if (away.Remove(id)) backAt[id] = nowMs;
                if (status == CouchConnectionWords.RosterInGame)
                {
                    played.Add(id);
                    RemoveLeftAt(id);
                    if (left.Remove(id)) changed = true;
                }
                else if (status == "")
                {
                    // A backend with no game status: not leaving.
                }
                else if (played.Contains(id) && !left.Contains(id) && !HasLeftAt(id))
                {
                    var reloading = backAt.TryGetValue(id, out var back) && nowMs - back <= CouchConnectionWords.LeftGameReloadWindowMs;
                    leftAt.Add(new KeyValuePair<string, long>(id, nowMs + (reloading ? CouchConnectionWords.LeftGameReloadSettleMs : CouchConnectionWords.LeftGameSettleMs)));
                }
            }
            return Tick(nowMs) || changed;
        }

        /// <summary>Waits that have run their time. Returns whether someone now counts as left.</summary>
        public bool Tick(long nowMs)
        {
            var changed = false;
            for (var i = 0; i < leftAt.Count;)
            {
                if (nowMs < leftAt[i].Value)
                {
                    i++;
                    continue;
                }
                left.Add(leftAt[i].Key);
                leftAt.RemoveAt(i);
                changed = true;
            }
            return changed;
        }

        public bool HasLeft(string id) => left.Contains(id);

        private bool HasLeftAt(string id)
        {
            foreach (var pair in leftAt) if (pair.Key == id) return true;
            return false;
        }

        private void RemoveLeftAt(string id)
        {
            leftAt.RemoveAll(pair => pair.Key == id);
        }

        private void Forget(string id)
        {
            played.Remove(id);
            away.Remove(id);
            backAt.Remove(id);
            RemoveLeftAt(id);
        }
    }
}
