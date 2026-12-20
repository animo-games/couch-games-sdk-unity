using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;

namespace Animo.CouchGames
{
    /// <summary>
    /// Controls for the mock backend used in the Editor and non-platform
    /// builds. The mock simulates the platform's save no-clobber guard, so
    /// every path documented under "Saves" in the README is reachable without
    /// the real platform.
    /// </summary>
    public static class CouchGamesMock
    {
        /// <summary>
        /// Name of the default experience folder: a <c>CouchGamesExperience</c>
        /// folder at the Unity project root in the Editor, or next to the
        /// executable's data folder in a standalone build.
        /// </summary>
        public const string DefaultExperienceFilesFolderName = "CouchGamesExperience";

        private static string _experienceFilesDirectory;
        private static bool _fullscreen;
        private static bool _muteAudio;

        /// <summary>
        /// The challenges the mock archive lists, oldest first. The mock starts
        /// on "mock-experience"; an empty list stands in for the campaign-first
        /// lock. Lives in memory only: configure it each run.
        /// </summary>
        public static IList<CouchGamesMockExperience> Experiences { get; } =
            new List<CouchGamesMockExperience>
            {
                new CouchGamesMockExperience
                {
                    Id = "mock-experience",
                    Title = "Mock Experience",
                    ActivatedAt = "2026-01-01T00:00:00.000Z",
                    Live = true
                }
            };

        /// <summary>
        /// The streak the mock answers as <see cref="CouchGamesResponse.Streak"/>
        /// on <see cref="CouchGamesSdk.ListExperiencesAsync"/> and
        /// <see cref="CouchGamesSdk.GameplayCompleteAsync"/>. The mock does not
        /// count completions: set the value you want to show. In memory only.
        /// </summary>
        public static int Streak { get; set; }

        /// <summary>
        /// How the mock session was launched, as <see cref="CouchGamesSdk.PlayMode"/>
        /// reports it: null (a plain single-player launch), "1-device" or
        /// "2-devices". Use <see cref="SelectPlayMode"/> to change it the way the
        /// platform does, raising <see cref="CouchGamesSdk.PlayModeSelected"/>.
        /// </summary>
        public static string PlayMode { get; set; }

        /// <summary>The mock session's code, as <see cref="CouchGamesSdk.ShareCode"/> reports it.</summary>
        public static string ShareCode { get; set; }

        /// <summary>Pretend this client joined someone else's session (<see cref="CouchGamesSdk.IsJoining"/>).</summary>
        public static bool IsJoining { get; set; }

        /// <summary>Sets the play mode and code and raises <see cref="CouchGamesSdk.PlayModeSelected"/>.</summary>
        public static void SelectPlayMode(string mode, string code)
        {
            PlayMode = mode;
            ShareCode = code;
            CouchGamesSdk.RaisePlayModeSelected(mode ?? string.Empty, code ?? string.Empty);
        }

        /// <summary>
        /// The platform's fullscreen as the mock reports it.
        /// <see cref="CouchGamesSdk.RequestFullscreenAsync"/> and
        /// <see cref="CouchGamesSdk.ExitFullscreenAsync"/> flip it; set it
        /// yourself to rehearse the player changing it (the play bar, Esc),
        /// which raises <see cref="CouchGamesSdk.FullscreenChanged"/> as the
        /// platform does. In memory only.
        /// </summary>
        public static bool Fullscreen
        {
            get => _fullscreen;
            set
            {
                if (_fullscreen == value)
                    return;
                _fullscreen = value;
                CouchGamesSdk.RaiseFullscreenChanged(value);
            }
        }

        /// <summary>
        /// False rehearses a phone, which always plays fullscreen: the calls
        /// change nothing and <see cref="CouchGamesSdk.CanToggleFullscreen"/> is false.
        /// </summary>
        public static bool FullscreenToggleable { get; set; } = true;

        /// <summary>
        /// The platform's mute setting. Setting it raises
        /// <see cref="CouchGamesSdk.SettingsChanged"/>, as the platform's own
        /// control would. In memory only.
        /// </summary>
        public static bool MuteAudio
        {
            get => _muteAudio;
            set
            {
                if (_muteAudio == value)
                    return;
                _muteAudio = value;
                CouchGamesSdk.RaiseSettingsChanged(new CouchGamesSettings(value));
            }
        }

        /// <summary>
        /// The boards the mock answers <see cref="CouchGamesSdk.SubmitScoreAsync"/>
        /// and <see cref="CouchGamesSdk.GetLeaderboardAsync"/> from, as you'd
        /// declare them on the Leaderboards tab. Starts empty, so add your
        /// boards' keys. In memory only: configure it each run.
        /// </summary>
        public static IList<CouchGamesMockLeaderboard> Leaderboards { get; } = new List<CouchGamesMockLeaderboard>();

        /// <summary>
        /// False rehearses an anonymous player: their scores are kept but not
        /// ranked, <see cref="CouchGamesSdk.RequestSignInAsync"/> succeeds, and
        /// signed in it answers "Already signed in". The mock doesn't sign
        /// anyone in. In memory only.
        /// </summary>
        public static bool SignedIn
        {
            get => _signedIn;
            set
            {
                if (_signedIn == value)
                    return;
                _signedIn = value;
                CouchGamesRuntime.RefreshMockLocalAvatar();
            }
        }

