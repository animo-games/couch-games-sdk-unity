using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Animo.CouchGames
{
    // Leaderboards (decision 0090). The platform answers each call with
    // `{ success, message }` plus the fields below and never throws; these
    // classes mirror those answers. Scores are whole numbers up to
    // CouchGamesSdk.MaxLeaderboardScore (2^53 - 1), so they are `long`; a
    // JavaScript number and JSON carry every one of them exactly.

    /// <summary>
    /// Which standings <see cref="CouchGamesSdk.GetLeaderboardAsync"/> reads.
    /// </summary>
    public enum CouchGamesStandings
    {
        /// <summary>The standings running now. The platform default.</summary>
        Current,

        /// <summary>
        /// The UTC day, week or month before the current one. An
        /// <c>all-time</c> or <c>per-experience</c> board refuses it.
        /// </summary>
        Previous
    }

    /// <summary>What <see cref="CouchGamesSdk.SubmitScoreAsync"/> answers.</summary>
    public sealed class CouchGamesScoreResult
    {
        public bool Success { get; }

        /// <summary>
        /// The platform's explanation. Empty on a plain success, but a success
        /// can carry one too: "Preview scores aren't saved" for a test score,
        /// "Scores from a second player's seat aren't saved" for a second seat
        /// on a shared screen, and, on a board that keeps a group's first game
        /// only, "This board keeps a group's first game only, and someone in
        /// this game has played it before, so the score wasn't kept". A room
        /// score whose group the platform couldn't establish fails with "The
        /// room couldn't be read, so the score wasn't saved; send it again"
        /// after the platform has already sent it three times.
        /// </summary>
        public string Message { get; }

        /// <summary>
        /// The line of the group that played, after the call: its kept score
        /// and its rank. Null when nothing was stored: every failure, a game a
        /// first-game-only board doesn't count, and a second player's seat.
        /// </summary>
        public CouchGamesScoreEntry Entry { get; }

        /// <summary>Whether the call changed the line's kept score.</summary>
        public bool Improved { get; }

        /// <summary>
        /// False for a line of anonymous players only (its
        /// <see cref="CouchGamesScoreEntry.Rank"/> is the place the score would
        /// take) and for a test score.
        /// </summary>
        public bool Ranked { get; }

        internal CouchGamesScoreResult(
            bool success,
            string message,
            CouchGamesScoreEntry entry,
            bool improved,
            bool ranked)
        {
            Success = success;
            Message = message ?? string.Empty;
            Entry = entry;
            Improved = improved;
            Ranked = ranked;
        }

        internal static CouchGamesScoreResult Failed(string message)
        {
            return new CouchGamesScoreResult(false, message, null, false, false);
        }

        internal static CouchGamesScoreResult FromBridge(BridgeResponse message)
        {
            if (message == null)
                return Failed("CouchGames.submitScore is unavailable");
            // Every failure stored nothing: no entry, not improved, not ranked.
            // A rejected promise arrives with its reason in `error` only.
            if (!message.success)
                return Failed(string.IsNullOrEmpty(message.message) ? message.error : message.message);

            var envelope = LeaderboardJson.Parse<ScoreEnvelope>(message.rawJson);
            var entry = message.hasEntry && envelope?.entry != null
                ? new CouchGamesScoreEntry(envelope.entry.score, envelope.entry.rank)
                : null;
            // A success without an entry (a game a first-game-only board
            // doesn't count, a second player's seat) stored nothing either.
            return new CouchGamesScoreResult(
                true,
                message.message,
                entry,
                entry != null && envelope.improved,
                entry != null && envelope.ranked);
        }
    }

    /// <summary>A line's kept score on a board and its rank.</summary>
    public sealed class CouchGamesScoreEntry
    {
        public long Score { get; }

        /// <summary>1 is first. For a line of anonymous players only, the place the score would take.</summary>
        public int Rank { get; }

        public CouchGamesScoreEntry(long score, int rank)
        {
            Score = score;
            Rank = rank;
        }
    }

    /// <summary>What <see cref="CouchGamesSdk.GetLeaderboardAsync"/> answers.</summary>
    public sealed class CouchGamesLeaderboardResult
    {
        public bool Success { get; }

        /// <summary>The platform's explanation. Empty on a success.</summary>
        public string Message { get; }

        /// <summary>The board's settings. Null on a failure.</summary>
        public CouchGamesLeaderboardBoard Board { get; }

        /// <summary>
        /// The top lines, then the lines around this player's best, in rank
        /// order with no line twice. A line is the group that played a game
        /// together; a line of anonymous players only isn't listed. Empty on a
        /// failure.
        /// </summary>
        public IReadOnlyList<CouchGamesLeaderboardEntry> Entries { get; }

        /// <summary>
        /// This player's best line, or null when they have none in these
        /// standings (and on a failure).
        /// </summary>
        public CouchGamesLeaderboardPlayer Player { get; }

        /// <summary>How many lines are ranked. 0 on a failure.</summary>
        public int Total { get; }

        internal CouchGamesLeaderboardResult(
            bool success,
            string message,
            CouchGamesLeaderboardBoard board,
            IReadOnlyList<CouchGamesLeaderboardEntry> entries,
            CouchGamesLeaderboardPlayer player,
            int total)
        {
            Success = success;
            Message = message ?? string.Empty;
            Board = board;
            Entries = entries ?? Array.Empty<CouchGamesLeaderboardEntry>();
            Player = player;
            Total = total;
        }

        internal static CouchGamesLeaderboardResult Failed(string message)
        {
            return new CouchGamesLeaderboardResult(false, message, null, null, null, 0);
        }

        internal static CouchGamesLeaderboardResult FromBridge(BridgeResponse message)
        {
            if (message == null)
                return Failed("CouchGames.getLeaderboard is unavailable");
            // A failed read answers only success and message.
            if (!message.success)
                return Failed(string.IsNullOrEmpty(message.message) ? message.error : message.message);

            var envelope = LeaderboardJson.Parse<LeaderboardEnvelope>(message.rawJson);
            if (envelope == null)
                return Failed("The leaderboard answer could not be read");

            var board = message.hasBoard && envelope.board != null
                ? new CouchGamesLeaderboardBoard(
                    envelope.board.key,
                    envelope.board.name,
                    envelope.board.number,
                    envelope.board.wins,
                    envelope.board.standings)
                : null;
            var entries = new List<CouchGamesLeaderboardEntry>();
            if (envelope.entries != null)
            {
                foreach (var entry in envelope.entries)
                {
                    if (entry != null)
                    {
                        entries.Add(new CouchGamesLeaderboardEntry(
                            entry.rank, entry.score, entry.isPlayer, MembersOf(entry.members)));
                    }
                }
            }
            var player = message.hasPlayer && envelope.player != null
                ? new CouchGamesLeaderboardPlayer(
                    envelope.player.score,
                    envelope.player.rank,
                    envelope.player.ranked,
                    MembersOf(envelope.player.members))
                : null;
            return new CouchGamesLeaderboardResult(true, message.message, board, entries, player, envelope.total);
        }

        // JsonUtility reads a null string as an empty one, so the bridge marks
        // each member whose name was a string with `hasName`.
        private static CouchGamesLeaderboardMember[] MembersOf(LeaderboardMemberEnvelope[] members)
        {
            if (members == null)
                return Array.Empty<CouchGamesLeaderboardMember>();
            return members
                .Where(member => member != null)
                .Select(member => new CouchGamesLeaderboardMember(
                    member.hasName ? member.name : null,
                    member.guest,
                    member.isPlayer,
                    string.IsNullOrEmpty(member.avatarUrl) ? null : member.avatarUrl))
                .ToArray();
        }
    }

    /// <summary>
    /// A board's settings, as set on the game's Leaderboards tab. The strings
    /// are the platform's own values.
    /// </summary>
    public sealed class CouchGamesLeaderboardBoard
    {
        public string Key { get; }
        public string Name { get; }

        /// <summary>
        /// "points", "time" or "count": only how to write the score. A "time"
        /// board's scores are milliseconds.
        /// </summary>
        public string Number { get; }

        /// <summary>"higher" or "lower": which score ranks first.</summary>
        public string Wins { get; }

        /// <summary>"all-time", "daily", "weekly", "monthly" or "per-experience".</summary>
        public string Standings { get; }

        public CouchGamesLeaderboardBoard(string key, string name, string number, string wins, string standings)
        {
            Key = key ?? string.Empty;
            Name = name ?? string.Empty;
            Number = number ?? string.Empty;
            Wins = wins ?? string.Empty;
            Standings = standings ?? string.Empty;
        }
    }

    /// <summary>
    /// One line of <see cref="CouchGamesLeaderboardResult.Entries"/>: the
    /// group that played a game together, with its score and place.
    /// </summary>
    public sealed class CouchGamesLeaderboardEntry
    {
        public int Rank { get; }

        public long Score { get; }

        /// <summary>True when this player is in the line.</summary>
        public bool IsPlayer { get; }

        /// <summary>
        /// Who played: this player first, then the others with a name by name,
        /// then guests.
        /// </summary>
        public IReadOnlyList<CouchGamesLeaderboardMember> Members { get; }

        public CouchGamesLeaderboardEntry(
            int rank,
            long score,
            bool isPlayer,
            IReadOnlyList<CouchGamesLeaderboardMember> members)
        {
            Rank = rank;
            Score = score;
            IsPlayer = isPlayer;
            Members = members ?? Array.Empty<CouchGamesLeaderboardMember>();
        }
    }

    /// <summary>This player's best line in <see cref="CouchGamesLeaderboardResult"/>.</summary>
    public sealed class CouchGamesLeaderboardPlayer
    {
        public long Score { get; }

        /// <summary>For a line of anonymous players only, the place the score would take.</summary>
        public int Rank { get; }

        /// <summary>False for a line of anonymous players only.</summary>
        public bool Ranked { get; }

        /// <summary>Who played, ordered as in <see cref="CouchGamesLeaderboardEntry.Members"/>.</summary>
        public IReadOnlyList<CouchGamesLeaderboardMember> Members { get; }

        public CouchGamesLeaderboardPlayer(
            long score,
            int rank,
            bool ranked,
            IReadOnlyList<CouchGamesLeaderboardMember> members)
        {
            Score = score;
            Rank = rank;
            Ranked = ranked;
            Members = members ?? Array.Empty<CouchGamesLeaderboardMember>();
        }
    }

    /// <summary>One player in a line.</summary>
    public sealed class CouchGamesLeaderboardMember
    {
        /// <summary>
        /// A confirmed username, else the player's handle on this board. Null
        /// for a guest: show "a guest".
        /// </summary>
        public string Name { get; }

        /// <summary>True for a player with no account.</summary>
        public bool Guest { get; }

        /// <summary>True for the player reading.</summary>
        public bool IsPlayer { get; }

        /// <summary>
        /// The member's avatar, a square 128 px PNG address, or null for a
        /// guest and a member who wears none. Load it with
        /// <see cref="CouchGamesSdk.LoadAvatarAsync"/>.
        /// </summary>
        public string AvatarUrl { get; }

        public CouchGamesLeaderboardMember(string name, bool guest, bool isPlayer)
            : this(name, guest, isPlayer, null)
        {
        }

        public CouchGamesLeaderboardMember(string name, bool guest, bool isPlayer, string avatarUrl)
        {
            Name = name;
            Guest = guest;
            IsPlayer = isPlayer;
            AvatarUrl = string.IsNullOrEmpty(avatarUrl) ? null : avatarUrl;
        }
    }

    // JsonUtility reads a null object as an empty one, so whether `entry`,
    // `board` and `player` were present travels as the bridge's has* flags.
    // It reads a null string as an empty one too, so the bridge adds `hasName`
    // to each line member, true when the member's `name` is a string.
    internal static class LeaderboardJson
    {
        internal static T Parse<T>(string rawJson) where T : class
        {
            if (string.IsNullOrEmpty(rawJson) || !rawJson.TrimStart().StartsWith("{"))
                return null;
            try
            {
                return JsonUtility.FromJson<T>(rawJson);
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Couch Games: leaderboard answer could not be read: {exception.Message}");
                return null;
            }
        }
    }

    [Serializable]
    internal sealed class ScoreEnvelope
    {
        public ScoreEntryEnvelope entry = null;
        public bool improved = false;
        public bool ranked = false;
    }

    [Serializable]
    internal sealed class ScoreEntryEnvelope
    {
        public long score = 0;
        public int rank = 0;
    }

    [Serializable]
    internal sealed class LeaderboardEnvelope
    {
        public LeaderboardBoardEnvelope board = null;
        public LeaderboardEntryEnvelope[] entries = null;
        public LeaderboardPlayerEnvelope player = null;
        public int total = 0;
    }

    [Serializable]
    internal sealed class LeaderboardBoardEnvelope
    {
        public string key = "";
        public string name = "";
        public string number = "";
        public string wins = "";
        public string standings = "";
    }

    [Serializable]
    internal sealed class LeaderboardEntryEnvelope
    {
        public int rank = 0;
        public long score = 0;
        public bool isPlayer = false;
        public LeaderboardMemberEnvelope[] members = null;
    }

    [Serializable]
    internal sealed class LeaderboardPlayerEnvelope
    {
        public long score = 0;
        public int rank = 0;
        public bool ranked = false;
        public LeaderboardMemberEnvelope[] members = null;
    }

    [Serializable]
    internal sealed class LeaderboardMemberEnvelope
    {
        public string name = "";
        public bool hasName = false;
        public bool guest = false;
        public bool isPlayer = false;
        // JsonUtility reads a null avatarUrl as "", which no address is.
        public string avatarUrl = "";
    }
}
