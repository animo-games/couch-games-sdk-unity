using System;
using System.Collections.Generic;
using System.Diagnostics;
using Animo.CouchGames.Net;
using UnityEngine;

namespace Animo.CouchGames
{
    /// <summary>
    /// Puts the engine-free connection layer (Runtime/Net) on the Unity
    /// package: <see cref="CouchGamesSdk.Connection"/> reads
    /// <see cref="CouchGamesSdk.Lobby"/> once the SDK has initialized, and
    /// <see cref="CouchGamesSdk.Session"/> drives a host-authoritative session
    /// over the lobby's events. Both are polled every frame by the SDK's
    /// runtime object.
    /// </summary>
    internal static class CouchGamesNet
    {
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static CouchGamesNetLobby _lobby;
        private static bool _bound;

        internal static readonly CouchConnection Connection = new CouchConnection();
        internal static CouchLobbySession Session => _session ??= new CouchLobbySession(NetLobby, Connection, Star);
        private static CouchLobbySession _session;

        /// <summary>WebRTC for the session: the web SDK's star in a WebGL build, none elsewhere (every guest rides the lobby).</summary>
        private static readonly CouchStarBridge Star =
#if UNITY_WEBGL && !UNITY_EDITOR
            new CouchStarBridge(new CouchGamesWebGlStar());
#else
            null;
#endif

        private static CouchGamesNetLobby NetLobby => _lobby ??= new CouchGamesNetLobby(CouchGamesSdk.Lobby);

        static CouchGamesNet()
        {
            CouchNetLog.Info ??= line => UnityEngine.Debug.Log(line);
            CouchNetLog.Warn ??= line => UnityEngine.Debug.LogWarning(line);
            CouchNetLog.Error ??= line => UnityEngine.Debug.LogError(line);
        }

        /// <summary>Milliseconds on one monotonic clock, for every poll.</summary>
        internal static long NowMs => Clock.ElapsedMilliseconds;

        /// <summary>Every frame: binds the connection once the SDK has initialized, then runs both timers.</summary>
        internal static void Poll()
        {
            if (!CouchGamesSdk.IsInitialized) return;
            var now = NowMs;
            if (!_bound)
            {
                _bound = true;
                Connection.Poll(now);
                // On couchgames.com the platform draws the reconnecting, away and left notices itself.
                Connection.Bind(NetLobby, platformUi: !CouchGamesSdk.IsMock);
            }
            // The star's news first, so the session's poll sees it this frame.
            Star?.Drain();
            Session.Poll(now);
            Connection.Poll(now);
        }
    }

    /// <summary><see cref="CouchGamesLobby"/> as the connection layer reads it.</summary>
    internal sealed class CouchGamesNetLobby : INetLobby
    {
        private readonly CouchGamesLobby _lobby;

        internal CouchGamesNetLobby(CouchGamesLobby lobby)
        {
            _lobby = lobby;
        }

        private static CouchRow Row(CouchLobbyPlayer player)
        {
            return player == null ? null : new CouchRow(player.UserId, player.Username, player.role ?? "", player.ControllerSlot, player.status ?? "");
        }

        public bool IsAvailable() => _lobby.IsAvailable;

        public IReadOnlyList<CouchRow> Players()
        {
            var rows = new List<CouchRow>(_lobby.Players.Count);
            foreach (var player in _lobby.Players) rows.Add(Row(player));
            return rows;
        }

        public CouchRow Me() => Row(_lobby.GetMe());

        public CouchRow Host()
        {
            foreach (var player in _lobby.Players) if (player.role == "host") return Row(player);
            return null;
        }

        public IReadOnlyList<CouchRow> Guests()
        {
            var rows = new List<CouchRow>();
            foreach (var player in _lobby.Players) if (player.role == "guest") rows.Add(Row(player));
            return rows;
        }

        public bool IsHost() => _lobby.GetMe()?.role == "host";

        public bool SendNet(object data, CouchTarget target)
        {
            if (!_lobby.IsAvailable) return false;
            Send(CouchLobbyEvents.Net, data, target);
            return true;
        }

        public void Send(string eventName, object data, CouchTarget target)
        {
            var lobbyTarget = target == null ? null : new CouchLobbyTarget { userId = target.UserId, role = target.Role };
            _lobby.SendEvent(eventName, CouchJson.Stringify(data), lobbyTarget);
        }

        public Action OnAny(Action<string, object, string> handler)
        {
            void Forward(CouchLobbyEvent e)
            {
                // A frame that isn't JSON reaches the handler as null, which the session drops as not-a-dictionary.
                CouchJson.TryParse(e.DataJson, out var data);
                handler(e.EventName, data, e.SenderUserId);
            }
            _lobby.EventReceived += Forward;
            return () => _lobby.EventReceived -= Forward;
        }

        public Action OnPlayersChanged(Action<IReadOnlyList<CouchRow>> handler)
        {
            void Forward(IReadOnlyList<CouchLobbyPlayer> _) => handler(Players());
            _lobby.PlayersChanged += Forward;
            return () => _lobby.PlayersChanged -= Forward;
        }
    }
}
