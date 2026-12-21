# Couch Games SDK for Unity

Unity Package Manager integration for games hosted by Couch Games. In a WebGL
build it calls the platform's `window.CouchGames`, and it never opens a lobby
connection of its own.

**What each call does, and the rules around it, are in the
[developer guide](https://developer.couchgames.com/docs).** This README covers
the Unity names, the Unity-specific behavior, and the local mock.

## Install

Add the repository as a Git submodule under your Unity project's `Packages`
folder:

```bash
git submodule add https://github.com/animo-games/couch-games-sdk-unity.git Packages/com.animo.couch-games
```

Unity finds the package from its `package.json`; no manifest entry is needed
when it lives directly under `Packages`.

## Initialize

```csharp
using Animo.CouchGames;
using UnityEngine;

public sealed class GameStartup : MonoBehaviour
{
    private async void Start()
    {
        await CouchGamesSdk.InitializeAsync();
        Debug.Log($"Couch Games available: {CouchGamesSdk.IsAvailable}");
    }
}
```

Initializing twice is harmless. In the Editor and standalone development builds
the SDK uses a persistent local mock; in a WebGL player it uses the platform
when `window.CouchGames` exists. `CouchGamesSdk.IsInitialized` says whether
`InitializeAsync()` has finished, and `CouchGamesSdk.IsMock` whether the mock is
answering.

## Saves

```csharp
var res = await CouchGamesSdk.LoadSaveResultAsync();
GameState state;
bool savingEnabled = true;
if (res.IsSafeToStartFresh)
    state = NewGame();                 // confirmed: this player has no save
else if (res.IsFound)
    state = FromSave(res.GetPayload<GameState>());
else
{
    state = NewGame();                 // show them something, but don't save it
    savingEnabled = false;
}

var write = await CouchGamesSdk.SaveGameAsync(state, 25f);
if (!write.Persisted)
    Debug.LogWarning($"Save did not land: {write.Error}");
```

`progress` is a whole percent, 0 to 100 (the platform rounds it), so `25f` is a quarter of the way.
`SaveGameJsonAsync(json, progress)` takes a save you've already serialized,
with the same options.

Two rules: **`LoadSaveResultAsync()` decides whether a player is new**, and
**a save is judged by `Persisted`, not `Success`**. The guide explains why:
[`loadSaveResult()`](https://developer.couchgames.com/docs/saves#load-save-result),
[`loadLatestSave()`](https://developer.couchgames.com/docs/saves#load-latest-save)
and [refused saves](https://developer.couchgames.com/docs/saving-progress#refused-saves).

| `LoadSaveResultAsync()` | Meaning | Safe to start fresh? |
| --- | --- | --- |
| `IsNewPlayer` (also `IsSafeToStartFresh`) | No save exists | **Yes**, the only one |
| `IsFound` | `PayloadJson` holds the save | No: merge into it |
| `IsUnavailable` | It couldn't be read; one may exist | No, and keep saving off |

It also returns `Revision`, `MetadataJson` and `HostAuthoritative` (true for a
player who joined someone else's session: merge into `PayloadJson` rather than
showing it).

`LoadLatestSaveAsync()` and `LoadLatestSaveSync()` read the save handed to the
session at startup. Use them only to re-read state you already have: an empty
payload doesn't mean the player is new.

### `Persisted`, not `Success`

A refused save arrives as `Success = true, Persisted = false, Conflict = true`.
Branch on `Persisted`; the SDK treats a missing `Persisted` as "did not land".
If your retries are capped, ask for an honest failure:

```csharp
var res = await CouchGamesSdk.SaveGameAsync(state, 25f, onConflict: CouchGamesSaveConflictMode.Error);
// a refusal now arrives as Success = false, Persisted = false, Conflict = true
```

The SDK never sets this for you. To recover from a refusal:

```csharp
if (write.Conflict)
{
    var res = await CouchGamesSdk.LoadSaveResultAsync();
    if (res.IsFound)
        await CouchGamesSdk.SaveGameAsync(MergeInto(res.GetPayload<GameState>()), progress, res.Revision);
}
```

Don't require `CurrentRevision`: it's absent when the refusal happened in the
browser.

### Trying it without the platform

The mock refuses saves the same way:

```csharp
CouchGamesMock.SimulateUnreadSave();               // next blind save is refused
CouchGamesMock.SimulateLoadUnavailable = true;     // LoadSaveResultAsync reports "unavailable"
CouchGamesMock.SimulateHostAuthoritative = true;   // pretend this player joined
```

After `SimulateUnreadSave()`, calling `LoadSaveResultAsync()` lets the next
save through again, as on the platform.

## Lobby

```csharp
CouchGamesSdk.Lobby.PlayersChanged += players =>
    Debug.Log($"Players: {players.Count}");

CouchGamesSdk.Lobby.EventReceived += message =>
    Debug.Log($"{message.EventName} from {message.SenderUserId}");

CouchGamesSdk.Lobby.SendEvent(
    "handshake/input",
    JsonUtility.ToJson(new MoveCommand { direction = "north" }));
```

An optional `CouchLobbyTarget` narrows an event by `UserId`, `Role` or both.
`PlayerJoined` and `PlayerLeft` fire before `PlayersChanged`;
`GetPlayer(userId)`, `GetHost()`, `GetGuests()`, `GetMe()` and `IsHost()` read
the roster and local seat, and `CouchGamesSdk.LocalPlayer` is this player.
Each `CouchLobbyPlayer` has `AvatarUrl`, empty when they wear no avatar (see
[Avatars](#avatars)).
Delivery rules are in the [lobby guide](https://developer.couchgames.com/docs/multiplayer#talk-through-the-lobby), and what to do after a dropped connection in
[Recover from dropped connections](https://developer.couchgames.com/docs/multiplayer#recover-from-dropped-connections).

## Connection and session

`CouchGamesSdk.Connection` is the one connection state every Couch SDK
reports, and `CouchGamesSdk.Session` is the standard driver for
host-authoritative games over the lobby's events. Both live in the engine-free
`Animo.CouchGames.Net` assembly and follow the shared
[connection contract](https://developer.couchgames.com/docs/multiplayer#recover-from-dropped-connections),
the same as the Godot and web SDKs.

```csharp
using System.Collections.Generic;
using Animo.CouchGames;
using Animo.CouchGames.Net;

await CouchGamesSdk.InitializeAsync();

CouchGamesSdk.Connection.StateChanged.On((state, reason) =>
    Debug.Log($"connection {state} {reason}"));   // connecting, syncing, live, reconnecting, ended

var session = CouchGamesSdk.Session;
session.SnapshotReceived.On(world => ApplyWorld(world));            // guest: the host's world
session.IntentReceived.On((move, from) => TryMove(move, from));      // host: a guest's intent
session.Start(new LobbySessionOptions
{
    Transport = CouchLobbySession.TransportLobby,
    Snapshot = () => new Dictionary<string, object> { ["board"] = BoardJson() },
});

session.SendIntent(new Dictionary<string, object> { ["cell"] = 4.0 });
```

A body is JSON as `CouchJson` reads it: a `Dictionary<string, object>` of
strings, doubles, bools, lists and dictionaries. The host's `Snapshot` is its
whole world, sent when its session starts and to every guest that says hello,
so a guest that comes back is resynced. A guest stays `syncing`, and is told
no snapshot, until a world of its session arrives, asking for it six times
over 63.5 s before the connection ends `connection-lost`. When the connection
ends, the session stops with the same reason and the game hears `stopped`
right after `ended`. Every signal's `On(handler)` returns the function that
unsubscribes.

The SDK's runtime object polls both every frame. With `routed` (the default),
each guest plays over WebRTC when it can and over the lobby tunnel when it
can't. Unity's WebGL player has no WebRTC of its own, so a WebGL build runs the
web SDK's star in the page (`Plugins/WebGL/CouchGamesStar.jspre`, bundled
unchanged from the web couch-sdk by `WebGL~/star`). In the Editor and on other
players, every guest rides the lobby tunnel. Set `RequireDatagram` to refuse a
guest that can't use WebRTC instead. `connection-conformance.json` says, rule by rule,
what this package does; `Tests~/ConnectionScenarios` runs the contract's 45
shared scenarios against `Runtime/Net` with plain .NET, `Tests~/StarBridge`
runs a host and a guest session over the star bridge, and `WebGL~/star` checks
the bundled star in two Chromium pages:

```bash
dotnet run --project "Tests~/ConnectionScenarios"
dotnet run --project "Tests~/StarBridge"
cd "WebGL~/star" && npm ci && node build.mjs --check && node test.mjs
```

## Experience files

`CouchGamesSdk.Experience` reads the current experience's files by basename
([guide](https://developer.couchgames.com/docs/level-files#experience-files)).

```csharp
[Serializable]
public sealed class LevelData
{
    public string name;
    public int[] tiles;
}

var levels = new List<LevelData>();
foreach (var fileName in await CouchGamesSdk.Experience.ListFilesAsync())
{
    if (!fileName.EndsWith(".json"))
        continue;
    var level = await CouchGamesSdk.Experience.GetFileJsonAsync<LevelData>(fileName);
    if (level != null)
        levels.Add(level);
}
```

| Member | Returns |
| --- | --- |
| `ListFilesAsync()` | Every basename on the current experience, in upload order |
| `HasFile(name)` | Whether that basename is on the current experience |
| `GetFileUrlAsync(name)` | The file's URL on the platform (or a `file://` URI in the mock), or `null` when missing or unavailable |
| `GetFileAsync(name)` | The file's bytes, or `null` on failure |
| `GetFileTextAsync(name)` | The file as UTF-8 (byte-order mark removed), or `null` on failure |
| `GetFileJsonAsync<T>(name)` | The file parsed with `JsonUtility`, or `default` on failure |

Failures in `GetFileAsync`, `GetFileTextAsync`, and `GetFileJsonAsync` (an
unknown name, a failed download, a switch mid-flight, or JSON that doesn't
parse) return `null`/`default` and log the reason with `Debug.LogError`.
`GetFileUrlAsync` returns `null` when a file is absent without logging an error.
A zero-byte file returns an empty array, not `null`.

`JsonUtility` reads only an **object** at the top level. For a file whose root
is an array, wrap it in an object, or read it with `GetFileTextAsync` and a
parser of your choice.

### Trying it without the platform

In the Editor and standalone builds the mock serves a local folder as the
experience: by default `CouchGamesExperience` at the project root (outside
`Assets`, so it isn't imported or shipped), or next to the data folder in a
standalone build.

```
MyGame/
  Assets/
  CouchGamesExperience/
    level-01.json
    level-02.json
```

Point it elsewhere before reading files; a relative path resolves against the
project root:

```csharp
CouchGamesMock.ExperienceFilesDirectory = "Build/Levels";
CouchGamesMock.ExperienceFilesDirectory = null;   // back to the default
```

Every file directly in the folder is served by basename. Subfolders, dotfiles
and `.meta` files are ignored. The folder is read on every call, so files you
add while playing show up at once.

## Local testing

**Window > Couch Games > Mock Lobby** adds fake guests and sends lobby events.
Mock data persists under `Application.persistentDataPath`. The **Saves**
section shows the stored revision and the `CouchGamesMock` switches above
(unavailable load, joining as a guest, refusing the next save, clearing all
mock data). The **Fullscreen and Mute** section flips the mock's fullscreen,
rehearses a phone, and mutes. The **Leaderboards** section signs the mock
player out and shows your lines on each mock board. The **Experience Files** section shows the mock
folder and its files. From code, `CouchGamesSdk.Lobby.AddMockGuest(name)`,
`RemoveMockPlayer(userId)` and `SimulateMockEvent(name, dataJson, senderUserId)`
do what the window's buttons do.

## Supported platform API

Everything in the [guide](https://developer.couchgames.com/docs): saves
(including `FlushSavesAsync()`), gameplay (`GameplayStartAsync()`,
`GameplayEndAsync()`, `GameplayCompleteAsync()`, `CompleteCampaignAsync()`),
experience data and date (`GetExperienceDataAsync()`, `GetExperienceDateAsync()`,
`GetExperienceDateSync()`), experience files, shared game assets
(`GetSharedRootAsync()`, `GetSharedFileUrlAsync()`, `GetSharedFileInfoAsync()`),
game metadata (`GetGameMetadataAsync()`, `SetGameMetadataAsync()`,
`DeleteGameMetadataAsync()`, `ClearGameMetadataAsync()`), shared developer
metadata (`GetSharedMetadataAsync()`, `SetSharedMetadataAsync()`,
`SetSharedMetadataJsonAsync()`, `DeleteSharedMetadataAsync()`), achievements
(`UnlockAchievementAsync()`, `GetAchievementsAsync()`), session stats
(`GetSessionStatsAsync()`), telemetry, play modes, fullscreen and mute,
leaderboards, the lobby, WebRTC signaling, and `ListExperiencesAsync()` /
`OpenExperienceAsync(experienceId)`.

```csharp
var done = await CouchGamesSdk.CompleteCampaignAsync();   // done.AlreadyCompleted on a repeat
var sent = await CouchGamesSdk.FlushSavesAsync();         // sent.Persisted, sent.Flushed
await CouchGamesSdk.DeleteGameMetadataAsync("settings", "volume");
await CouchGamesSdk.SetSharedMetadataJsonAsync("tapestry", "tutorial", "{\"version\":1}");
CouchGamesSdk.Track("level_complete", "{\"level\":3,\"success\":true}");
await CouchGamesSdk.FlushTelemetryAsync();
var url = await CouchGamesSdk.GetSharedFileUrlAsync("audio/theme.ogg");
```

The mock records `CompleteCampaignAsync()` once (it doesn't know which
experience is the campaign), keeps every `Track()` call in
`CouchGamesMock.TrackedEvents` instead of sending it, has no shared assets, and
doesn't simulate signaling.

On the platform, shared metadata (`GetSharedMetadataAsync()`,
`SetSharedMetadataAsync()`, `SetSharedMetadataJsonAsync()`,
`DeleteSharedMetadataAsync()`) is one store across all of a developer's games
for the player, with no clear-all. `SetSharedMetadataJsonAsync()` stores any
JSON value, while `SetSharedMetadataAsync()` stores a string. For a game with
no developer, the get succeeds with a `null` payload, and set and delete fail
with "This game has no shared metadata". Older platform builds lack the calls
and fail. The mock keeps one shared metadata store per project, next to that
project's game metadata. It stores JSON values as given without checking them,
so an invalid value breaks the mock's shared payload until that key is deleted.

### Play modes

```csharp
await CouchGamesSdk.InitializeAsync();
CouchGamesSdk.PlayModeSelected += OnPlayMode;            // (mode, code)
OnPlayMode(CouchGamesSdk.PlayMode, CouchGamesSdk.ShareCode); // it can fire before you subscribe
```

`PlayMode` is `"1-device"`, `"2-devices"` or null; `IsJoining` is true for a
guest ([guide](https://developer.couchgames.com/docs/multiplayer#play-modes-and-room-codes)).
In the mock, `CouchGamesMock.SelectPlayMode("2-devices", "ABCD")` raises the
event, and `CouchGamesMock.IsJoining` makes this client a guest.

### Fullscreen and mute

A fullscreen button in your own UI asks for the platform's fullscreen, the play
bar's own view (the game with the bar under it), not `Screen.fullScreen`:

```csharp
await CouchGamesSdk.InitializeAsync();
fullscreenButton.gameObject.SetActive(CouchGamesSdk.CanToggleFullscreen);
ShowFullscreenIcon(CouchGamesSdk.IsFullscreen);
CouchGamesSdk.FullscreenChanged += ShowFullscreenIcon;
fullscreenButton.onClick.AddListener(async () =>
{
    var result = CouchGamesSdk.IsFullscreen
        ? await CouchGamesSdk.ExitFullscreenAsync()
        : await CouchGamesSdk.RequestFullscreenAsync();
    if (!result.Success)
        Debug.Log(result.Error); // result.Fullscreen is the state now
});
```

Call it from the player's input, as a button's click is: the browser allows
fullscreen only for a few seconds after a tap, click or key press.
`FullscreenChanged` reports every change, the player's too (the bar, Esc), but
not on subscribing. `CouchGamesSdk.Settings.MuteAudio` is the platform's mute,
and `SettingsChanged` reports each change: while it's true, play no sound
whatever your own sound setting says.

```csharp
ApplyMute(CouchGamesSdk.Settings);
CouchGamesSdk.SettingsChanged += ApplyMute;

void ApplyMute(CouchGamesSettings settings)
{
    AudioListener.volume = settings.MuteAudio || !soundOn ? 0f : 1f; // soundOn: your own setting
}
```

The rules are in the [guide](https://developer.couchgames.com/docs/fullscreen-and-mute).
In the mock, `CouchGamesMock.Fullscreen` rehearses the player leaving
fullscreen, `CouchGamesMock.FullscreenToggleable = false` a phone, and
`CouchGamesMock.MuteAudio` the platform's mute; each change raises its event.
On a platform build without these calls, both requests answer
`Success == false`, "Not available", and every read is false.

### Leaderboards

Declare your boards on your game's **Leaderboards** tab in the developer
portal, then submit and read them by key:

```csharp
var sent = await CouchGamesSdk.SubmitScoreAsync("best-time", 8423);
if (sent.Success && sent.Improved)
    ShowNewBest(sent.Entry.Rank);

var read = await CouchGamesSdk.GetLeaderboardAsync("best-time", top: 10, around: 2);
if (read.Success)
{
    foreach (var line in read.Entries)
        Debug.Log($"{line.Rank}. {Players(line.Members)} {line.Score}");   // "2. You and Sam 8423"
    // read.Player is your best line, or null with no score
}

if (sent.Success && !sent.Ranked)
    await CouchGamesSdk.RequestSignInAsync();   // an anonymous player; when a run is over

// "You", "You and Sam", "You, Sam and a guest"
static string Players(IReadOnlyList<CouchGamesLeaderboardMember> members)
{
    var names = members.Select(m => m.IsPlayer ? "You" : m.Name ?? "a guest").ToList();
    return names.Count < 2
        ? string.Join("", names)
        : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[names.Count - 1];
}
```

A board holds one line per group: the players who played a game together.
You alone, Sam alone and you with Sam are three lines. The group is whoever is
in the player's running game when the score arrives: in a room, the room's
running game's players; otherwise the player alone.
`Members` lists this player first, then the others with a name by name, then
guests, whose `Name` is null.

| Call | Answers |
| --- | --- |
| `SubmitScoreAsync(board, score)` | `CouchGamesScoreResult`: `Success`, `Message`, `Entry` (the group's line: `Score`, `Rank`, or null when nothing was stored), `Improved`, `Ranked` |
| `GetLeaderboardAsync(board, top = 10, around = 0, standings = Current)` | `CouchGamesLeaderboardResult`: `Success`, `Message`, `Board` (`Key`, `Name`, `Number`, `Wins`, `Standings`), `Entries` (`Rank`, `Score`, `IsPlayer`, `Members`), `Player` (`Score`, `Rank`, `Ranked`, `Members`, or null), `Total` (ranked lines) |
| `RequestSignInAsync()` | `CouchGamesResponse`: `Success` once the sign-up dialog is open, else `Error` |

`CouchGamesLeaderboardMember` is `Name` (null for a guest), `Guest` (no
account), `IsPlayer` (the player reading) and `AvatarUrl` (null for a guest or
a member who wears no avatar; see [Avatars](#avatars)). A line's `IsPlayer` is true when
this player is in it.

A score is a `long`, a whole number from 0 to
`CouchGamesSdk.MaxLeaderboardScore` (9007199254740991); a `time` board's
scores are milliseconds. `standings: CouchGamesStandings.Previous` reads the
day, week or month before. None of the calls throws: read `Message` (or
`Error`) for the platform's reason. A success can carry a message too, such as
"Preview scores aren't saved" for a test score, or, with `Entry` null, the
message a board that keeps a group's first game only gives a new group with
someone who has played it before; the same group playing again gets its line
back unchanged, with `Improved` false. A room score whose group the platform couldn't establish fails with
"The room couldn't be read, so the score wasn't saved; send it again" after
the platform has already sent it three times. Signing in ends the game and
reloads the page. What every answer means is in the
[guide](https://developer.couchgames.com/docs).

In the mock, add your boards to `CouchGamesMock.Leaderboards`; the mock keeps
them in memory and ranks your submits among the lines you give it:

```csharp
var board = new CouchGamesMockLeaderboard { Key = "best-time", Name = "Best time", Number = "time", Wins = "lower" };
var sams = new CouchGamesMockLine { Score = 7012 };
sams.Members.Add(new CouchGamesMockMember { Name = "sam" });
board.Lines.Add(sams);
var yoursWithAGuest = new CouchGamesMockLine { Score = 9100 };
yoursWithAGuest.Members.Add(CouchGamesMockMember.Player);
yoursWithAGuest.Members.Add(new CouchGamesMockMember { Guest = true });
board.Lines.Add(yoursWithAGuest);
CouchGamesMock.Leaderboards.Add(board);
CouchGamesMock.SignedIn = false;   // an anonymous player: a line of guests only is kept, not ranked
```

A mock submit goes to the line of you and every other player in the mock lobby
(`AddMockGuest`), matched by username; those players always have accounts.
`Repeat` takes `"best"`, `"latest"`, `"total"` and `"first"`. The mock keeps
one set of standings per board, so its previous standings are empty. It
doesn't model test scores, second seats, a room it can't read (`room-unread`),
names it can't read, generated handles, or the read limit. On a platform build without these calls, each answers
`Success == false`, "Not available".

### Avatars

Players pick an avatar on the site. Games get it as `AvatarUrl`, a square
128 px PNG address, in three places: each roster entry, each leaderboard
member, and `GetPlayerAsync()`, which describes the player at this device.
`LoadAvatarAsync(url)` downloads one and answers a `Texture2D`, or null when
the address is empty or not http(s), or the download fails, so a missing
avatar and a failed one are drawn the same way:

```csharp
var me = await CouchGamesSdk.GetPlayerAsync();
nameLabel.text = me.Name ?? "You";
var texture = await CouchGamesSdk.LoadAvatarAsync(me.AvatarUrl);
if (texture != null)
    avatarImage.texture = texture;
else
    initialLabel.text = nameLabel.text.Substring(0, 1);   // no avatar: draw the initial
```

| Call | Answers |
| --- | --- |
| `GetPlayerAsync()` | `CouchGamesPlayerResult`: `Success`, `Message`, `Name`, `AvatarUrl`, `ProfileUsername` (each null without an account) |
| `LoadAvatarAsync(url)` | a `Texture2D`, or null |

`GetPlayerAsync()` answers null for all three to a player without an account,
and on a failure. Their public profile is
`https://couchgames.com/u/<ProfileUsername>`. It has no id: this player's
roster entry is `CouchGamesSdk.Lobby.GetMe()` (on the platform,
`CouchGamesSdk.LocalPlayer` carries only the id and role, so read the avatar
from `GetMe()`). A second player on the same
device gets the same answer. `LoadAvatarAsync()` keeps each texture by
address, so asking again costs nothing, and calls for an address already
downloading share that download; it gives up after
`CouchGamesSdk.AvatarTimeoutSeconds`. Don't destroy the textures it gives you:
other calls for the same address get the same one. Neither call throws.

In the mock, `CouchGamesMock.LocalAvatarUrl` is the local player's avatar
while `CouchGamesMock.SignedIn` is true, and changing either updates the
roster; `CouchGamesSdk.Lobby.SetMockAvatar(userId, url)` gives a mock lobby
player one. On a platform build without `getPlayer`, `GetPlayerAsync()`
answers `Success == false`, "Not available".

### WebRTC signaling

`CouchGamesSdk.WebRtc` finds the other player: `ConnectSignalingAsync(code)`,
`SendSignal(peerId, json)`, `Disconnect()`, `RequestPeers()`, `RequestIceServers()`,
and the `PeerExists`, `PeerJoined`, `PeerLeft`, `SignalReceived`, `PeersReceived`,
`IceServersReceived` and `SignalingClosed` events ([guide](https://developer.couchgames.com/docs/multiplayer#connect-players-with-webrtc)).
Unity's WebGL player has no WebRTC of its own. `CouchGamesSdk.Session` brings
its own peer connections in a WebGL build (see Connection and session); for
anything else, the peer connection is yours: a WebRTC package, or your own
JavaScript. Don't connect signaling yourself while the session runs: both use
the platform's one signaling connection.

### Gameplay completion and the streak

`await CouchGamesSdk.GameplayCompleteAsync()` records the completion. The
response's `Streak` is the player's streak in your game
([guide](https://developer.couchgames.com/docs/gameplay#gameplay-complete)); it's `null`
when the platform didn't send one, so treat that as unknown.

### Experience data

`await CouchGamesSdk.GetExperienceDataAsync()` returns the current experience
as JSON in `PayloadJson`
([fields](https://developer.couchgames.com/docs/experiences#get-experience-data)). Read it
with a JSON parser that keeps nullable numbers: `number` is null for an
unnumbered experience.

### List and open experiences

`await CouchGamesSdk.ListExperiencesAsync()` returns the archive as a JSON
array in `PayloadJson`, and the player's streak in `Streak`
([fields](https://developer.couchgames.com/docs/experiences#list-experiences)). Parse it
with a JSON parser that reads top-level arrays, nullable numbers and
dictionaries: `CouchGamesResponse.GetPayload<T>()` uses `JsonUtility`, which
reads none of them, and this package has no typed wrapper.

`await CouchGamesSdk.OpenExperienceAsync(experienceId)` switches to an id from
that list without reloading. On success the experience-changed event has
already been delivered. On `Success == false`, `Error` carries the platform's
message ([the list](https://developer.couchgames.com/docs/experiences#open-experience)) and
`RawJson` the full response. Until the event arrives or the call fails, make no
other SDK calls.

### `couchgames:experience-changed`

Subscribe through `CouchGamesSdk.Lobby.EventReceived` and compare the name
with `CouchGamesLobby.ExperienceChangedEventName`. Initialize the SDK first, so
the event bridge is connected before you open an experience. The event reaches
solo games too, with an empty `SenderUserId`, and in a lobby it can arrive
because another member switched.

```csharp
await CouchGamesSdk.InitializeAsync();
CouchGamesSdk.Lobby.EventReceived += message =>
{
    if (message.EventName != CouchGamesLobby.ExperienceChangedEventName)
        return;
    // Clear the board and load the new puzzle. DataJson has the event's fields.
    Debug.Log(message.DataJson);
};

var result = await CouchGamesSdk.OpenExperienceAsync(selectedExperienceId);
if (!result.Success)
    Debug.LogWarning(result.Error);
```

`DataJson` holds the [event's fields](https://developer.couchgames.com/docs/experiences#reserved-event-couchgamesexperience-changed).
`Lobby.CurrentGame` is null solo, so read the new experience from the event or
`GetExperienceDataAsync()`. `CouchGamesSdk.ExperienceDataJson` also refreshes
on the event, but on the platform only after its request answers, so don't read
it in your handler.

### Trying archive switching without the platform

`CouchGamesMock.Experiences` is the list the mock archive returns, oldest
first. It starts with the mock's own `mock-experience` entry; add entries to
make them openable, or clear it to stand in for the campaign lock's empty
archive. It lives in memory, so set it up each run:

```csharp
CouchGamesMock.Experiences.Add(new CouchGamesMockExperience
{
    Id = "mock-archive-1",
    ExperienceIndex = 1,
    Number = 1,
    Title = "First daily",
    ActivatedAt = "2026-01-02T00:00:00.000Z",
    Live = false,
    State = "none",
    PlayerStates = { ["mock-guest-1"] = "completed" }
});
CouchGamesMock.Streak = 3;
```

`State` is the local player's. Each row's `players` lists every mock lobby
member (add guests in the Mock Lobby window): the local player at `State`, the
others at their `PlayerStates` entry, or `"none"`. `CouchGamesMock.Streak` is
the `Streak` the mock answers on the list and on `GameplayCompleteAsync()`; the
mock doesn't count completions.

Opening a listed id updates the mock's experience data and date and raises the
event through the mock lobby, with `initiatedByMe: true` and no sender, before
the call succeeds. Missing, current and unknown ids fail without an event. It's
a light simulation: files still come from
`CouchGamesMock.ExperienceFilesDirectory`, saves and metadata share one mock
store, and the switch is instant, so there's no in-flight refusal, no other
member switching, and no campaign-lock reset.
