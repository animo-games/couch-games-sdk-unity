using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Animo.CouchGames
{
    [DefaultExecutionOrder(-10000)]
    internal sealed class CouchGamesRuntime : MonoBehaviour
    {
        private const string RuntimeObjectName = "[Couch Games SDK]";
        private const string MockDirectoryName = "couch_games_mock";
        private static CouchGamesRuntime _instance;

        private readonly Dictionary<int, TaskCompletionSource<BridgeResponse>> _requests =
            new Dictionary<int, TaskCompletionSource<BridgeResponse>>();
        private readonly Dictionary<int, TaskCompletionSource<ExperienceFileResult>> _fileRequests =
            new Dictionary<int, TaskCompletionSource<ExperienceFileResult>>();
        private readonly List<CouchLobbyPlayer> _mockPlayers = new List<CouchLobbyPlayer>();
        private MockStore _mockStore;
        private string _mockExperienceId = "mock-experience";
        private CouchGamesMockExperience _mockExperience;
#if UNITY_WEBGL && !UNITY_EDITOR
        private int _requestId;
#endif
        private int _nextGuest = 1;
        private long _gameplayStartedAt = -1;

        // The stored revision this simulated session has seen. Set to the
        // stored revision at startup, the way the platform hands a session its
        // save, so the editor's normal save-without-loading flow keeps working
        // unchanged.
        private long _mockSessionKnownRevision;

        /// <summary>
        /// Makes <see cref="LoadSaveResultMock"/> report Unavailable -- a save
        /// may exist and could not be read, so callers must not treat the
        /// player as new.
        /// </summary>
        internal bool MockSimulateLoadUnavailable { get; set; }

        /// <summary>
        /// Makes <see cref="LoadSaveResultMock"/> report HostAuthoritative --
        /// this player joined someone else's session, so the payload is their
        /// own save and the host owns the shared board.
        /// </summary>
        internal bool MockSimulateHostAuthoritative { get; set; }

        internal static CouchGamesRuntime Instance
        {
            get
            {
                if (_instance != null)
                    return _instance;

                var gameObject = new GameObject(RuntimeObjectName);
                DontDestroyOnLoad(gameObject);
                _instance = gameObject.AddComponent<CouchGamesRuntime>();
                return _instance;
            }
        }

        internal bool IsAvailable { get; private set; }
        internal bool IsMock { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Bootstrap()
        {
            _ = Instance;
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(gameObject);

#if UNITY_WEBGL && !UNITY_EDITOR
            IsAvailable = CGU_IsAvailable() != 0;
            IsMock = !IsAvailable;
#else
            IsAvailable = true;
            IsMock = true;
#endif

            if (IsMock)
                InitializeMock();
        }

        private void Update()
        {
            CouchGamesNet.Poll();
        }

        internal Task InitializeAsync()
        {
            if (IsMock)
                return Task.CompletedTask;

#if UNITY_WEBGL && !UNITY_EDITOR
            var lobbyAvailable = CGU_InitializeLobby(
                gameObject.name,
                nameof(OnCouchGamesLobbyEvent),
                nameof(OnCouchGamesPlayersChanged),
                nameof(OnCouchGamesIdentity),
                nameof(OnCouchGamesCurrentGame)) != 0;
            CouchGamesSdk.Lobby.IsAvailable = lobbyAvailable;
            CGU_InitializePlayMode(gameObject.name, nameof(OnCouchGamesPlayMode));
            CouchGamesSdk.WebRtc.IsAvailable =
                CGU_InitializeWebRtc(gameObject.name, nameof(OnCouchGamesWebRtc)) != 0;
            CGU_InitializeFullscreen(gameObject.name, nameof(OnCouchGamesFullscreen));
            CGU_InitializeSettings(gameObject.name, nameof(OnCouchGamesSettings));
#endif
            return Task.CompletedTask;
        }

        /// <summary>How this session was launched: the platform's, or the mock's settings.</summary>
        internal PlayStateEnvelope GetPlayState()
        {
            if (IsMock)
            {
                return new PlayStateEnvelope
                {
                    mode = CouchGamesMock.PlayMode ?? string.Empty,
                    code = CouchGamesMock.ShareCode ?? string.Empty,
                    joining = CouchGamesMock.IsJoining
                };
            }
#if UNITY_WEBGL && !UNITY_EDITOR
            var json = PointerToStringAndFree(CGU_GetPlayState());
            return string.IsNullOrEmpty(json)
                ? new PlayStateEnvelope()
                : JsonUtility.FromJson<PlayStateEnvelope>(json) ?? new PlayStateEnvelope();
#else
            return new PlayStateEnvelope();
#endif
        }

        /// <summary>The platform's fullscreen, or the mock's.</summary>
        internal FullscreenStateEnvelope GetFullscreenState()
        {
            if (IsMock)
            {
                return new FullscreenStateEnvelope
                {
                    available = true,
                    fullscreen = CouchGamesMock.Fullscreen,
                    canToggle = CouchGamesMock.FullscreenToggleable
                };
            }
#if UNITY_WEBGL && !UNITY_EDITOR
            var json = PointerToStringAndFree(CGU_GetFullscreenState());
            return string.IsNullOrEmpty(json)
                ? new FullscreenStateEnvelope()
                : JsonUtility.FromJson<FullscreenStateEnvelope>(json) ?? new FullscreenStateEnvelope();
#else
            return new FullscreenStateEnvelope();
#endif
        }

        /// <summary>The platform's settings for the game, or the mock's; a new copy each call.</summary>
        internal CouchGamesSettings GetSettings()
        {
            if (IsMock)
                return new CouchGamesSettings(CouchGamesMock.MuteAudio);
#if UNITY_WEBGL && !UNITY_EDITOR
            return new CouchGamesSettings(CGU_GetMuteAudio() != 0);
#else
            return new CouchGamesSettings(false);
#endif
        }

        /// <summary>Whether the platform has this call; older builds lack newer ones. The mock has them all.</summary>
        internal bool HasCall(string method)
        {
            if (IsMock)
                return true;
#if UNITY_WEBGL && !UNITY_EDITOR
            return CGU_HasCall(method) != 0;
#else
            return false;
#endif
        }

        internal async Task<CouchGamesResponse> InvokeAsync(string method, string argumentsJson)
        {
            if (IsMock)
                return InvokeMock(method, argumentsJson);

            var bridge = await InvokeBridgeAsync(method, argumentsJson);
            return new CouchGamesResponse(
                bridge.success,
                bridge.error,
                bridge.payloadJson,
                bridge.rawJson,
                bridge.persisted,
                bridge.conflict,
                bridge.hasCurrentRevision ? bridge.currentRevision : (long?)null,
                bridge.hasStreak ? bridge.streak : (int?)null,
                bridge.alreadyCompleted,
                bridge.alreadyUnlocked,
                bridge.flushed,
                bridge.fullscreen);
        }

        internal Task<BridgeResponse> InvokeBridgeAsync(string method, string argumentsJson)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            var id = ++_requestId;
            var completion = new TaskCompletionSource<BridgeResponse>();
            _requests[id] = completion;
            CGU_Invoke(method, argumentsJson, gameObject.name, nameof(OnCouchGamesResponse), id);
            return completion.Task;
#else
            return Task.FromResult(new BridgeResponse { success = false, error = "Couch Games is unavailable." });
#endif
        }

        internal string LoadLatestSaveSync()
        {
            if (IsMock)
                return _mockStore.saveJson;

#if UNITY_WEBGL && !UNITY_EDITOR
            return PointerToStringAndFree(CGU_LoadLatestSaveSync());
#else
            return null;
#endif
        }

        internal string GetExperienceDateSync()
        {
            if (IsMock)
                return _mockStore.experienceDate;

#if UNITY_WEBGL && !UNITY_EDITOR
            return PointerToStringAndFree(CGU_GetExperienceDateSync());
#else
            return null;
#endif
        }

        // --- Experience files ---

        internal IReadOnlyList<string> ExperienceListFiles()
        {
            if (IsMock)
                return MockExperienceListFiles();

#if UNITY_WEBGL && !UNITY_EDITOR
            var json = PointerToStringAndFree(CGU_ExperienceListFiles());
            if (string.IsNullOrEmpty(json))
                return Array.Empty<string>();
            var envelope = JsonUtility.FromJson<ExperienceListEnvelope>(json);
            return envelope?.files ?? Array.Empty<string>();
#else
            return Array.Empty<string>();
#endif
        }

        internal Task<ExperienceFileResult> ExperienceGetFileAsync(string fileName)
        {
            if (IsMock)
                return Task.FromResult(MockExperienceGetFile(fileName));

#if UNITY_WEBGL && !UNITY_EDITOR
            var id = ++_requestId;
            var completion = new TaskCompletionSource<ExperienceFileResult>();
            _fileRequests[id] = completion;
            CGU_ExperienceGetFile(fileName ?? "", gameObject.name, nameof(OnCouchGamesExperienceFile), id);
            return completion.Task;
#else
            return Task.FromResult(ExperienceFileResult.Failed("Couch Games is unavailable."));
#endif
        }

        // Served from a local folder, so an experience can be built and played
        // in the Editor before it is ever uploaded. Sorted, because the folder
        // has no upload order to reproduce.
        private static IReadOnlyList<string> MockExperienceListFiles()
        {
            var directory = CouchGamesMock.ExperienceFilesDirectory;
            try
            {
                if (!Directory.Exists(directory))
                    return Array.Empty<string>();
                return Directory.GetFiles(directory)
                    .Select(Path.GetFileName)
                    .Where(IsMockExperiencePayload)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Couch Games mock experience folder could not be read: {exception.Message}");
                return Array.Empty<string>();
            }
        }

        private static bool TryResolveMockExperienceFile(string fileName, out string path, out string error)
        {
            path = null;
            if (!IsBasename(fileName))
            {
                // Basenames only, matching the platform. A path would escape
                // the folder.
                error = $"Not a basename: '{fileName}'";
                return false;
            }
            if (!IsMockExperiencePayload(fileName))
            {
                error = $"Not an experience file: '{fileName}'";
                return false;
            }

            try
            {
                var directory = CouchGamesMock.ExperienceFilesDirectory;
                if (string.IsNullOrEmpty(directory))
                {
                    error = "No mock experience folder configured";
                    return false;
                }

                var candidate = Path.Combine(directory, fileName);
                if (!File.Exists(candidate))
                {
                    error = $"No file at {candidate}";
                    return false;
                }
                path = candidate;
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }

        private static ExperienceFileResult MockExperienceGetFile(string fileName)
        {
            if (!TryResolveMockExperienceFile(fileName, out var path, out var error))
                return ExperienceFileResult.Failed(error);
            try
            {
                return ExperienceFileResult.Ok(File.ReadAllBytes(path));
            }
            catch (Exception exception)
            {
                return ExperienceFileResult.Failed(exception.Message);
            }
        }

        internal string GetMockExperienceFileUrl(string fileName)
        {
            if (!TryResolveMockExperienceFile(fileName, out var path, out _))
                return null;
            try
            {
                return new Uri(Path.GetFullPath(path)).AbsoluteUri;
            }
            catch (Exception exception)
            {
                Debug.LogError($"CouchGames: experience file URL '{fileName}' unavailable: {exception.Message}");
                return null;
            }
        }

        private static CouchGamesResponse MockExperienceGetFileUrl(string fileName)
        {
            if (!TryResolveMockExperienceFile(fileName, out var path, out _))
                return CouchGamesResponse.Ok("null");
            try
            {
                return CouchGamesResponse.Ok(CouchGamesSdk.JsonString(new Uri(Path.GetFullPath(path)).AbsoluteUri));
            }
            catch (Exception exception)
            {
                return CouchGamesResponse.Failed(exception.Message);
            }
        }

        private static bool IsBasename(string fileName)
        {
            return !string.IsNullOrEmpty(fileName) &&
                   fileName != "." &&
                   fileName != ".." &&
                   fileName.IndexOf('/') < 0 &&
                   fileName.IndexOf('\\') < 0 &&
                   fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        }

        // Unity writes .meta siblings if the folder sits under Assets, and
        // dotfiles are OS clutter. Neither is a payload.
        private static bool IsMockExperiencePayload(string fileName)
        {
            return !fileName.StartsWith(".", StringComparison.Ordinal) &&
                   !fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
        }

        internal CouchGamesResponse SaveMock(
            string saveJson,
            float progress,
            long? expectedRevision,
            CouchGamesSaveConflictMode onConflict)
        {
            var stored = StoredMockRevision();
            if (!AdmitsMockSaveWrite(stored, expectedRevision))
            {
                // The platform's shape for a refusal, both modes. Only
                // `Success` differs between them; `Persisted` is accurate in
                // both, which is why it is the field callers should branch on.
                return new CouchGamesResponse(
                    onConflict != CouchGamesSaveConflictMode.Error,
                    "Save skipped: this session has not loaded the stored save it would replace",
                    "null",
                    "null",
                    persisted: false,
                    conflict: true,
                    // A refusal implies something is stored: AdmitsMockSaveWrite
                    // always admits at revision 0.
                    currentRevision: stored);
            }

            var next = stored + 1;
            _mockStore.saveJson = string.IsNullOrEmpty(saveJson) ? "{}" : saveJson;
            _mockStore.progress = progress;
            _mockStore.savedAt = DateTime.UtcNow.ToString("O");
            _mockStore.revision = next;
            // A session that just wrote knows what is stored: itself. Without
            // this a new player's SECOND save would be refused as a blind
            // overwrite of their own.
            _mockSessionKnownRevision = next;
            PersistMock();
            return new CouchGamesResponse(true, "", "{}", "{}", persisted: true, conflict: false, currentRevision: next);
        }

        /// <summary>
        /// The stored save's revision, or 0 when nothing is stored. Saves
        /// written by the 0.1.0 mock have no revision and count as 1.
        /// </summary>
        private long StoredMockRevision()
        {
            if (string.IsNullOrEmpty(_mockStore.saveJson))
                return 0;
            return Math.Max(1, _mockStore.revision);
        }

        /// <summary>
        /// Mirrors the platform's no-clobber guard: a write lands unless it
        /// would replace a stored save this session has never seen.
        /// </summary>
        private bool AdmitsMockSaveWrite(long stored, long? expected)
        {
            if (stored == 0)
                return true; // Nothing stored, so nothing to destroy.
            if (_mockSessionKnownRevision == stored)
                return true;
            if (expected.HasValue && expected.Value == stored)
                return true; // The caller asserted what it replaces, and is right.
            return false;
        }

        /// <summary>
        /// The awaitable, honest counterpart to <see cref="LoadLatestSaveSync"/>
        /// for the mock backend. See <see cref="CouchGamesSaveLoadResult"/>.
        /// </summary>
        internal CouchGamesSaveLoadResult LoadSaveResultMock()
        {
            if (MockSimulateLoadUnavailable)
            {
                // Note the deliberate asymmetry with the platform: an
                // unavailable read does NOT mark the save as read, so a save
                // that follows one is still refused. That is what makes
                // "unavailable means keep writes off" testable in the editor.
                return CouchGamesSaveLoadResult.Unavailable(
                    "Simulated: save could not be loaded", MockSimulateHostAuthoritative);
            }

            // Both authoritative answers sync the session, exactly as the
            // platform does: the game has now seen what is stored, or
            // confirmed nothing is, so its next write is intentional rather
            // than blind. This is what makes the documented recovery -- load,
            // merge, write -- work against the mock.
            _mockSessionKnownRevision = StoredMockRevision();

            if (string.IsNullOrEmpty(_mockStore.saveJson))
            {
                return new CouchGamesSaveLoadResult(
                    CouchGamesSaveStatus.NotFound,
                    "No save found",
                    "null",
                    BuildMetadataJson(_mockStore.metadata),
                    null,
                    MockSimulateHostAuthoritative);
            }

            return new CouchGamesSaveLoadResult(
                CouchGamesSaveStatus.Found,
                "",
                _mockStore.saveJson,
                BuildMetadataJson(_mockStore.metadata),
                StoredMockRevision(),
                MockSimulateHostAuthoritative);
        }

        /// <summary>
        /// Pretend this session never read the stored save, so the next
        /// whole-document save is refused the way the platform refuses a
        /// joined guest's blind write. No-op when nothing is stored -- the
        /// platform always admits a new player's first save, and so does the
        /// mock.
        ///
        /// Recovery works as documented: call
        /// <see cref="CouchGamesSdk.LoadSaveResultAsync"/>, merge into what it
        /// returns, and the next write is admitted again.
        /// </summary>
        internal void SimulateMockUnreadSave()
        {
            RequireMock();
            _mockSessionKnownRevision = -1;
        }

        internal void ClearMockData()
        {
            RequireMock();
            _mockStore = new MockStore();
            SetMockExperience("mock-experience");
            _mockSessionKnownRevision = 0;
            try
            {
                if (File.Exists(MockPath))
                    File.Delete(MockPath);
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Couch Games mock data could not be cleared: {exception.Message}");
            }
        }

        internal long MockStoredRevision => StoredMockRevision();

        internal bool MockHasSave => !string.IsNullOrEmpty(_mockStore?.saveJson);

        private static bool IsReservedMetadataName(string name)
        {
            return name == "__proto__" || name == "constructor" || name == "prototype";
        }

        private CouchGamesResponse SetMockMetadataEntry(
            List<MockMetadataEntry> store,
            string category,
            string key,
            string value,
            string valueJson)
        {
            if (IsReservedMetadataName(category) || IsReservedMetadataName(key))
                return CouchGamesResponse.Failed("Reserved game metadata name");
            var entry = store.FirstOrDefault(item =>
                item.category == category && item.key == key);
            if (entry == null)
            {
                entry = new MockMetadataEntry { category = category, key = key };
                store.Add(entry);
            }

            // One kind of value at a time: a string write clears the JSON and vice versa.
            entry.value = valueJson == null ? value ?? string.Empty : string.Empty;
            entry.valueJson = valueJson ?? string.Empty;
            PersistMock();
            var metadataJson = BuildMetadataJson(store);
            return new CouchGamesResponse(true, string.Empty, metadataJson, metadataJson);
        }

        private CouchGamesResponse DeleteMockMetadataEntry(
            List<MockMetadataEntry> store,
            string category,
            string key)
        {
            store.RemoveAll(item => item.category == category && item.key == key);
            PersistMock();
            var metadataJson = BuildMetadataJson(store);
            return new CouchGamesResponse(true, string.Empty, metadataJson, metadataJson);
        }

        internal CouchGamesResponse SetMockMetadata(string category, string key, string value)
        {
            return SetMockMetadataEntry(_mockStore.metadata, category, key, value, null);
        }

        internal CouchGamesResponse UnlockMockAchievement(string key)
        {
            var already = _mockStore.achievements.Any(item => item.key == key);
            if (!already)
            {
                _mockStore.achievements.Add(new MockAchievement
                {
                    key = key,
                    unlockedAt = DateTime.UtcNow.ToString("O")
                });
                PersistMock();
            }

            return new CouchGamesResponse(true, string.Empty, "{}", "{}", alreadyUnlocked: already);
        }

        /// <summary>Removes one key; a category left with no keys disappears with it.</summary>
        internal CouchGamesResponse DeleteMockMetadata(string category, string key)
        {
            return DeleteMockMetadataEntry(_mockStore.metadata, category, key);
        }

        internal CouchGamesResponse SetMockSharedMetadata(string category, string key, string value)
        {
            return SetMockMetadataEntry(_mockStore.sharedMetadata, category, key, value, null);
        }

        internal CouchGamesResponse SetMockSharedMetadataJson(string category, string key, string valueJson)
        {
            return SetMockMetadataEntry(_mockStore.sharedMetadata, category, key, null,
                string.IsNullOrEmpty(valueJson) ? "null" : valueJson);
        }

        internal CouchGamesResponse DeleteMockSharedMetadata(string category, string key)
        {
            return DeleteMockMetadataEntry(_mockStore.sharedMetadata, category, key);
        }

        internal void TrackMock(string eventName, string propertiesJson)
        {
            CouchGamesMock.TrackedEvents.Add(new CouchGamesMockEvent
            {
                Name = eventName ?? string.Empty,
                PropertiesJson = string.IsNullOrEmpty(propertiesJson) ? "null" : propertiesJson
            });
        }

        // --- Leaderboards ---

        private const int MockLeaderboardKeyMax = 40;

        // The board the platform would find for this key, or null with why
        // not in the platform's words.
        private static CouchGamesMockLeaderboard FindMockLeaderboard(string key, out string problem)
        {
            problem = null;
            if (string.IsNullOrEmpty(key) || key.Length > MockLeaderboardKeyMax)
            {
                problem = "Invalid board key";
                return null;
            }
            var board = CouchGamesMock.Leaderboards.FirstOrDefault(item => item?.Key == key);
            if (board == null)
                problem = $"There's no board with the key {key} in this game.";
            return board;
        }

        internal CouchGamesScoreResult SubmitScoreMock(string key, long score)
        {
            var board = FindMockLeaderboard(key, out var problem);
            if (board == null)
                return CouchGamesScoreResult.Failed(problem);
            if (score < 0 || score > CouchGamesSdk.MaxLeaderboardScore)
            {
                return CouchGamesScoreResult.Failed(
                    $"The score must be a whole number from 0 to {CouchGamesSdk.MaxLeaderboardScore}.");
            }
            if ((board.Lowest.HasValue && score < board.Lowest.Value) ||
                (board.Highest.HasValue && score > board.Highest.Value))
                return CouchGamesScoreResult.Failed("The score is outside this board's believable range.");

            // The group playing: the local player and the mock lobby's other
            // players, by username.
            var others = _mockPlayers
                .Where(item => item != null && item.UserId != CouchGamesSdk.LocalPlayer?.UserId)
                .Select(item => item.Username ?? string.Empty)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
            var line = board.Lines.FirstOrDefault(item => item != null && IsMockGroupLine(item, others));
            if (board.Repeat == "first" && line == null)
            {
                // The same group playing again gets its line back unchanged.
                // A new group counts only if nobody in it has played on the
                // board; one that doesn't still uses up everyone's first game.
                var group = new[] { CouchGamesMockMember.Player.Key }
                    .Concat(others.Select(name => new CouchGamesMockMember { Name = name }.Key))
                    .ToList();
                var played = new HashSet<string>(board.Played);
                foreach (var member in board.Lines.Where(item => item != null).SelectMany(item => item.Members))
                {
                    if (member?.Key != null)
                        played.Add(member.Key);
                }
                if (group.Any(played.Contains))
                {
                    board.Played.UnionWith(group);
                    return new CouchGamesScoreResult(true, MockFirstGameOnly, null, false, false);
                }
            }

            long? held = line?.Score;
            long kept;
            switch (board.Repeat)
            {
                case "latest":
                    kept = score;
                    break;
                case "first":
                    kept = held ?? score;
                    break;
                case "total":
                    // Clamped at the largest score, as the platform's sum is.
                    kept = held.HasValue ? Math.Min(held.Value + score, CouchGamesSdk.MaxLeaderboardScore) : score;
                    break;
                default:
                    kept = held.HasValue && !MockBeats(board, score, held.Value) ? held.Value : score;
                    break;
            }
            var improved = !held.HasValue || held.Value != kept;
            if (line == null)
            {
                line = new CouchGamesMockLine();
                line.Members.Add(CouchGamesMockMember.Player);
                foreach (var name in others)
                    line.Members.Add(new CouchGamesMockMember { Name = name });
            }
            if (improved)
            {
                // Set now, so it ranks after the lines already at this score.
                board.Lines.Remove(line);
                line.Score = kept;
                board.Lines.Add(line);
            }
            return new CouchGamesScoreResult(
                true,
                string.Empty,
                new CouchGamesScoreEntry(kept, MockPlace(board, MockRankedLines(board), line)),
                improved,
                MockRanked(line));
        }

        private const string MockFirstGameOnly =
            "This board keeps a group's first game only, and someone in this game has played it before, so the score wasn't kept";

        // Whether `line` is the group of the local player and `others`
        // (usernames, sorted), who always have accounts in the mock.
        private static bool IsMockGroupLine(CouchGamesMockLine line, List<string> others)
        {
            var members = line.Members.Where(member => member != null).ToList();
            if (members.Count(member => member.IsPlayer) != 1)
                return false;
            var rest = members.Where(member => !member.IsPlayer).ToList();
            return rest.All(member => !member.Guest) &&
                   rest.Select(member => member.Name ?? string.Empty)
                       .OrderBy(name => name, StringComparer.Ordinal)
                       .SequenceEqual(others);
        }

        internal CouchGamesLeaderboardResult GetLeaderboardMock(
            string key,
            int top,
            int around,
            CouchGamesStandings standings)
        {
            var board = FindMockLeaderboard(key, out var problem);
            if (board == null)
                return CouchGamesLeaderboardResult.Failed(problem);
            var settings = new CouchGamesLeaderboardBoard(
                board.Key, board.Name, board.Number, board.Wins, board.Standings);
            if (standings == CouchGamesStandings.Previous)
            {
                if (board.Standings == "all-time" || board.Standings == "per-experience")
                    return CouchGamesLeaderboardResult.Failed("Only a daily, weekly or monthly board has previous standings.");
                // The mock never starts new standings, so the previous ones are empty.
                return new CouchGamesLeaderboardResult(true, string.Empty, settings, null, null, 0);
            }

            top = Mathf.Clamp(top, 0, 50);
            around = Mathf.Clamp(around, 0, 25);
            var rows = MockRankedLines(board);
            var picked = new SortedSet<int>();
            for (var i = 0; i < Math.Min(top, rows.Count); i++)
                picked.Add(i);

            // The local player's best line: the best placed of the lines
            // they're in, a ranked one before an unranked one at the same place.
            CouchGamesMockLine best = null;
            var bestPlace = 0;
            foreach (var line in board.Lines.Where(item => item != null && MockHasPlayer(item)))
            {
                var place = MockPlace(board, rows, line);
                if (best == null || place < bestPlace || (place == bestPlace && !MockRanked(best) && MockRanked(line)))
                {
                    best = line;
                    bestPlace = place;
                }
            }
            CouchGamesLeaderboardPlayer player = null;
            if (best != null)
            {
                // An unranked line isn't in the rows: the lines around it are
                // those around the place its score would take.
                var ranked = MockRanked(best);
                var index = bestPlace - 1;
                player = new CouchGamesLeaderboardPlayer(best.Score, bestPlace, ranked, MockMembers(best));
                var last = Math.Min(rows.Count - 1, ranked ? index + around : index + around - 1);
                for (var i = Math.Max(0, index - around); i <= last; i++)
                    picked.Add(i);
            }
            var entries = picked
                .Select(i => new CouchGamesLeaderboardEntry(
                    i + 1, rows[i].Score, MockHasPlayer(rows[i]), MockMembers(rows[i])))
                .ToArray();
            return new CouchGamesLeaderboardResult(true, string.Empty, settings, entries, player, rows.Count);
        }

        private static bool MockBeats(CouchGamesMockLeaderboard board, long score, long other)
        {
            return board.Wins == "lower" ? score < other : score > other;
        }

        // A line is ranked once one of its players has an account.
        private static bool MockRanked(CouchGamesMockLine line)
        {
            return line.Members.Any(member => member != null && !member.IsGuest);
        }

        private static bool MockHasPlayer(CouchGamesMockLine line)
        {
            return line.Members.Any(member => member != null && member.IsPlayer);
        }

        // Ranked lines in rank order. The sort is stable, so ties keep the
        // order the lines set their scores in.
        private static List<CouchGamesMockLine> MockRankedLines(CouchGamesMockLeaderboard board)
        {
            var lines = board.Lines.Where(item => item != null && MockRanked(item));
            return board.Wins == "lower"
                ? lines.OrderBy(item => item.Score).ToList()
                : lines.OrderByDescending(item => item.Score).ToList();
        }

        // A ranked line's rank; for an unranked one, the place its score
        // would take: after every ranked line at or above it, since ties rank
        // the line that set its score first.
        private static int MockPlace(
            CouchGamesMockLeaderboard board,
            List<CouchGamesMockLine> rows,
            CouchGamesMockLine line)
        {
            var index = rows.IndexOf(line);
            if (index >= 0)
                return index + 1;
            return 1 + rows.Count(item => !MockBeats(board, line.Score, item.Score));
        }

        // As the platform orders them: the local player, then the others
        // with a name by name, then guests, who have no name.
        private static CouchGamesLeaderboardMember[] MockMembers(CouchGamesMockLine line)
        {
            var members = line.Members.Where(member => member != null).ToList();
            var reader = members
                .Where(member => member.IsPlayer)
                .Take(1)
                .Select(member => new CouchGamesLeaderboardMember(
                    member.IsGuest ? null : CouchGamesSdk.LocalPlayer?.Username ?? "Player 1",
                    member.IsGuest,
                    true,
                    member.IsGuest ? null : CouchGamesMock.LocalAvatar));
            var named = members
                .Where(member => !member.IsPlayer && !member.Guest)
                .Select(member => member.Name ?? string.Empty)
                .OrderBy(name => name, StringComparer.Ordinal)
                .Select(name => new CouchGamesLeaderboardMember(name, false, false, MockAvatarOf(name)));
            var guests = members
                .Where(member => !member.IsPlayer && member.Guest)
                .Select(member => new CouchGamesLeaderboardMember(null, true, false));
            return reader.Concat(named).Concat(guests).ToArray();
        }

        // A mock lobby player's avatar, by the username a line names them with.
        private static string MockAvatarOf(string name)
        {
            var players = _instance?._mockPlayers;
            var player = players?.FirstOrDefault(item => item.Username == name && item.UserId != CouchGamesSdk.LocalPlayer?.UserId);
            return player == null || string.IsNullOrEmpty(player.AvatarUrl) ? null : player.AvatarUrl;
        }

        internal void SendLobbyEvent(string eventName, string dataJson, CouchLobbyTarget target)
        {
            if (IsMock)
            {
                // Platform semantics: a sender never receives its own event.
                return;
            }

#if UNITY_WEBGL && !UNITY_EDITOR
            CGU_LobbySendEvent(
                eventName,
                string.IsNullOrEmpty(dataJson) ? "null" : dataJson,
                target == null ? "{}" : JsonUtility.ToJson(target));
#endif
        }

        internal string AddMockGuest(string username)
        {
            RequireMock();
            var userId = $"mock-guest-{_nextGuest}";
            var guest = new CouchLobbyPlayer
            {
                userId = userId,
                username = string.IsNullOrWhiteSpace(username) ? $"Guest {_nextGuest}" : username,
                role = "guest",
                status = "lobby",
                controllerSlot = LowestFreeSlot(),
                ping = 38
            };
            _nextGuest++;
            _mockPlayers.Add(guest);
            PublishMockPlayers();
            return userId;
        }

        internal void SetMockAvatar(string userId, string avatarUrl)
        {
            RequireMock();
            if (userId == CouchGamesSdk.LocalPlayer?.UserId)
                return;
            var index = _mockPlayers.FindIndex(player => player.UserId == userId);
            if (index < 0)
                return;
            // A copy, so the roster diff sees the change.
            _mockPlayers[index] = _mockPlayers[index].WithAvatar(avatarUrl);
            PublishMockPlayers();
        }

        // Keeps the local roster entry's avatar in step with
        // CouchGamesMock.LocalAvatarUrl and SignedIn.
        internal static void RefreshMockLocalAvatar()
        {
            if (_instance == null || !_instance.IsMock)
                return;
            var players = _instance._mockPlayers;
            var index = players.FindIndex(player => player.UserId == CouchGamesSdk.LocalPlayer?.UserId);
            if (index < 0 || players[index].AvatarUrl == (CouchGamesMock.LocalAvatar ?? string.Empty))
                return;
            players[index] = players[index].WithAvatar(CouchGamesMock.LocalAvatar);
            CouchGamesSdk.LocalPlayer = players[index];
            _instance.PublishMockPlayers();
        }

        internal CouchGamesPlayerResult GetPlayerMock()
        {
            if (!CouchGamesMock.SignedIn)
                return new CouchGamesPlayerResult(true, string.Empty, null, null, null);
            var name = CouchGamesSdk.LocalPlayer?.Username;
            if (string.IsNullOrEmpty(name))
                name = "Player 1";
            return new CouchGamesPlayerResult(
                true,
                string.Empty,
                name,
                CouchGamesMock.LocalAvatar,
                name.ToLowerInvariant().Replace(" ", string.Empty));
        }

        internal void RemoveMockPlayer(string userId)
        {
            RequireMock();
            if (userId == CouchGamesSdk.LocalPlayer?.UserId)
                return;
            _mockPlayers.RemoveAll(player => player.UserId == userId);
            PublishMockPlayers();
        }

        internal void SimulateMockEvent(
            string eventName,
            string dataJson,
            string senderUserId,
            CouchLobbyTarget target)
        {
            RequireMock();
            var local = CouchGamesSdk.LocalPlayer;
            if (local == null || local.UserId == senderUserId || !TargetMatches(local, target))
                return;
            CouchGamesSdk.Lobby.Receive(eventName, dataJson, senderUserId);
        }

        // Called by the WebGL bridge through SendMessage.
        public void OnCouchGamesResponse(string json)
        {
            BridgeResponse message;
            try
            {
                message = JsonUtility.FromJson<BridgeResponse>(json);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                return;
            }

            if (message == null || !_requests.TryGetValue(message.requestId, out var completion))
                return;

            _requests.Remove(message.requestId);
            completion.TrySetResult(message);
        }

        // Called by the WebGL bridge through SendMessage. The bytes travel in
        // a buffer the bridge allocated on the wasm heap; this side copies
        // them out and frees it.
        public void OnCouchGamesExperienceFile(string json)
        {
            ExperienceFileEnvelope message;
            try
            {
                message = JsonUtility.FromJson<ExperienceFileEnvelope>(json);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                return;
            }
            if (message == null)
                return;

#if UNITY_WEBGL && !UNITY_EDITOR
            var pointer = new IntPtr(message.pointer);
            byte[] bytes = null;
            if (message.success)
            {
                bytes = new byte[Math.Max(0, message.length)];
                if (pointer != IntPtr.Zero && bytes.Length > 0)
                    Marshal.Copy(pointer, bytes, 0, bytes.Length);
            }
            if (pointer != IntPtr.Zero)
                CGU_Free(pointer);
#else
            var bytes = message.success ? Array.Empty<byte>() : null;
#endif

            if (!_fileRequests.TryGetValue(message.requestId, out var completion))
                return;
            _fileRequests.Remove(message.requestId);
            completion.TrySetResult(message.success
                ? ExperienceFileResult.Ok(bytes)
                : ExperienceFileResult.Failed(message.error));
        }

        public void OnCouchGamesLobbyEvent(string json)
        {
            var message = JsonUtility.FromJson<LobbyEventEnvelope>(json);
            if (message != null)
                CouchGamesSdk.Lobby.Receive(message.eventName, message.dataJson, message.senderUserId);
        }

        public void OnCouchGamesPlayersChanged(string json)
        {
            var envelope = JsonUtility.FromJson<LobbyPlayersEnvelope>(json);
            CouchGamesSdk.Lobby.ReplacePlayers(envelope?.players);
        }

        public void OnCouchGamesIdentity(string json)
        {
            CouchGamesSdk.LocalPlayer = string.IsNullOrEmpty(json) || json == "null"
                ? null
                : JsonUtility.FromJson<CouchLobbyPlayer>(json);
        }

        public void OnCouchGamesCurrentGame(string json)
        {
            CouchGamesSdk.Lobby.CurrentGame = string.IsNullOrEmpty(json) || json == "null"
                ? null
                : JsonUtility.FromJson<CouchLobbyCurrentGame>(json);
        }

        public void OnCouchGamesPlayMode(string json)
        {
            var message = JsonUtility.FromJson<PlayStateEnvelope>(json);
            if (message != null)
                CouchGamesSdk.RaisePlayModeSelected(message.mode, message.code);
        }

        public void OnCouchGamesWebRtc(string json)
        {
            var message = JsonUtility.FromJson<WebRtcEnvelope>(json);
            if (message != null)
                CouchGamesSdk.WebRtc.Receive(message);
        }

        public void OnCouchGamesFullscreen(string json)
        {
            var message = JsonUtility.FromJson<FullscreenStateEnvelope>(json);
            if (message != null)
                CouchGamesSdk.RaiseFullscreenChanged(message.fullscreen);
        }

        public void OnCouchGamesSettings(string json)
        {
            var message = JsonUtility.FromJson<SettingsEnvelope>(json);
            if (message != null)
                CouchGamesSdk.RaiseSettingsChanged(new CouchGamesSettings(message.muteAudio));
        }

        private void InitializeMock()
        {
            _mockStore = LoadMock();
            _mockExperience = CouchGamesMock.Experiences.FirstOrDefault(item => item?.Id == _mockExperienceId);
            // The platform hands a session its save at startup, so the editor's
            // normal save-without-loading flow keeps working.
            _mockSessionKnownRevision = StoredMockRevision();
            var host = new CouchLobbyPlayer
            {
                userId = "mock-local-host",
                username = "Player 1",
                role = "host",
                status = "lobby",
                controllerSlot = 0,
                ping = 12,
                avatarUrl = CouchGamesMock.LocalAvatar
            };
            _mockPlayers.Add(host);
            CouchGamesSdk.LocalPlayer = host;
            CouchGamesSdk.Lobby.IsAvailable = true;
            CouchGamesSdk.Lobby.CurrentGame = new CouchLobbyCurrentGame
            {
                gameId = "mock-game",
                experienceId = "mock-experience"
            };
            PublishMockPlayers();
        }

        private static string FirstMockStringArgument(string argumentsJson)
        {
            var arguments = JsonUtility.FromJson<MockStringArguments>("{\"values\":" + argumentsJson + "}");
            return arguments?.values?.FirstOrDefault();
        }

        private CouchGamesResponse InvokeMock(string method, string argumentsJson)
        {
            switch (method)
            {
                case "loadLatestSave":
                    return CouchGamesResponse.Ok(string.IsNullOrEmpty(_mockStore.saveJson)
                        ? "{}"
                        : _mockStore.saveJson);
                case "gameplayStart":
                    _gameplayStartedAt = Stopwatch.GetTimestamp();
                    return CouchGamesResponse.Ok();
                case "gameplayEnd":
                    FoldGameplayTime();
                    PersistMock();
                    return CouchGamesResponse.Ok();
                case "gameplayComplete":
                    FoldGameplayTime();
                    _mockStore.gameplayCompleted = true;
                    PersistMock();
                    return new CouchGamesResponse(true, "", "{}", "{}", streak: CouchGamesMock.Streak);
                case "getExperienceData":
                    if (_mockExperience != null)
                    {
                        return CouchGamesResponse.Ok(
                            "{\"experienceId\":" + CouchGamesSdk.JsonString(_mockExperienceId) +
                            ",\"experienceIndex\":" +
                            (_mockExperience.ExperienceIndex ?? 0).ToString(CultureInfo.InvariantCulture) +
                            ",\"number\":" + _mockExperience.NumberJson +
                            ",\"experienceName\":" + CouchGamesSdk.JsonString(_mockExperience.Title) +
                            ",\"experienceUrl\":\"https://couch.games/mock\",\"files\":[]}");
                    }
                    return CouchGamesResponse.Ok(
                        "{\"number\":null,\"experienceName\":\"Mock Experience\",\"experienceUrl\":\"https://couch.games/mock\",\"files\":[]}");
                case "listExperiences":
                    var listJson = CouchGamesSdk.JsonArray(CouchGamesMock.Experiences
                        .Where(item => item != null)
                        .Select(item => item.ToJson(_mockPlayers, CouchGamesSdk.LocalPlayer?.UserId))
                        .ToArray());
                    return new CouchGamesResponse(true, "", listJson, listJson, streak: CouchGamesMock.Streak);
                case "openExperience":
                    return OpenMockExperience(FirstMockStringArgument(argumentsJson));
                case "experience.getFileURL":
                    return MockExperienceGetFileUrl(FirstMockStringArgument(argumentsJson));
                case "getExperienceDate":
                    return CouchGamesResponse.Ok(CouchGamesSdk.JsonString(
                        _mockExperience != null ? _mockExperience.ActivatedAt : _mockStore.experienceDate));
                case "getGameMetadata":
                    return CouchGamesResponse.Ok(BuildMetadataJson(_mockStore.metadata));
                case "getSharedMetadata":
                    return CouchGamesResponse.Ok(BuildMetadataJson(_mockStore.sharedMetadata));
                case "getAchievements":
                    return CouchGamesResponse.Ok(JsonUtility.ToJson(
                        new MockAchievementsEnvelope { achievements = _mockStore.achievements.ToArray() }));
                case "getSessionStats":
                    return CouchGamesResponse.Ok(JsonUtility.ToJson(new MockSessionStats
                    {
                        cumulativeGameplayTimeMs = _mockStore.cumulativeGameplayTimeMs,
                        gameplayCompleted = _mockStore.gameplayCompleted
                    }));
                case "flushSaves":
                    // Mock saves are written as they're made, so nothing is ever waiting.
                    return new CouchGamesResponse(true, string.Empty, "null", "{}", persisted: true);
                case "completeCampaign":
                    // Write-once, like the platform's. The mock doesn't know whether the
                    // current experience is the campaign, so it always records.
                    var alreadyCompleted = _mockStore.campaignCompleted;
                    if (!alreadyCompleted)
                    {
                        _mockStore.campaignCompleted = true;
                        PersistMock();
                    }
                    return new CouchGamesResponse(true, string.Empty, "null", "{}", alreadyCompleted: alreadyCompleted);
                case "clearGameMetadata":
                    _mockStore.metadata.Clear();
                    PersistMock();
                    return CouchGamesResponse.Ok("null");
                case "flush":
                    return CouchGamesResponse.Ok("null");
                case "requestFullscreen":
                    return MockFullscreenCall(true);
                case "exitFullscreen":
                    return MockFullscreenCall(false);
                case "requestSignIn":
                    // The mock has no dialog and signs no one in.
                    return CouchGamesMock.SignedIn
                        ? CouchGamesResponse.Failed("Already signed in")
                        : CouchGamesResponse.Ok("null");
                case "game.getSharedRoot":
                    // The mock has no launch manifest, so no shared assets.
                    return CouchGamesResponse.Ok("null");
                case "game.getSharedFileURL":
                case "game.getSharedFileInfo":
                    return CouchGamesResponse.Failed("The mock has no shared assets.");
                case "webrtc.connectSignaling":
                case "webrtc.sendSignal":
                case "webrtc.disconnect":
                case "webrtc.requestPeers":
                case "webrtc.requestIceServers":
                    return CouchGamesResponse.Failed("The mock doesn't simulate signaling; test it on the platform.");
                default:
                    return CouchGamesResponse.Failed($"Mock call '{method}' requires typed arguments or is unsupported.");
            }
        }

        // A phone (FullscreenToggleable false) answers a request with its state
        // and refuses an exit, as the platform does; otherwise the flag flips.
        private static CouchGamesResponse MockFullscreenCall(bool want)
        {
            var now = CouchGamesMock.Fullscreen;
            bool success;
            string message;
            if (!CouchGamesMock.FullscreenToggleable)
            {
                success = want && now;
                message = success ? string.Empty : "A phone always plays fullscreen";
            }
            else
            {
                CouchGamesMock.Fullscreen = want;
                now = want;
                success = true;
                message = string.Empty;
            }
            var raw = "{\"success\":" + (success ? "true" : "false") +
                      ",\"message\":" + CouchGamesSdk.JsonString(message) +
                      ",\"fullscreen\":" + (now ? "true" : "false") + "}";
            return new CouchGamesResponse(success, message, "null", raw, fullscreen: now);
        }

        private void SetMockExperience(string experienceId)
        {
            _mockExperienceId = experienceId;
            _mockExperience = CouchGamesMock.Experiences.FirstOrDefault(item => item?.Id == experienceId);
            if (CouchGamesSdk.Lobby.CurrentGame != null)
                CouchGamesSdk.Lobby.CurrentGame.experienceId = experienceId;
        }

        // The mock switches synchronously: experience data and date already
        // answer for the new experience when handlers run, and handlers run
        // before the call answers success. Files, saves and metadata stay
        // shared across mock experiences.
        private CouchGamesResponse OpenMockExperience(string experienceId)
        {
            if (string.IsNullOrEmpty(experienceId))
                return CouchGamesResponse.Failed("Experience id required");
            if (experienceId == _mockExperienceId)
                return CouchGamesResponse.Failed("Already on this experience");
            var experience = CouchGamesMock.Experiences.FirstOrDefault(item => item?.Id == experienceId);
            if (experience == null)
                return CouchGamesResponse.Failed("Unknown experience");

            FoldGameplayTime();
            SetMockExperience(experienceId);

            var dataJson = "{\"experienceId\":" + CouchGamesSdk.JsonString(experienceId) +
                           ",\"experienceIndex\":" + experience.IndexJson +
                           ",\"number\":" + experience.NumberJson +
                           ",\"activatedAt\":" + CouchGamesSdk.JsonString(experience.ActivatedAt) +
                           ",\"initiatedByMe\":true}";
            SimulateMockEvent(CouchGamesLobby.ExperienceChangedEventName, dataJson, null, null);
            return CouchGamesResponse.Ok();
        }

        private static string BuildMetadataJson(IReadOnlyList<MockMetadataEntry> entries)
        {
            var valid = entries
                .Where(entry =>
                    !IsReservedMetadataName(entry.category) &&
                    !IsReservedMetadataName(entry.key))
                .ToList();
            var categoryNames = new HashSet<string>(
                valid.Select(entry => entry.category ?? string.Empty),
                StringComparer.Ordinal);
            var rootProperties = valid
                .Where(entry => !categoryNames.Contains(entry.key ?? string.Empty))
                .GroupBy(entry => entry.key ?? string.Empty)
                .Select(group =>
                {
                    var entry = group.Last();
                    return CouchGamesSdk.JsonString(entry.key) + ":" +
                           EntryValueJson(entry);
                });
            var categoryProperties = valid
                .GroupBy(entry => entry.category ?? string.Empty)
                .Select(group =>
                {
                    var values = group.Select(entry =>
                        CouchGamesSdk.JsonString(entry.key) + ":" +
                        EntryValueJson(entry));
                    return CouchGamesSdk.JsonString(group.Key) + ":{" + string.Join(",", values) + "}";
                });
            return "{" + string.Join(",", rootProperties.Concat(categoryProperties)) + "}";
        }

        private static string EntryValueJson(MockMetadataEntry entry)
        {
            return string.IsNullOrEmpty(entry.valueJson) ? CouchGamesSdk.JsonString(entry.value) : entry.valueJson;
        }

        private void FoldGameplayTime()
        {
            if (_gameplayStartedAt < 0)
                return;
            var elapsed = (Stopwatch.GetTimestamp() - _gameplayStartedAt) * 1000.0 / Stopwatch.Frequency;
            _mockStore.cumulativeGameplayTimeMs += elapsed;
            _gameplayStartedAt = -1;
        }

        private void PublishMockPlayers()
        {
            CouchGamesSdk.Lobby.ReplacePlayers(_mockPlayers.ToArray());
        }

        private int LowestFreeSlot()
        {
            var occupied = new HashSet<int>(_mockPlayers
                .Where(player => player.ControllerSlot >= 0)
                .Select(player => player.ControllerSlot));
            var slot = 0;
            while (occupied.Contains(slot))
                slot++;
            return slot;
        }

        private static bool TargetMatches(CouchLobbyPlayer player, CouchLobbyTarget target)
        {
            if (target == null)
                return true;
            if (!string.IsNullOrEmpty(target.UserId) && target.UserId != player.UserId)
                return false;
            return string.IsNullOrEmpty(target.Role) ||
                   string.Equals(target.Role, player.Role, StringComparison.OrdinalIgnoreCase);
        }

        private void RequireMock()
        {
            if (!IsMock)
                throw new InvalidOperationException("Mock controls are only available with the mock backend.");
        }

        private static string MockPath =>
            Path.Combine(Application.persistentDataPath, MockDirectoryName, "state.json");

        private static MockStore LoadMock()
        {
            try
            {
                if (File.Exists(MockPath))
                {
                    var loaded = JsonUtility.FromJson<MockStore>(File.ReadAllText(MockPath)) ?? new MockStore();
                    loaded.metadata ??= new List<MockMetadataEntry>();
                    loaded.sharedMetadata ??= new List<MockMetadataEntry>();
                    loaded.achievements ??= new List<MockAchievement>();
                    return loaded;
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Couch Games mock data could not be loaded: {exception.Message}");
            }

            return new MockStore();
        }

        private void PersistMock()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(MockPath) ?? Application.persistentDataPath);
                File.WriteAllText(MockPath, JsonUtility.ToJson(_mockStore, true));
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Couch Games mock data could not be saved: {exception.Message}");
            }
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private static string PointerToStringAndFree(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero)
                return null;
            var value = Marshal.PtrToStringUTF8(pointer);
            CGU_Free(pointer);
            return value;
        }

        [DllImport("__Internal")] private static extern int CGU_IsAvailable();
        [DllImport("__Internal")] private static extern int CGU_HasCall(string method);
        [DllImport("__Internal")] private static extern void CGU_Invoke(
            string method, string argsJson, string gameObjectName, string callbackMethod, int requestId);
        [DllImport("__Internal")] private static extern int CGU_InitializeLobby(
            string gameObjectName,
            string eventCallback,
            string playersCallback,
            string identityCallback,
            string currentGameCallback);
        [DllImport("__Internal")] private static extern void CGU_LobbySendEvent(
            string eventName, string dataJson, string targetJson);
        [DllImport("__Internal")] private static extern int CGU_InitializePlayMode(
            string gameObjectName, string callback);
        [DllImport("__Internal")] private static extern IntPtr CGU_GetPlayState();
        [DllImport("__Internal")] private static extern int CGU_InitializeFullscreen(
            string gameObjectName, string callback);
        [DllImport("__Internal")] private static extern int CGU_InitializeSettings(
            string gameObjectName, string callback);
        [DllImport("__Internal")] private static extern IntPtr CGU_GetFullscreenState();
        [DllImport("__Internal")] private static extern int CGU_GetMuteAudio();
        [DllImport("__Internal")] private static extern int CGU_InitializeWebRtc(
            string gameObjectName, string callback);
        [DllImport("__Internal")] private static extern IntPtr CGU_LoadLatestSaveSync();
        [DllImport("__Internal")] private static extern IntPtr CGU_GetExperienceDateSync();
        [DllImport("__Internal")] private static extern IntPtr CGU_ExperienceListFiles();
        [DllImport("__Internal")] private static extern void CGU_ExperienceGetFile(
            string fileName, string gameObjectName, string callbackMethod, int requestId);
        [DllImport("__Internal")] private static extern void CGU_Free(IntPtr pointer);
#endif

        [Serializable]
        private sealed class MockStore
        {
            public string saveJson = "";
            public float progress;
            public string savedAt = "";
            public long revision;
            public string experienceDate = "2026-01-01T00:00:00.000Z";
            public double cumulativeGameplayTimeMs;
            public bool gameplayCompleted;
            public bool campaignCompleted;
            public List<MockMetadataEntry> metadata = new List<MockMetadataEntry>();
            public List<MockMetadataEntry> sharedMetadata = new List<MockMetadataEntry>();
            public List<MockAchievement> achievements = new List<MockAchievement>();
        }

        [Serializable]
        private sealed class MockStringArguments
        {
            public string[] values = null;
        }

        [Serializable]
        private sealed class MockMetadataEntry
        {
            public string category;
            public string key;
            public string value;
            // Raw JSON from SetSharedMetadataJsonAsync, emitted as is; empty means value is a string.
            public string valueJson;
        }

        [Serializable]
        private sealed class MockAchievement
        {
            public string key;
            public string unlockedAt;
        }

        [Serializable]
        private sealed class MockAchievementsEnvelope
        {
            public MockAchievement[] achievements;
        }

        [Serializable]
        private sealed class ExperienceListEnvelope
        {
            public string[] files = null;
        }

        [Serializable]
        private sealed class ExperienceFileEnvelope
        {
            public int requestId = 0;
            public bool success = false;
            public string error = "";
            public int pointer = 0;
            public int length = 0;
        }

        [Serializable]
        private sealed class MockSessionStats
        {
            public double cumulativeGameplayTimeMs;
            public bool gameplayCompleted;
        }
    }

    /// <summary>How a session was launched, as the bridge reports it.</summary>
    [Serializable]
    internal sealed class PlayStateEnvelope
    {
        public string mode = "";
        public string code = "";
        public bool joining = false;
    }

    /// <summary>One signaling event from the bridge.</summary>
    [Serializable]
    internal sealed class WebRtcEnvelope
    {
        public string type = "";
        public string peerId = "";
        public string roomId = "";
        public string dataJson = "null";
        public string[] peerIds = null;
        public string iceServersJson = "[]";
    }
}
