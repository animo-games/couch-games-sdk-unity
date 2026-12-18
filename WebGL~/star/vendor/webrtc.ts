/**
 * `CouchGames.webrtc`: low-level WebRTC signaling. It relays offers, answers
 * and candidates between the players of the lobby, reports who is present,
 * and hands out ICE (STUN/TURN) servers. Peer ids are the players' user ids.
 *
 * The backend has one physical signaling socket, so connects are serialized:
 * a newer connect waits for the older one, and `disconnectSignaling()` cancels
 * a connect still in flight (a socket it opens late is closed again). An
 * unexpected close reconnects by itself unless `autoReconnect` is off; peer
 * connections already made are left alone.
 */
import type { Backend } from './backends/backend.js';
import { Emitter } from './emitter.js';
import { CouchResponse } from './response.js';
import type { Json, RTCIceServerLike, SignalingInfo } from './types.js';
import type { ConnectionPath } from './connection.js';

type WebRTCEvents = {
  signal: [senderPeerId: string, data: Json];
  peerJoined: [peerId: string];
  peerLeft: [peerId: string];
  peerExists: [peerId: string];
  peers: [peerIds: string[]];
  closed: [roomId: string];
  iceServers: [servers: RTCIceServerLike[]];
  reconnecting: [attempt: number];
  reconnected: [];
};

export class CouchWebRTC {
  /** Reconnect after an unexpected close. */
  autoReconnect = true;
  /** This player's peer id once connected (the user id), else ''. */
  peerId = '';
  roomId = '';
  iceServers: RTCIceServerLike[] = [];
  private present = new Set<string>();
  private readonly events = new Emitter<WebRTCEvents>();
  private backend: Backend | null = null;
  private unsubscribe: (() => void)[] = [];
  private generation = 0;
  private wanted: { roomId?: string } | null = null;
  private queue: Promise<unknown> = Promise.resolve();
  private connected = false;
  private reconnectTimer: ReturnType<typeof setTimeout> | undefined;
  private tracked = new Set<RTCPeerConnection>();
  private paths: ConnectionPath[] = [];
  private pathsReading = false;

  /** @internal */
  attach(backend: Backend): void {
    this.backend = backend;
    this.unsubscribe.push(
      backend.on('webrtcSignal', (from, data) => this.events.emit('signal', from, data)),
      backend.on('webrtcPeerJoined', (peer) => {
        this.present.add(peer);
        this.events.emit('peerJoined', peer);
      }),
      backend.on('webrtcPeerExists', (peer) => {
        this.present.add(peer);
        this.events.emit('peerExists', peer);
      }),
      backend.on('webrtcPeerLeft', (peer) => {
        this.present.delete(peer);
        this.events.emit('peerLeft', peer);
      }),
      backend.on('webrtcPeers', (peers) => {
        this.present = new Set(peers);
        this.events.emit('peers', peers);
      }),
      backend.on('webrtcIceServers', (servers) => {
        this.iceServers = servers;
        this.events.emit('iceServers', servers);
      }),
      backend.on('webrtcClosed', (room) => this.handleClosed(room)),
    );
  }

  /** @internal */
  detach(): void {
    clearTimeout(this.reconnectTimer);
    for (const off of this.unsubscribe) off();
    this.unsubscribe = [];
    this.backend = null;
  }

  isAvailable(): boolean {
    return this.backend?.webrtcAvailable() ?? false;
  }

  /** @internal Rises with every connect and disconnect, so a star can tell whether the signaling it joined is still its own. */
  get signalingGeneration(): number {
    return this.generation;
  }

  isConnected(): boolean {
    return this.connected;
  }

  /** The peers signaling has reported present, other than this one. */
  presentPeers(): string[] {
    return [...this.present];
  }

  /**
   * Joins signaling, by default for the active lobby's room. Resolves to a
   * response whose `payload` is `{ peerId, roomId, iceServers }`.
   */
  connectSignaling(roomId?: string): Promise<CouchResponse> {
    clearTimeout(this.reconnectTimer);
    this.wanted = roomId ? { roomId } : {};
    const generation = ++this.generation;
    const run = this.queue.then(() => this.connectOnce(generation, roomId));
    this.queue = run.catch(() => undefined);
    return run;
  }

  private async connectOnce(generation: number, roomId?: string): Promise<CouchResponse> {
    const backend = this.backend;
    if (!backend) return CouchResponse.failure('Call CouchGames.init() first');
    if (generation !== this.generation) return CouchResponse.failure('signaling connect superseded');
    if (this.connected) {
      this.connected = false;
      backend.webrtcDisconnect();
    }
    const res = CouchResponse.from(await backend.webrtcConnect(roomId));
    if (generation !== this.generation) {
      // Canceled while in flight: close the socket it opened late.
      if (res.success) backend.webrtcDisconnect();
      return CouchResponse.failure('signaling connect canceled');
    }
    if (res.success) {
      const info = res.payload as Partial<SignalingInfo>;
      this.connected = true;
      this.peerId = String(info.peerId ?? '');
      this.roomId = String(info.roomId ?? '');
      if (Array.isArray(info.iceServers)) this.iceServers = info.iceServers;
    }
    return res;
  }

  disconnectSignaling(): void {
    clearTimeout(this.reconnectTimer);
    this.wanted = null;
    this.generation++;
    const was = this.connected;
    this.connected = false;
    this.present.clear();
    if (was) this.backend?.webrtcDisconnect();
  }

