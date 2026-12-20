# Changelog

## Unreleased

- Added avatars (decision 0099): `CouchLobbyPlayer.AvatarUrl` and
  `CouchGamesLeaderboardMember.AvatarUrl`, a square 128 px PNG address the
  platform hands games; `GetPlayerAsync()`, answering
  `CouchGamesPlayerResult` (`Name`, `AvatarUrl`, `ProfileUsername`, each null
  without an account); and `LoadAvatarAsync(url)`, which downloads, decodes and
  caches an avatar as a `Texture2D`, answering null on any failure. The
  mock's local player wears `CouchGamesMock.LocalAvatarUrl`, and
  `Lobby.SetMockAvatar(userId, url)` gives a mock lobby player one. The
  package now lists the `imageconversion` and `unitywebrequest` modules it
  uses. A platform build without `getPlayer` answers "Not available".

- WebGL builds now give `CouchGamesSdk.Session` WebRTC: the web SDK's star
  transport and path probe, bundled unchanged into
  `Plugins/WebGL/CouchGamesStar.jspre` (sources and build in `WebGL~/star`)
  and reached through `CouchStarBridge`. With the default `routed` transport,
  each guest plays over a WebRTC data channel when it can and over the lobby
  when it can't. The Editor and other players still use the lobby only.
