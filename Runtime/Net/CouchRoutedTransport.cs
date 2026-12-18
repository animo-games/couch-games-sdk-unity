using System;
using System.Collections.Generic;

namespace Animo.CouchGames.Net
{
    /// <summary>A wire the routed transport composes: the lobby tunnel, or a WebRTC star.</summary>
    public interface IRouteWire
    {
        bool SendToAuthority(CouchEnvelope envelope);
        bool SendToPeer(string peerId, CouchEnvelope envelope);
        Action OnEnvelope(Action<CouchEnvelope, string> handler);
        Action OnTransportGap(Action<string, string> handler);
        /// <summary>Optional: null when the wire has no such event.</summary>
        Action OnPeerReady(Action<string> handler);
        /// <summary>Optional: null when the wire has no such event.</summary>
        Action OnPeerLost(Action<string> handler);
        /// <summary>Peers whose link is already up.</summary>
        IReadOnlyList<string> ConnectedPeers();
        void Poll(long nowMs);
        void Close();
    }

    /// <summary>
    /// A session transport that carries each guest on its own wire: WebRTC
    /// (the star) or the lobby tunnel, assigned by the host and fixed until the
    /// host re-routes it between epochs. A port of the web SDK's
    /// CouchRoutedTransport (src/net/routed-transport.ts), itself a port of the
    /// Godot SDK's (netcode/routed_transport.gd), the reference.
    ///
    /// The route handshake rides the lobby on <c>couch-route</c>: the guest
    /// reports, the host queries an unreported guest, assigns a route under a
    /// rising round, and the guest acknowledges. A frame on any other wire is
    /// dropped and reported (wrong-wire).
    /// </summary>
    public sealed class CouchRoutedTransport : ISessionTransport
    {
        public const string RouteEvent = "couch-route";
        public const int RouteProtocolVersion = 1;
        public const string RouteStar = "star";
        public const string RouteLobby = "lobby";
        public const string RouteNone = "none";
        /// <summary>How often the host re-asks an unreported guest and re-sends an unacknowledged assign.</summary>
        public const int RouteRetryMs = 1000;
        /// <summary>How long the host waits for a reported guest's WebRTC link before the tunnel (contract routeLinkDeadline).</summary>
        public const int DefaultLinkDeadlineMs = 12_000;

        private static readonly string[] Routes = { RouteStar, RouteLobby, RouteNone };
        private static readonly string[] LinkDeadGaps = { "rebuild-exhausted", "connect-failed", "pc-init-failed" };

        private sealed class Peer
        {
            public string Route = "";
            public long Round = -1;
            public bool Acked;
            public bool WasRouted;
            public bool Reported;
            public bool Ok;
            public string Reason = "";
            public long Deadline;
            public long NextSend;
        }

        private readonly INetLobby lobby;
        private readonly IRouteWire tunnel;
        private readonly IRouteWire star;
        private readonly bool isHost;
        private readonly bool probeOk;
        private readonly string probeReason;
        private readonly bool requireDatagram;
        private readonly int linkDeadlineMs;
        private readonly List<Action> off = new List<Action>();
        private bool closed;
        private long now;
        private long nextRound;
        private readonly OrderedMap<string, Peer> peers = new OrderedMap<string, Peer>();
        private readonly HashSet<string> starUp = new HashSet<string>();
        private readonly OrderedMap<string, string> pending = new OrderedMap<string, string>();
        private string route = "";
        private long round = -1;
        private bool reported;
        private readonly HashSet<string> reportedDrops = new HashSet<string>();

        private readonly CouchSignal<CouchEnvelope, string> envelopeSignal = new CouchSignal<CouchEnvelope, string>("envelope");
        private readonly CouchSignal<string, string> gapSignal = new CouchSignal<string, string>("transportGap");
        public readonly CouchSignal<string> PeerReady = new CouchSignal<string>("peerReady");
        public readonly CouchSignal<string> PeerLost = new CouchSignal<string>("peerLost");
        /// <summary>Host: a star guest's link is gone for good and it waits for a re-route.</summary>
        public readonly CouchSignal<string> ReroutePending = new CouchSignal<string>("reroutePending");
        /// <summary>Guest: the host refused this player (requireDatagram and no WebRTC).</summary>
        public readonly CouchSignal<string> RouteRefused = new CouchSignal<string>("routeRefused");

