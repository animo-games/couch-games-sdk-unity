using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Animo.CouchGames.Editor
{
    public sealed class CouchGamesMockWindow : EditorWindow
    {
        private string _guestName = "";
        private string _eventName = "handshake/input";
        private string _eventData = "{}";
        private string _senderUserId = "";

        [MenuItem("Window/Couch Games/Mock Lobby")]
        private static void Open()
        {
            GetWindow<CouchGamesMockWindow>("Couch Games Mock");
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Runtime", EditorStyles.boldLabel);
            if (!EditorApplication.isPlaying)
            {
                EditorGUILayout.HelpBox("Enter Play Mode to use the mock lobby.", MessageType.Info);
                return;
            }

            EditorGUILayout.LabelField("Backend", CouchGamesSdk.IsMock ? "Mock" : "Web");
            EditorGUILayout.LabelField("Local player", CouchGamesSdk.Lobby.GetMe()?.Username ?? "(none)");

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Players", EditorStyles.boldLabel);
            foreach (var player in CouchGamesSdk.Lobby.Players)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField(
                        $"{player.Username} ({player.Role}, slot {player.ControllerSlot})");
                    if (!player.IsHost && GUILayout.Button("Remove", GUILayout.Width(70)))
                        CouchGamesSdk.Lobby.RemoveMockPlayer(player.UserId);
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                _guestName = EditorGUILayout.TextField(_guestName);
                if (GUILayout.Button("Add Guest", GUILayout.Width(90)))
                {
                    _senderUserId = CouchGamesSdk.Lobby.AddMockGuest(_guestName);
                    _guestName = "";
                }
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Saves", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "Stored save",
                CouchGamesSdk.MockHasStoredSave
                    ? $"revision {CouchGamesSdk.MockStoredRevision}"
                    : "(none)");
            CouchGamesMock.SimulateLoadUnavailable = EditorGUILayout.Toggle(
                "Simulate load unavailable", CouchGamesMock.SimulateLoadUnavailable);
            CouchGamesMock.SimulateHostAuthoritative = EditorGUILayout.Toggle(
                "Simulate host authoritative", CouchGamesMock.SimulateHostAuthoritative);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Simulate Unread Save"))
                    CouchGamesMock.SimulateUnreadSave();
                if (GUILayout.Button("Clear Mock Data"))
                    CouchGamesMock.ClearData();
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Fullscreen and Mute", EditorStyles.boldLabel);
            CouchGamesMock.Fullscreen = EditorGUILayout.Toggle("Fullscreen", CouchGamesMock.Fullscreen);
            CouchGamesMock.FullscreenToggleable = EditorGUILayout.Toggle(
                new GUIContent("Toggleable", "Off rehearses a phone, which always plays fullscreen."),
                CouchGamesMock.FullscreenToggleable);
            CouchGamesMock.MuteAudio = EditorGUILayout.Toggle("Mute audio", CouchGamesMock.MuteAudio);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Leaderboards", EditorStyles.boldLabel);
            CouchGamesMock.SignedIn = EditorGUILayout.Toggle(
                new GUIContent("Signed in", "Off rehearses an anonymous player, whose scores aren't ranked."),
                CouchGamesMock.SignedIn);
            if (CouchGamesMock.Leaderboards.Count == 0)
                EditorGUILayout.LabelField("Boards", "(none: add them to CouchGamesMock.Leaderboards)");
            foreach (var board in CouchGamesMock.Leaderboards)
            {
                if (board == null)
                    continue;
                // Each line the local player is in: alone, and with each group.
                var yours = board.Lines
                    .Where(line => line != null && line.Members.Any(member => member != null && member.IsPlayer))
                    .Select(line => $"{Players(line)}: {line.Score}")
                    .ToList();
                EditorGUILayout.LabelField(
                    board.Key ?? "(no key)",
                    yours.Count == 0 ? "(no score)" : string.Join("; ", yours));
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Experience Files", EditorStyles.boldLabel);
            var experienceDirectory = CouchGamesMock.ExperienceFilesDirectory;
            EditorGUILayout.SelectableLabel(experienceDirectory, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            if (!System.IO.Directory.Exists(experienceDirectory))
            {
                EditorGUILayout.HelpBox(
                    "Folder not found. Create it and drop experience files in to serve them by basename.",
                    MessageType.Info);
            }
            else
            {
                // The mock lists synchronously, so the task is already complete.
                var files = CouchGamesSdk.Experience.ListFilesAsync().Result;
                EditorGUILayout.LabelField("Files", files.Count == 0 ? "(none)" : string.Join(", ", files));
                if (GUILayout.Button("Reveal Folder"))
                    EditorUtility.RevealInFinder(experienceDirectory);
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Inject Event", EditorStyles.boldLabel);
            _senderUserId = EditorGUILayout.TextField("Sender user ID", _senderUserId);
            _eventName = EditorGUILayout.TextField("Event", _eventName);
            EditorGUILayout.LabelField("Data JSON");
            _eventData = EditorGUILayout.TextArea(_eventData, GUILayout.MinHeight(60));

            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_senderUserId) ||
                                               string.IsNullOrWhiteSpace(_eventName)))
            {
                if (GUILayout.Button("Deliver to Local Player"))
                {
                    CouchGamesSdk.Lobby.SimulateMockEvent(
                        _eventName,
                        string.IsNullOrWhiteSpace(_eventData) ? "null" : _eventData,
                        _senderUserId);
                }
            }
        }

        // "you", "you and Sam", "you, Sam and a guest".
        private static string Players(CouchGamesMockLine line)
        {
            var names = line.Members
                .Where(member => member != null)
                .OrderBy(member => member.IsPlayer ? 0 : member.Guest ? 2 : 1)
                .Select(member => member.IsPlayer ? "you" : member.Guest ? "a guest" : member.Name)
                .ToList();
            return names.Count <= 1
                ? string.Join(string.Empty, names)
                : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[names.Count - 1];
        }
    }
}