        private static bool _signedIn = true;
        private static string _localAvatarUrl;

        /// <summary>
        /// The local player's avatar address, as the platform hands games one,
        /// or null for none. The roster, leaderboard lines and
        /// <see cref="CouchGamesSdk.GetPlayerAsync"/> carry it while
        /// <see cref="SignedIn"/> is true; setting it updates the roster. Set
        /// it to an image address to see how the game draws avatars. In
        /// memory only.
        /// </summary>
        public static string LocalAvatarUrl
        {
            get => _localAvatarUrl;
            set
            {
                _localAvatarUrl = value;
                CouchGamesRuntime.RefreshMockLocalAvatar();
            }
        }

        internal static string LocalAvatar =>
            SignedIn && !string.IsNullOrEmpty(_localAvatarUrl) ? _localAvatarUrl : null;

        /// <summary>
        /// Every <see cref="CouchGamesSdk.Track"/> call this run, oldest first:
        /// what the platform would have queued. The mock sends nothing anywhere.
        /// </summary>
        public static List<CouchGamesMockEvent> TrackedEvents { get; } = new List<CouchGamesMockEvent>();

        /// <summary>
        /// The local folder that stands in for the current experience's files.
        /// Every file directly inside it is served by basename through
        /// <see cref="CouchGamesSdk.Experience"/>; subfolders, dotfiles, and
        /// Unity <c>.meta</c> files are ignored.
        ///
        /// A relative path resolves against the project root in the Editor.
        /// Set to null to restore the default
        /// (<see cref="DefaultExperienceFilesFolderName"/>). Read on every call,
        /// so files added or removed while playing show up immediately.
        /// </summary>
        public static string ExperienceFilesDirectory
        {
            get
            {
                var root = Path.GetDirectoryName(Application.dataPath) ?? ".";
                if (string.IsNullOrEmpty(_experienceFilesDirectory))
                    return Path.Combine(root, DefaultExperienceFilesFolderName);
                return Path.IsPathRooted(_experienceFilesDirectory)
                    ? _experienceFilesDirectory
                    : Path.GetFullPath(Path.Combine(root, _experienceFilesDirectory));
            }
            set => _experienceFilesDirectory = value;
        }

        /// <summary>
        /// Pretend this session never read the stored save, so the next
        /// whole-document <see cref="CouchGamesSdk.SaveGameAsync{T}"/> is
        /// refused the way the platform refuses a joined guest's blind write.
        /// No-op when nothing is stored.
        ///
        /// Recovery works as documented: call
        /// <see cref="CouchGamesSdk.LoadSaveResultAsync"/>, merge into what it
        /// returns, and the next write is admitted again.
        /// </summary>
        public static void SimulateUnreadSave()
        {
            CouchGamesRuntime.Instance.SimulateMockUnreadSave();
        }

        /// <summary>
        /// Makes <see cref="CouchGamesSdk.LoadSaveResultAsync"/> report
        /// Unavailable -- a save may exist and could not be read, so callers
        /// must not treat the player as new.
        /// </summary>
        public static bool SimulateLoadUnavailable
        {
            get => CouchGamesRuntime.Instance.MockSimulateLoadUnavailable;
            set => CouchGamesRuntime.Instance.MockSimulateLoadUnavailable = value;
        }

        /// <summary>
        /// Makes <see cref="CouchGamesSdk.LoadSaveResultAsync"/> report
        /// HostAuthoritative -- pretend this player joined someone else's
        /// session, so the payload is their own save but the host owns the
        /// shared board.
        /// </summary>
        public static bool SimulateHostAuthoritative
        {
            get => CouchGamesRuntime.Instance.MockSimulateHostAuthoritative;
            set => CouchGamesRuntime.Instance.MockSimulateHostAuthoritative = value;
        }

        /// <summary>Deletes all persisted mock data (saves, stats, metadata, achievements).</summary>
        public static void ClearData()
        {
            CouchGamesRuntime.Instance.ClearMockData();
        }
    }

    /// <summary>
    /// An entry in <see cref="CouchGamesMock.Experiences"/>. Nullable values
    /// are written explicitly because JsonUtility does not support nullable integers.
    /// <see cref="State"/> is the local player's. The row's <c>players</c> map
    /// lists every mock lobby member: the local player at <see cref="State"/>,
    /// the others at their <see cref="PlayerStates"/> entry, or "none".
    /// </summary>
    public sealed class CouchGamesMockExperience
    {
        public string Id { get; set; }
        public int? ExperienceIndex { get; set; }
        public int? Number { get; set; }
        public string Title { get; set; }
        public string ActivatedAt { get; set; }
        public bool Live { get; set; }
        public string State { get; set; } = "none";

        /// <summary>Other mock lobby members' states, by userId.</summary>
        public IDictionary<string, string> PlayerStates { get; } = new Dictionary<string, string>();