        /// <summary>
        /// <paramref name="tunnel"/> is the lobby transport over
        /// <paramref name="lobby"/>; <paramref name="star"/> a started star, or
        /// null. Keeps the role the lobby gives now: a role change means a new
        /// transport.
        /// </summary>
        public CouchRoutedTransport(INetLobby lobby, IRouteWire tunnel, IRouteWire star = null, bool? probeOk = null, string probeReason = "", bool requireDatagram = false, int linkDeadlineMs = DefaultLinkDeadlineMs, long? roundSeed = null)
        {
            this.lobby = lobby;
            this.tunnel = tunnel;
            this.star = star;
            isHost = lobby.IsHost();
            this.probeOk = (probeOk ?? star != null) && star != null;
            this.probeReason = probeReason ?? "";
            this.requireDatagram = requireDatagram;
            this.linkDeadlineMs = linkDeadlineMs;
            nextRound = roundSeed ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            off.Add(((IConnectionLobby)lobby).OnAny(OnLobbyEvent));
            off.Add(((IConnectionLobby)lobby).OnPlayersChanged(_ => OnPlayers()));
            off.Add(tunnel.OnEnvelope((e, s) => Accept(e, s, RouteLobby)));
            off.Add(tunnel.OnTransportGap((p, r) => gapSignal.Emit(p, r)));
            var tunnelLost = tunnel.OnPeerLost(p => PeerLost.Emit(p));
            if (tunnelLost != null) off.Add(tunnelLost);
            if (star != null)
            {
                off.Add(star.OnEnvelope((e, s) => Accept(e, s, RouteStar)));
                off.Add(star.OnTransportGap(OnStarGap));
                var ready = star.OnPeerReady(OnStarReady);
                if (ready != null) off.Add(ready);
                var lost = star.OnPeerLost(OnStarLost);
                if (lost != null) off.Add(lost);
                if (isHost) foreach (var pid in star.ConnectedPeers() ?? new string[0]) starUp.Add(pid);
            }
            OnPlayers();
        }

        /// <summary>Guest: the route this player holds ('' until assigned).</summary>
        public string LocalRoute => route;
        /// <summary>Guest: the host's round for that route (-1 until assigned).</summary>
        public long LocalRound => round;
        /// <summary>This machine has a usable star.</summary>
        public bool HasStar => star != null && probeOk;
        public string ProbeReason => probeReason;

        // --- ISessionTransport ------------------------------------------------------

        public bool SendToAuthority(CouchEnvelope envelope)
        {
            if (isHost || closed) return false;
            return SendOn(route, "", envelope);
        }

        public bool SendToPeer(string peerId, CouchEnvelope envelope)
        {
            if (closed) return false;
            if (!isHost) return peerId == HostId() && SendToAuthority(envelope);
            if (!peers.TryGetValue(peerId, out var p) || !p.Acked) return false;
            return SendOn(p.Route, peerId, envelope);
        }

        /// <summary>Host: one send per routed guest on its own wire.</summary>
        public bool Broadcast(CouchEnvelope envelope)
        {
            if (closed) return false;
            if (!isHost) return SendToAuthority(envelope);
            var any = false;
            foreach (var pair in peers.PairList()) if (pair.Value.Acked) any = SendOn(pair.Value.Route, pair.Key, envelope) || any;
            return any;
        }

        public Action OnEnvelope(Action<CouchEnvelope, string> handler) => envelopeSignal.On(handler);
        public Action OnTransportGap(Action<string, string> handler) => gapSignal.On(handler);

        /// <summary>Host: every guest holds an acknowledged route. Guest: this player holds a usable route.</summary>
        public bool IsReady()
        {
            if (closed) return false;
            if (!isHost) return route == RouteStar || route == RouteLobby;
            foreach (var pair in peers.PairList()) if (!pair.Value.Acked && pair.Value.Route != RouteNone) return false;
            return true;
        }

        public void Poll(long nowMs)
        {
            now = nowMs;
            if (closed) return;
            star?.Poll(nowMs);
            tunnel.Poll(nowMs);
            if (isHost) PollHost();
            else if (!reported) SendReport();
        }

        public void Close()
        {
            if (closed) return;
            closed = true;
            foreach (var o in off) o();
            off.Clear();
            star?.Close();
            tunnel.Close();
        }

        // --- routes ----------------------------------------------------------------

