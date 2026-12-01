using System;
using System.Collections.Generic;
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
        /// on a shared screen.
        /// </summary>
        public string Message { get; }

        /// <summary>
        /// The player's standing on the board after the call: their kept score
        /// and its rank. Null when nothing was stored: every failure, and a
        /// second player's seat.
        /// </summary>
        public CouchGamesScoreEntry Entry { get; }

        /// <summary>Whether the call changed the player's kept score.</summary>
        public bool Improved { get; }

        /// <summary>
        /// False for an anonymous player (their <see cref="CouchGamesScoreEntry.Rank"/>
        /// is the place the score would take) and for a test score.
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
            // A success without an entry (a second player's seat) stored
            // nothing either.
            return new CouchGamesScoreResult(
                true,
                message.message,
                entry,
                entry != null && envelope.improved,
                entry != null && envelope.ranked);
        }
    }

    /// <summary>A player's kept score on a board and its rank.</summary>
    public sealed class CouchGamesScoreEntry
    {
        public long Score { get; }

        /// <summary>1 is first. For an anonymous player, the place the score would take.</summary>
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
        /// The top, then the players around this one, in rank order with no
        /// entry twice. For an anonymous player, ranked players only. Empty on
        /// a failure.
        /// </summary>
        public IReadOnlyList<CouchGamesLeaderboardEntry> Entries { get; }

        /// <summary>
        /// This player's score and rank, or null when they have no score in
        /// these standings (and on a failure).
        /// </summary>
        public CouchGamesLeaderboardPlayer Player { get; }

        /// <summary>How many players are ranked. 0 on a failure.</summary>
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
                        entries.Add(new CouchGamesLeaderboardEntry(entry.rank, entry.name, entry.score, entry.isPlayer));
                }
            }
            var player = message.hasPlayer && envelope.player != null
                ? new CouchGamesLeaderboardPlayer(envelope.player.score, envelope.player.rank, envelope.player.ranked)
                : null;
            return new CouchGamesLeaderboardResult(true, message.message, board, entries, player, envelope.total);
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

    /// <summary>One row of <see cref="CouchGamesLeaderboardResult.Entries"/>.</summary>
    public sealed class CouchGamesLeaderboardEntry
    {
        public int Rank { get; }

        /// <summary>What the Canvas board shows: a confirmed username or a generated handle.</summary>
        public string Name { get; }

        public long Score { get; }

        /// <summary>True on this player's own row.</summary>
        public bool IsPlayer { get; }

        public CouchGamesLeaderboardEntry(int rank, string name, long score, bool isPlayer)
        {
            Rank = rank;
            Name = name ?? string.Empty;
            Score = score;
            IsPlayer = isPlayer;
        }
    }

    /// <summary>This player's place in <see cref="CouchGamesLeaderboardResult"/>.</summary>
    public sealed class CouchGamesLeaderboardPlayer
    {
        public long Score { get; }

        /// <summary>For an anonymous player, the place the score would take.</summary>
        public int Rank { get; }

        /// <summary>False for an anonymous player.</summary>
        public bool Ranked { get; }

        public CouchGamesLeaderboardPlayer(long score, int rank, bool ranked)
        {
            Score = score;
            Rank = rank;
            Ranked = ranked;
        }
    }

    // JsonUtility reads a null object as an empty one, so whether `entry`,
    // `board` and `player` were present travels as the bridge's has* flags.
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
        public string name = "";
        public long score = 0;
        public bool isPlayer = false;
    }

    [Serializable]
    internal sealed class LeaderboardPlayerEnvelope
    {
        public long score = 0;
        public int rank = 0;
        public bool ranked = false;
    }
}