        internal string ToJson(IEnumerable<CouchLobbyPlayer> members, string localUserId)
        {
            var players = (members ?? Enumerable.Empty<CouchLobbyPlayer>())
                .Select(member => member?.UserId)
                .Where(userId => !string.IsNullOrEmpty(userId))
                .Select(userId => CouchGamesSdk.JsonString(userId) + ":" +
                                  CouchGamesSdk.JsonString(StateOf(userId, localUserId)));
            return "{\"id\":" + CouchGamesSdk.JsonString(Id) +
                   ",\"experienceIndex\":" + IndexJson +
                   ",\"number\":" + NumberJson +
                   ",\"title\":" + CouchGamesSdk.JsonString(Title) +
                   ",\"activatedAt\":" + CouchGamesSdk.JsonString(ActivatedAt) +
                   ",\"live\":" + (Live ? "true" : "false") +
                   ",\"state\":" + CouchGamesSdk.JsonString(State) +
                   ",\"players\":{" + string.Join(",", players) + "}}";
        }

        private string StateOf(string userId, string localUserId)
        {
            if (userId == localUserId)
                return State;
            return PlayerStates.TryGetValue(userId, out var state) && state != null ? state : "none";
        }

        internal string IndexJson => ExperienceIndex?.ToString(CultureInfo.InvariantCulture) ?? "null";
        internal string NumberJson => Number?.ToString(CultureInfo.InvariantCulture) ?? "null";
    }

    /// <summary>
    /// An entry in <see cref="CouchGamesMock.Leaderboards"/>. The settings take
    /// the platform's values; <see cref="Repeat"/> is which score a line keeps.
    /// The mock keeps one set of standings per board: it never starts a new
    /// day, week, month or experience, and its previous standings are empty.
    ///
    /// A submit goes to the line of the group playing: the local player and
    /// every other player in the mock lobby (<see cref="CouchGamesLobby.AddMockGuest"/>),
    /// matched by username. Those others always have accounts.
    /// </summary>
    public sealed class CouchGamesMockLeaderboard
    {
        public string Key { get; set; }
        public string Name { get; set; }

        /// <summary>"points", "time" or "count".</summary>
        public string Number { get; set; } = "points";

        /// <summary>"higher" or "lower".</summary>
        public string Wins { get; set; } = "higher";

        /// <summary>
        /// "best", "latest", "total" or "first". A "first" board answers a
        /// group that has a line with that line unchanged, and counts a new
        /// group's game only when nobody in it has played on the board before:
        /// has a line here or played a game the board didn't count.
        /// </summary>
        public string Repeat { get; set; } = "best";

        /// <summary>"all-time", "daily", "weekly", "monthly" or "per-experience".</summary>
        public string Standings { get; set; } = "all-time";

        /// <summary>The lowest and highest believable scores; null for no bound.</summary>
        public long? Lowest { get; set; }

        public long? Highest { get; set; }

        /// <summary>
        /// The board's lines, in the order they set their scores: a tie ranks
        /// the earlier one first. A submit that changes a line's score moves it
        /// to the end; one from a new group adds a line there.
        /// </summary>
        public IList<CouchGamesMockLine> Lines { get; } = new List<CouchGamesMockLine>();

        // Who played a game a "first" board didn't count, by CouchGamesMockMember.Key.
        internal HashSet<string> Played { get; } = new HashSet<string>();
    }

    /// <summary>
    /// A line on a <see cref="CouchGamesMockLeaderboard"/>: the group that
    /// played, and its kept score. A line with no account in it is unranked.
    /// </summary>
    public sealed class CouchGamesMockLine
    {
        public long Score { get; set; }

        public IList<CouchGamesMockMember> Members { get; } = new List<CouchGamesMockMember>();
    }

    /// <summary>One player in a <see cref="CouchGamesMockLine"/>.</summary>
    public sealed class CouchGamesMockMember
    {
        /// <summary>
        /// True for the local player, whose name is the mock lobby's and who is
        /// a guest while <see cref="CouchGamesMock.SignedIn"/> is false.
        /// </summary>
        public bool IsPlayer { get; set; }

        /// <summary>
        /// A confirmed username or handle; a mock lobby player's username puts
        /// them in your group's line. Ignored for a guest and the local player.
        /// </summary>
        public string Name { get; set; }

        /// <summary>No account: read back with a null name.</summary>
        public bool Guest { get; set; }

        /// <summary>The local player, for a line you set up yourself.</summary>
        public static CouchGamesMockMember Player => new CouchGamesMockMember { IsPlayer = true };

        internal bool IsGuest => IsPlayer ? !CouchGamesMock.SignedIn : Guest;

        // Who this member is across lines: the local player, a named player,
        // or nobody (a guest who isn't the local player is never the same
        // player twice).
        internal string Key => IsPlayer ? "player" : Guest || Name == null ? null : "name:" + Name;
    }

    /// <summary>One <see cref="CouchGamesSdk.Track"/> call the mock recorded.</summary>
    public sealed class CouchGamesMockEvent
    {
        public string Name { get; set; }
        public string PropertiesJson { get; set; }
    }
}