- Added the connection layer, ported from the web SDK (contract version 6):
  `CouchGamesSdk.Connection` (connecting, syncing, live, reconnecting, ended,
  and every other player's connected, away or gone) and
  `CouchGamesSdk.Session`, the standard host-authoritative driver over the
  lobby's `couch-net` events. They live in a new engine-free assembly,
  `Animo.CouchGames.Net`, which runs the contract's 45 shared connection
  scenarios with plain .NET (`Tests~/ConnectionScenarios`, also in CI).
  `connection-conformance.json` marks 29 rules built, 14 partial and the
  WebRTC and rollback rules not applicable. Nothing changes for a game that
  doesn't call them.
- Added developer-wide shared metadata (decision 0092):
  `GetSharedMetadataAsync()`, `SetSharedMetadataAsync(category, key, value)`
  and `DeleteSharedMetadataAsync(category, key)`. It is one store across all
  of a developer's games for the player, with no clear-all. For a game with no
  developer, the get answers a null payload, and set and delete fail with
  "This game has no shared metadata". A platform build without these calls
  fails.
- Added `SetSharedMetadataJsonAsync(category, key, valueJson)`, which stores
  any JSON value (`{"version":1}`), while `SetSharedMetadataAsync` stores a
  string.
- The mock keeps one shared metadata store per project and stores
  `SetSharedMetadataJsonAsync` values as given.

- Breaking: a leaderboard line is now the group that played a game together
  (decision 0090, amended). `CouchGamesLeaderboardEntry` loses `Name` and gains
  `Members`, a list of `CouchGamesLeaderboardMember` (`Name`, null for a guest;
  `Guest`; `IsPlayer`); its `IsPlayer` says this player is in the line.
  `CouchGamesLeaderboardPlayer` (this player's best line) gains `Members`, and
  `Total` counts ranked lines. The leaderboard calls came in days ago, no
  version has shipped them and no game uses them, so this changes them in
  place.
- `SubmitScoreAsync` answers `Success` with a null `Entry` and a `Message` for a
  game a first-game-only board doesn't count, and fails with "The room
  couldn't be read, so the score wasn't saved; send it again" once the
  platform has sent a room score it couldn't place three times.
- The WebGL bridge marks each line member's `hasName` in `getLeaderboard`'s
  answer, since JsonUtility can't tell a null name from an empty one.
- The mock keeps lines: `CouchGamesMockLeaderboard.Lines`
  (`CouchGamesMockLine`, `CouchGamesMockMember`) replace `Scores`,
  `CouchGamesMockScore` and `PlayerScore`. A submit goes to the line of the
  local player and the mock lobby's other players, and `Repeat` takes
  `"first"`.

- Added leaderboards (decision 0090): `SubmitScoreAsync(board, score)`
  answering `CouchGamesScoreResult`, `GetLeaderboardAsync(board, top, around,
  standings)` answering `CouchGamesLeaderboardResult`, and
  `RequestSignInAsync()`. Scores are `long` up to
  `CouchGamesSdk.MaxLeaderboardScore`. A platform build without them answers
  "Not available".
- The WebGL bridge tells whether a platform call exists (`CGU_HasCall`) and
  whether a leaderboard answer carried `entry`, `board` and `player`.
- The mock answers from boards kept in memory: `CouchGamesMock.Leaderboards`
  (`CouchGamesMockLeaderboard`, `CouchGamesMockScore`) and
  `CouchGamesMock.SignedIn`, with a Leaderboards section in the Mock Lobby
  window.

- Added fullscreen calls (decision 0083): `RequestFullscreenAsync()`,
  `ExitFullscreenAsync()`, `IsFullscreen`, `CanToggleFullscreen` and the
  `FullscreenChanged` event, which drive the platform's own fullscreen, and
  `CouchGamesResponse.Fullscreen`. A platform build without them answers
  "Not available".
- Added the platform's mute setting: `CouchGamesSdk.Settings.MuteAudio`
  (`CouchGamesSettings`) and the `SettingsChanged` event.
- The mock answers both: `CouchGamesMock.Fullscreen`, `FullscreenToggleable`
  and `MuteAudio`, with a Fullscreen and Mute section in the Mock Lobby window.

- Added the platform calls the package didn't reach: `FlushSavesAsync()`,
  `CompleteCampaignAsync()`, `DeleteGameMetadataAsync()`,
  `ClearGameMetadataAsync()`, `Track()` and `FlushTelemetryAsync()`; play
  modes (`PlayMode`, `ShareCode`, `IsJoining`, `PlayModeSelected`); WebRTC
  signaling (`CouchGamesSdk.WebRtc`); and shared game assets
  (`GetSharedRootAsync()`, `GetSharedFileUrlAsync()`, `GetSharedFileInfoAsync()`).
- Added `CouchGamesResponse.AlreadyCompleted`, `AlreadyUnlocked` and `Flushed`.
- The WebGL bridge resolves dotted calls (`webrtc.connectSignaling`) and
  forwards play-mode and signaling events.
- The mock answers the new calls: `CouchGamesMock.SelectPlayMode`,
  `CouchGamesMock.TrackedEvents`; it has no shared assets and doesn't simulate
  signaling.
- README: platform behavior now links the developer guide; progress is a
  whole percent (the examples passed `0.25f`, which rounds to 0%).

- Added `CouchGamesSdk.ListExperiencesAsync()` and `OpenExperienceAsync(id)`
  through the existing generic WebGL bridge.
- Added `CouchGamesLobby.ExperienceChangedEventName` for the reserved
  `couchgames:experience-changed` event delivered through `EventReceived`,
  including solo games.
- Added `CouchGamesMock.Experiences`, a configurable mock archive whose
  synchronous switch raises the reserved event before answering success.
- Added `CouchGamesResponse.Streak`, the player's streak answered by
  `listExperiences` and `gameplayComplete`. Documented the archive rows'
  `players` map and experience data's `number`; the mock fakes all three
  (`CouchGamesMock.Streak`, `CouchGamesMockExperience.PlayerStates`).
- `CouchGamesSdk.ExperienceDataJson` refreshes on
  `couchgames:experience-changed`, so it describes the new experience after a
  switch.
- Documented the archive payload, co-op switching, the refusals, event
  handling and the rule to wait for the event or a failure before making
  further SDK calls.

## 0.3.0

- Added `CouchGamesSdk.Experience` for reading the current experience's files
  by basename: `ListFilesAsync`, `HasFile`, `GetFileAsync`, `GetFileTextAsync`,
  and `GetFileJsonAsync<T>`.
- The WebGL bridge reads files through `window.CouchGames.experience`, copying
  bytes over the wasm heap and accepting buffers from the parent page's realm.
- Added `CouchGamesMock.ExperienceFilesDirectory` so a local folder (default
  `CouchGamesExperience` at the project root) stands in for experience files
  in the Editor and standalone builds.
- Added an Experience Files section to the mock lobby window.

## 0.2.0

- Added `CouchGamesSdk.LoadSaveResultAsync` and `CouchGamesSaveLoadResult`, the
  awaitable, honest counterpart to `LoadLatestSaveAsync`/`LoadLatestSaveSync`
  for deciding whether a player is new.
- Added `Persisted`, `Conflict`, and `CurrentRevision` to `CouchGamesResponse`
  so save writes can be judged by whether they landed, not just `Success`.
- Added `expectedRevision` and `onConflict` parameters to `SaveGameAsync`/
  `SaveGameJsonAsync` for deliberate overwrites and bounded-retry recovery.
- Added a no-clobber guard to the mock save backend, plus `CouchGamesMock`
  knobs (`SimulateUnreadSave`, `SimulateLoadUnavailable`,
  `SimulateHostAuthoritative`, `ClearData`) to rehearse the recovery paths in
  the Editor.
- Added Saves controls (stored revision, simulate toggles, clear/unread-save
  buttons) to the mock lobby window.

## 0.1.0

- Initial Unity Package Manager release.
- Added WebGL bridge for the Couch Games classic and lobby APIs.
- Added typed lobby roster and event abstractions.
- Added persistent Editor/standalone mock backend and mock lobby window.
