using System;
using System.Collections.Generic;

namespace Animo.CouchGames.Net
{
    /// <summary>
    /// Where the connection layer's console lines go. Engine-free, so it says
    /// nothing until a host sets these: the Unity package points them at
    /// <c>Debug.Log</c>, <c>Debug.LogWarning</c> and <c>Debug.LogError</c>.
    /// </summary>
    public static class CouchNetLog
    {
        public static Action<string> Info;
        public static Action<string> Warn;
        public static Action<string> Error;

        internal static void I(string line) => Info?.Invoke(line);
        internal static void W(string line) => Warn?.Invoke(line);
        internal static void E(string line) => Error?.Invoke(line);

        /// <summary>Runs one handler; a handler that throws is logged, and the others still run.</summary>
        internal static void Guard(string name, Action call)
        {
            try
            {
                call();
            }
            catch (Exception err)
            {
                E($"CouchGames SDK: a \"{name}\" handler threw: {err}");
            }
        }
    }

    /// <summary>
    /// One event the connection layer tells. <c>On</c> returns the function
    /// that unsubscribes. Handlers run in the order they subscribed, over a
    /// copy of the list, and one that throws never stops the others.
    /// </summary>
    public sealed class CouchSignal
    {
        private readonly string name;
        private readonly List<Action> handlers = new List<Action>();
        public CouchSignal(string name) { this.name = name; }
        public Action On(Action handler)
        {
            handlers.Add(handler);
            return () => handlers.Remove(handler);
        }
        public void Emit()
        {
            foreach (var h in handlers.ToArray()) CouchNetLog.Guard(name, h);
        }
        public void Clear() => handlers.Clear();
    }

    /// <inheritdoc cref="CouchSignal"/>
    public sealed class CouchSignal<T1>
    {
        private readonly string name;
        private readonly List<Action<T1>> handlers = new List<Action<T1>>();
        public CouchSignal(string name) { this.name = name; }
        public Action On(Action<T1> handler)
        {
            handlers.Add(handler);
            return () => handlers.Remove(handler);
        }
        public void Emit(T1 a)
        {
            foreach (var h in handlers.ToArray()) CouchNetLog.Guard(name, () => h(a));
        }
        public void Clear() => handlers.Clear();
    }

    /// <inheritdoc cref="CouchSignal"/>
    public sealed class CouchSignal<T1, T2>
    {
        private readonly string name;
        private readonly List<Action<T1, T2>> handlers = new List<Action<T1, T2>>();
        public CouchSignal(string name) { this.name = name; }
        public Action On(Action<T1, T2> handler)
        {
            handlers.Add(handler);
            return () => handlers.Remove(handler);
        }
        public void Emit(T1 a, T2 b)
        {
            foreach (var h in handlers.ToArray()) CouchNetLog.Guard(name, () => h(a, b));
        }
        public void Clear() => handlers.Clear();
    }

    /// <inheritdoc cref="CouchSignal"/>
    public sealed class CouchSignal<T1, T2, T3>
    {
        private readonly string name;
        private readonly List<Action<T1, T2, T3>> handlers = new List<Action<T1, T2, T3>>();
        public CouchSignal(string name) { this.name = name; }
        public Action On(Action<T1, T2, T3> handler)
        {
            handlers.Add(handler);
            return () => handlers.Remove(handler);
        }
        public void Emit(T1 a, T2 b, T3 c)
        {
            foreach (var h in handlers.ToArray()) CouchNetLog.Guard(name, () => h(a, b, c));
        }
        public void Clear() => handlers.Clear();
    }

    /// <inheritdoc cref="CouchSignal"/>
    public sealed class CouchSignal<T1, T2, T3, T4, T5>
    {
        private readonly string name;
        private readonly List<Action<T1, T2, T3, T4, T5>> handlers = new List<Action<T1, T2, T3, T4, T5>>();
        public CouchSignal(string name) { this.name = name; }
        public Action On(Action<T1, T2, T3, T4, T5> handler)
        {
            handlers.Add(handler);
            return () => handlers.Remove(handler);
        }
        public void Emit(T1 a, T2 b, T3 c, T4 d, T5 e)
        {
            foreach (var h in handlers.ToArray()) CouchNetLog.Guard(name, () => h(a, b, c, d, e));
        }
        public void Clear() => handlers.Clear();
    }

    /// <summary>A lobby roster row, as the connection layer reads it.</summary>
    public sealed class CouchRow
    {
        public CouchRow(string userId, string username = "", string role = "", int controllerSlot = -1, string status = "")
        {
            UserId = userId ?? "";
            Username = username ?? "";
            Role = role ?? "";
            ControllerSlot = controllerSlot;
            Status = status ?? "";
        }

        public string UserId { get; }
        public string Username { get; }
        /// <summary><c>host</c>, <c>guest</c>, or '' for a player with no role.</summary>
        public string Role { get; }
        /// <summary>-1 when unassigned.</summary>
        public int ControllerSlot { get; }
        /// <summary>The platform's game status: <c>playing</c>, <c>disconnected</c>, <c>lobby</c>, ...</summary>
        public string Status { get; }
    }

    /// <summary>Who a lobby event goes to: one player, the host, or (null) everyone else.</summary>
    public sealed class CouchTarget
    {
        private CouchTarget(string userId, string role)
        {
            UserId = userId;
            Role = role;
        }

        public string UserId { get; }
        public string Role { get; }
        public static CouchTarget Player(string userId) => new CouchTarget(userId, null);
        public static readonly CouchTarget Host = new CouchTarget(null, "host");
    }

    /// <summary>The lobby events the connection layer reads and sends.</summary>
    public static class CouchLobbyEvents
    {
        /// <summary>The session's frames ride this one event.</summary>
        public const string Net = "couch-net";
        /// <summary>This player's own lobby link came back.</summary>
        public const string Reconnected = "couchgames:reconnected";
        /// <summary>Another player's link came back; data <c>{userId}</c>.</summary>
        public const string PeerReconnected = "couchgames:peer-reconnected";
    }

    /// <summary>What the connection reads from the lobby.</summary>
    public interface IConnectionLobby
    {
        IReadOnlyList<CouchRow> Players();
        CouchRow Me();
        /// <summary>Who hosts: the row whose role is host, or null.</summary>
        CouchRow Host();
        Action OnPlayersChanged(Action<IReadOnlyList<CouchRow>> handler);
        Action OnAny(Action<string, object, string> handler);
    }

    /// <summary>What the session reads of the lobby.</summary>
    public interface ISessionRoster
    {
        bool IsAvailable();
        IReadOnlyList<CouchRow> Players();
        CouchRow Me();
        CouchRow Host();
        IReadOnlyList<CouchRow> Guests();
        bool IsHost();
    }

    /// <summary>The lobby the standard driver runs over: <c>CouchGames.Lobby</c>, a local lobby, or a test double.</summary>
    public interface INetLobby : ISessionRoster, IConnectionLobby
    {
        new IReadOnlyList<CouchRow> Players();
        new CouchRow Me();
        new CouchRow Host();
        /// <summary>Sends a session frame on <see cref="CouchLobbyEvents.Net"/>. Answers whether the lobby took it.</summary>
        bool SendNet(object data, CouchTarget target);
        /// <summary>Any other event: the routing handshake rides <c>couch-route</c>.</summary>
        void Send(string eventName, object data, CouchTarget target);
    }
}