        public string RouteFor(string peerId) => peers.TryGetValue(peerId, out var p) ? p.Route : "";

        public List<string> PendingReroutes() => pending.KeyList();

        /// <summary>Host, between epochs only: moves every pending guest to its new route under a new round.</summary>
        public List<string> ApplyPendingReroutes()
        {
            var moved = new List<string>();
            foreach (var pair in pending.PairList())
            {
                if (!peers.ContainsKey(pair.Key)) continue;
                Assign(pair.Key, pair.Value, "rebuild-exhausted");
                moved.Add(pair.Key);
            }
            pending.Clear();
            return moved;
        }

        // --- host ------------------------------------------------------------------

        private void PollHost()
        {
            foreach (var pair in peers.PairList())
            {
                var pid = pair.Key;
                var p = pair.Value;
                if (!p.Reported)
                {
                    if (now >= p.NextSend)
                    {
                        SendRoute(pid, new Dictionary<string, object> { ["t"] = "query" });
                        p.NextSend = now + RouteRetryMs;
                    }
                    continue;
                }
                if (p.Route == "")
                {
                    var decided = Decide(pid, p);
                    if (decided != "") Assign(pid, decided, RouteReason(p));
                    continue;
                }
                if (!p.Acked && now >= p.NextSend) SendAssign(pid);
            }
        }

        private string Decide(string pid, Peer p)
        {
            var canStar = star != null && probeOk && p.Ok;
            if (canStar && starUp.Contains(pid)) return RouteStar;
            if (canStar && now < p.Deadline) return "";
            return requireDatagram ? RouteNone : RouteLobby;
        }

        private string RouteReason(Peer p)
        {
            if (star == null || !probeOk) return $"host:{(probeReason != "" ? probeReason : "no-webrtc")}";
            if (!p.Ok) return p.Reason != "" ? p.Reason : "guest-probe-failed";
            return "link-deadline";
        }

        private void Assign(string pid, string newRoute, string reason)
        {
            var p = peers[pid];
            nextRound += 1;
            p.Route = newRoute;
            p.Round = nextRound;
            p.Acked = false;
            p.Reason = reason;
            ForgetDrops(pid);
            SendAssign(pid);
        }

        private void SendAssign(string pid)
        {
            var p = peers[pid];
            SendRoute(pid, new Dictionary<string, object> { ["t"] = "assign", ["round"] = (double)p.Round, ["route"] = p.Route, ["reason"] = p.Reason });
            p.NextSend = now + RouteRetryMs;
        }

        private void OnReport(string pid, IDictionary<string, object> d)
        {
            if (!peers.TryGetValue(pid, out var p) || !d.TryGetValue("ok", out var ok) || !(ok is bool okValue)) return;
            if (p.Route != "")
            {
                SendAssign(pid);
                return;
            }
            p.Reported = true;
            p.Ok = okValue;
            p.Reason = d.TryGetValue("reason", out var reason) && reason is string text ? text : "";
            p.Deadline = now + linkDeadlineMs;
        }

        private void OnAck(string pid, IDictionary<string, object> d)
        {
            if (!peers.TryGetValue(pid, out var p)) return;
            if (!d.TryGetValue("round", out var r) || !IsWhole(r) || CouchJson.ToDouble(r) != p.Round) return;
            if (!d.TryGetValue("route", out var ackRoute) || !(ackRoute is string ackText) || ackText != p.Route || p.Acked) return;
            p.Acked = true;
            var rerouted = p.WasRouted;
            p.WasRouted = true;
            if (p.Route == RouteNone) return;
            PeerReady.Emit(pid);
            if (rerouted) gapSignal.Emit(pid, "link-rebuild");
        }

        private void OnPlayers()
        {
            if (!isHost || closed) return;
            var myId = lobby.Me()?.UserId ?? "";
            var present = new HashSet<string>();
            foreach (var row in lobby.Players())
            {
                var pid = row?.UserId ?? "";
                if (pid == "" || pid == myId) continue;
                present.Add(pid);
                if (!peers.ContainsKey(pid)) peers[pid] = new Peer();
            }
            foreach (var pid in peers.KeyList())
            {
                if (present.Contains(pid)) continue;
                peers.Remove(pid);
                pending.Remove(pid);
                ForgetDrops(pid);
            }
        }