  sendSignal(targetPeerId: string, data: Json): void {
    this.backend?.webrtcSend(targetPeerId, data);
  }

  /** Asks for fresh ICE servers (TURN credentials expire). Arrives through onIceServers. */
  requestIceServers(): void {
    this.backend?.webrtcRequestIceServers();
  }

  /** Asks for the present peers. Arrives through onPeers; older platform builds never answer. */
  requestPeers(): void {
    this.backend?.webrtcRequestPeers();
  }

  onSignal(handler: (senderPeerId: string, data: Json) => void) {
    return this.events.on('signal', handler);
  }
  onPeerJoined(handler: (peerId: string) => void) {
    return this.events.on('peerJoined', handler);
  }
  onPeerLeft(handler: (peerId: string) => void) {
    return this.events.on('peerLeft', handler);
  }
  /** A peer that was already in the room when this one joined. */
  onPeerExists(handler: (peerId: string) => void) {
    return this.events.on('peerExists', handler);
  }
  onPeers(handler: (peerIds: string[]) => void) {
    return this.events.on('peers', handler);
  }
  onClosed(handler: (roomId: string) => void) {
    return this.events.on('closed', handler);
  }
  onIceServers(handler: (servers: RTCIceServerLike[]) => void) {
    return this.events.on('iceServers', handler);
  }
  onReconnecting(handler: (attempt: number) => void) {
    return this.events.on('reconnecting', handler);
  }
  onReconnected(handler: () => void) {
    return this.events.on('reconnected', handler);
  }

  /**
   * @internal Registers a peer connection the SDK made (the session's WebRTC
   * star) for `getConnectionPaths()`. Returns the function that forgets it.
   */
  trackPeerConnection(pc: RTCPeerConnection): () => void {
    this.tracked.add(pc);
    return () => void this.tracked.delete(pc);
  }

  /**
   * The ICE path of each WebRTC link the SDK holds: one entry per connection,
   * `selected` on the pair in use. Up to one read stale: each call returns
   * what the last read found and starts a new one (`getStats()` is async).
   * Read at diagnostics rate, never per frame.
   */
  getConnectionPaths(): ConnectionPath[] {
    if (!this.pathsReading) {
      this.pathsReading = true;
      void readPaths([...this.tracked])
        .then((paths) => (this.paths = paths))
        .finally(() => (this.pathsReading = false));
    }
    return this.paths.map((p) => ({ ...p }));
  }

  private handleClosed(room: string): void {
    const unexpected = this.connected && this.wanted != null;
    this.connected = false;
    this.events.emit('closed', room);
    if (unexpected && this.autoReconnect) this.scheduleReconnect(1);
  }

  private scheduleReconnect(attempt: number): void {
    const wanted = this.wanted;
    if (!wanted) return;
    const delay = Math.min(30_000, 1000 * 2 ** (attempt - 1));
    this.reconnectTimer = setTimeout(async () => {
      if (this.wanted !== wanted) return;
      this.events.emit('reconnecting', attempt);
      const generation = ++this.generation;
      const res = await (this.queue = this.queue.then(() => this.connectOnce(generation, wanted.roomId)).catch(() => CouchResponse.failure('reconnect failed')));
      if (this.wanted !== wanted) return;
      if (res instanceof CouchResponse && res.success) this.events.emit('reconnected');
      else this.scheduleReconnect(attempt + 1);
    }, delay);
  }
}

/** The selected candidate pair of each connection, from `getStats()`. */
const pcSerial = new WeakMap<RTCPeerConnection, number>();
let nextSerial = 0;

async function readPaths(pcs: RTCPeerConnection[]): Promise<ConnectionPath[]> {
  const out: ConnectionPath[] = [];
  for (const pc of pcs) {
    if (!pcSerial.has(pc)) pcSerial.set(pc, ++nextSerial);
    try {
      const report = await pc.getStats();
      const byId = new Map<string, Record<string, unknown>>();
      report.forEach((stat: Record<string, unknown>) => byId.set(String(stat.id), stat));
      let pair: Record<string, unknown> | undefined;
      for (const stat of byId.values()) {
        if (stat.type === 'transport' && stat.selectedCandidatePairId) pair = byId.get(String(stat.selectedCandidatePairId));
      }
      // Browsers without the transport's selectedCandidatePairId mark the pair instead.
      pair ??= [...byId.values()].find((s) => s.type === 'candidate-pair' && s.selected === true);
      pair ??= [...byId.values()].find((s) => s.type === 'candidate-pair' && s.nominated === true && s.state === 'succeeded');
      if (!pair) continue;
      const local = byId.get(String(pair.localCandidateId)) ?? {};
      const protocol = String(local.protocol ?? '').toLowerCase();
      const localType = String(local.candidateType ?? '');
      const relayProtocol = localType === 'relay' ? String(local.relayProtocol ?? '').toLowerCase() : '';
      out.push({
        ufrag: String(local.usernameFragment || `pc${pcSerial.get(pc)}:${String(pair.id ?? '')}`),
        selected: true,
        protocol,
        relayProtocol,
        localType,
        isDatagram: protocol === 'udp' && (relayProtocol === '' || relayProtocol === 'udp'),
      });
    } catch {
      /* a closed connection has no stats */
    }
  }
  return out;
}