        private void OnStarReady(string pid)
        {
            if (isHost) starUp.Add(pid);
            if (StarRouteFor(pid)) PeerReady.Emit(pid);
        }

        private void OnStarLost(string pid)
        {
            starUp.Remove(pid);
            if (StarRouteFor(pid)) PeerLost.Emit(pid);
        }

        private void OnStarGap(string pid, string reason)
        {
            if (!StarRouteFor(pid)) return;
            if (isHost && Array.IndexOf(LinkDeadGaps, reason) >= 0 && !pending.ContainsKey(pid))
            {
                pending[pid] = requireDatagram ? RouteNone : RouteLobby;
                ReroutePending.Emit(pid);
            }
            gapSignal.Emit(pid, reason);
        }

        // --- guest -----------------------------------------------------------------

        private void SendReport()
        {
            reported = true;
            SendRoute("", new Dictionary<string, object> { ["t"] = "report", ["ok"] = probeOk, ["reason"] = probeReason });
        }

        private void OnAssign(IDictionary<string, object> d)
        {
            if (!d.TryGetValue("round", out var r) || !IsWhole(r)) return;
            if (!d.TryGetValue("route", out var rawRoute) || !(rawRoute is string newRoute) || Array.IndexOf(Routes, newRoute) < 0) return;
            var newRound = CouchJson.Trunc(r);
            if (newRound < round) return;
            var changed = newRound != round || newRoute != route;
            round = newRound;
            route = newRoute;
            SendRoute("", new Dictionary<string, object> { ["t"] = "ack", ["round"] = (double)newRound, ["route"] = newRoute });
            if (!changed) return;
            ForgetDrops(HostId());
            if (newRoute != RouteStar) star?.Close();
            if (newRoute == RouteNone) RouteRefused.Emit(d.TryGetValue("reason", out var reason) && reason is string text ? text : "");
            else PeerReady.Emit(HostId());
        }

        // --- wire ------------------------------------------------------------------

        private void OnLobbyEvent(string name, object data, string sender)
        {
            if (name != RouteEvent || closed || !(data is IDictionary<string, object> d)) return;
            if (!d.TryGetValue("v", out var v) || !IsWhole(v) || CouchJson.ToDouble(v) != RouteProtocolVersion) return;
            d.TryGetValue("t", out var t);
            if (isHost)
            {
                if ((t as string) == "report") OnReport(sender, d);
                else if ((t as string) == "ack") OnAck(sender, d);
                return;
            }
            if (sender != HostId()) return;
            if ((t as string) == "query") SendReport();
            else if ((t as string) == "assign") OnAssign(d);
        }

        private void SendRoute(string pid, Dictionary<string, object> body)
        {
            body["v"] = (double)RouteProtocolVersion;
            lobby.Send(RouteEvent, body, isHost ? CouchTarget.Player(pid) : CouchTarget.Host);
        }

        private bool SendOn(string wire, string pid, CouchEnvelope envelope)
        {
            if (wire == RouteStar)
            {
                if (star == null) return false;
                return isHost ? star.SendToPeer(pid, envelope) : star.SendToAuthority(envelope);
            }
            if (wire == RouteLobby) return isHost ? tunnel.SendToPeer(pid, envelope) : tunnel.SendToAuthority(envelope);
            return false;
        }

        private void Accept(CouchEnvelope envelope, string sender, string wire)
        {
            if (closed) return;
            var assigned = "";
            if (isHost) assigned = RouteFor(sender);
            else if (sender == HostId()) assigned = route;
            if (assigned == wire)
            {
                envelopeSignal.Emit(envelope, sender);
                return;
            }
            var reason = assigned != "" ? "wrong-wire" : "unrouted";
            if (!reportedDrops.Add($"{sender}|{reason}")) return;
            gapSignal.Emit(sender, reason);
        }

        private bool StarRouteFor(string pid)
        {
            if (isHost) return RouteFor(pid) == RouteStar;
            return route == RouteStar && pid == HostId();
        }

        private void ForgetDrops(string pid)
        {
            reportedDrops.RemoveWhere(key => key.StartsWith(pid + "|", StringComparison.Ordinal));
        }

        private string HostId() => lobby.Host()?.UserId ?? "";

        private static bool IsWhole(object v) => CouchJson.IsNumber(v) && Math.Floor(CouchJson.ToDouble(v)) == CouchJson.ToDouble(v);
    }
}
