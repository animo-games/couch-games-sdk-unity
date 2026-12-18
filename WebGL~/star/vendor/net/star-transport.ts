/**
 * The WebRTC star: the host holds one RTCPeerConnection per guest, each guest
 * holds exactly one, to the host. There is no guest-to-guest link and the
 * host relays nothing. A port, for the browser, of the Godot SDK's
 * CouchStarTransport (netcode/star_transport.gd), the reference; its header
 * has the reasoning. The browser runs ICE itself, so this keeps the parts the
 * reference decided, not its engine plumbing:
 *
 * - **Who offers.** The host offers to every guest signaling reports present;
 *   a guest only answers, and only the roster's host.
 * - **Incarnations.** Every connection the host builds gets a new label,
 *   minted above a per-instance random seed, so a restarted host never reuses
 *   the dead one's. A guest whose link is up ignores any other label; a guest
 *   whose link is not up follows the label it last heard (at most
 *   `MAX_INCARNATION_FOLLOWS` times before a link comes up).
 * - **Connect budget.** The host re-sends its offer every second until the
 *   link is up; after `CONNECT_TIMEOUT_MS` it rebuilds once
 *   (`handshake-restart`), then gives up (`connect-failed`). A guest gives up
 *   after `GUEST_CONNECT_TIMEOUT_MS`, longer than the host's whole budget.
 * - **Rebuilds.** A link that came up and died is rebuilt by the host after
 *   1 s, doubling to 5 s; a link that held 30 s starts over; the death after 4
 *   rebuilds in a row is `rebuild-exhausted`, and only a fresh `peerJoined`
 *   revives the guest.
 * - **Lanes.** Three negotiated data channels: input unreliable and
 *   unordered, snapshots unreliable and ordered, the rest reliable. Each kind
 *   rides one lane, and `seq` is per kind, so cross-lane order never makes a gap.
 * - **Identity.** The sender of a frame is the link it came in on, never
 *   anything inside it.
 *
 * Time is explicit: `poll(nowMs)` runs every deadline. The driver polls it
 * before the session.
 */
import { Emitter } from '../emitter.js';
import type { Json, RTCIceServerLike } from '../types.js';
import { fromJsonFrame, KIND, toJsonFrame, type Envelope } from './envelope.js';
import type { SessionRow } from './session.js';

export const STAR_SIGNAL_VERSION = 1;
export const STAR_TIMINGS = {
  connectTimeout: 10_000,
  guestConnectTimeout: 30_000,
  sdpRetransmit: 1000,
  rebuildBackoffBase: 1000,
  rebuildBackoffMax: 5000,
  rebuildStable: 30_000,
} as const;
export const STAR_LIMITS = {
  maxConnectAttempts: 2,
  maxLinkRebuilds: 4,
  maxIncarnationFollows: 8,
  maxPeers: 16,
  maxPendingIce: 64,
  maxSdpChars: 16384,
  maxCandidateChars: 512,
} as const;

/** The lanes, as negotiated data channel ids. */
const LANE_RELIABLE = 0;
const LANE_ORDERED = 1;
const LANE_UNORDERED = 2;

/** The lane a kind rides. */
export function laneForKind(kind: string): 'reliable' | 'unreliable-ordered' | 'unreliable' {
  if (kind === KIND.input) return 'unreliable';
  if (kind === KIND.snapshot) return 'unreliable-ordered';
  return 'reliable';
}

/** The signaling the star needs. `CouchGames.webrtc` is one. */
export interface StarSignaling {
  readonly iceServers: RTCIceServerLike[];
  connectSignaling(): Promise<{ success: boolean; error?: string }>;
  disconnectSignaling(): void;
  /** Rises with every connect and disconnect: lets a star tell whether the signaling it joined is still its own. */
  readonly signalingGeneration?: number;
  sendSignal(targetPeerId: string, data: Json): void;
  presentPeers(): string[];
  onSignal(handler: (senderPeerId: string, data: Json) => void): () => void;
  onPeerJoined(handler: (peerId: string) => void): () => void;
  onPeerExists(handler: (peerId: string) => void): () => void;
  onPeerLeft(handler: (peerId: string) => void): () => void;
  onPeers?(handler: (peerIds: string[]) => void): () => void;
  /** Registers a connection for the path probe; returns the function that forgets it. */
  trackPeerConnection?(pc: RTCPeerConnection): () => void;
}

/** What the star reads of the lobby. `CouchGames.lobby` is one. */
export interface StarRoster {
  isHost(): boolean;
  me(): SessionRow | null;
  host(): SessionRow | null;
}

export type PeerConnectionFactory = (config: RTCConfiguration) => RTCPeerConnection;

/** Whether this page can build a WebRTC peer connection at all. */
export function isWebRTCAvailable(): boolean {
  return typeof (globalThis as { RTCPeerConnection?: unknown }).RTCPeerConnection === 'function';
}

type Events = {
  envelope: [envelope: Envelope, senderId: string];
  peerReady: [peerId: string];
  peerLost: [peerId: string];
  gap: [peerId: string, reason: string];
};

interface Link {
  pc: RTCPeerConnection;
  inc: number;
  lanes: RTCDataChannel[];
  up: boolean;
  upSince: number;
  remoteSet: boolean;
  pendingIce: RTCIceCandidateInit[];
  /** The description this side sent, re-sent until the link is up. */
  sent: { type: string; sdp: string } | null;
  retxAt: number;
  deadline: number;
  untrack: () => void;
  dead: boolean;
}

export class CouchStarTransport {
  private readonly events = new Emitter<Events>();
  private readonly factory: PeerConnectionFactory;
  private isHost_ = false;
  private localId = '';
  private started = false;
  private closed = false;
  private now = 0;
  /** False until the first poll: before it, times come from the clock option. */
  private polled = false;
  private readonly clock: (() => number) | undefined;
  private joinedGeneration: number | undefined;
  private off: (() => void)[] = [];
  private links = new Map<string, Link>();
  private attempts = new Map<string, number>();
  private rebuildLevel = new Map<string, number>();
  private rebuildAt = new Map<string, number>();
  private follows = new Map<string, number>();
  private failed = new Set<string>();
  private departed = new Set<string>();
  private recentlyLost = new Set<string>();
  private warned = new Set<string>();
  /** Guest: candidates that arrived before the offer of their incarnation. */
  private earlyIce: { inc: number; init: RTCIceCandidateInit }[] = [];
  private incSeq: number;

  constructor(
    private readonly signaling: StarSignaling,
    private readonly roster: StarRoster,
    options: {
      factory?: PeerConnectionFactory;
      incarnationSeed?: number;
      /**
       * The driver's clock, read only before the first `poll()`: an offer made
       * while the session starts gets its deadlines on the clock `poll()` will
       * use. Without it, time before the first poll is 0.
       */
      clock?: () => number;
    } = {},
  ) {
    this.clock = options.clock;
    this.factory = options.factory ?? ((config) => new RTCPeerConnection(config));
    this.incSeq = options.incarnationSeed ?? Math.floor(Math.random() * 2 ** 30);
  }

  /** The last poll's time; before the first poll, the clock option's (or 0). */
  private time(): number {
    return this.polled || !this.clock ? this.now : this.clock();
  }

  get isHost(): boolean {
    return this.isHost_;
  }
  /** Guests whose link is up (the host's view), or the host (a guest's). */
  connectedPeers(): string[] {
    return [...this.links].filter(([, l]) => l.up).map(([pid]) => pid);
  }

  /** Joins signaling and starts linking. Latches the role: a role change means a new transport. */
  async start(): Promise<{ success: boolean; error: string }> {
    if (this.started || this.closed) return { success: false, error: 'already-started' };
    this.started = true;
    this.isHost_ = this.roster.isHost();
    this.localId = this.roster.me()?.userId ?? '';
    this.off.push(
      this.signaling.onSignal((from, data) => this.onSignal(from, data)),
      this.signaling.onPeerJoined((pid) => this.onPeerJoined(pid)),
      this.signaling.onPeerExists((pid) => this.discover(pid)),
      this.signaling.onPeerLeft((pid) => this.onPeerLeft(pid)),
    );
    if (this.signaling.onPeers) this.off.push(this.signaling.onPeers((pids) => pids.forEach((pid) => this.discover(pid))));
    const connecting = this.signaling.connectSignaling();
    this.joinedGeneration = this.signaling.signalingGeneration;
    const res = await connecting;
    if (this.closed) return { success: false, error: 'closed' };
    if (!res.success) {
      this.close();
      return { success: false, error: res.error || 'signaling-failed' };
    }
    for (const pid of this.signaling.presentPeers()) this.discover(pid);
    return { success: true, error: '' };
  }

  // --- SessionTransport ------------------------------------------------------

  sendToAuthority(envelope: Envelope): boolean {
    if (this.isHost_) return false;
    const host = this.hostId();
    return host !== '' && this.send(host, envelope);
  }
  sendToPeer(peerId: string, envelope: Envelope): boolean {
    if (!this.isHost_) return peerId === this.hostId() && this.sendToAuthority(envelope);
    return this.send(peerId, envelope);
  }
  broadcast(envelope: Envelope): boolean {
    if (!this.isHost_) return this.sendToAuthority(envelope);
    let any = false;
    for (const pid of this.connectedPeers()) any = this.send(pid, envelope) || any;
    return any;
  }
  isReady(): boolean {
    return this.started && !this.closed;
  }
  onEnvelope(handler: (envelope: Envelope, senderId: string) => void): () => void {
    return this.events.on('envelope', handler);
  }
  onTransportGap(handler: (peerId: string, reason: string) => void): () => void {
    return this.events.on('gap', handler);
  }
  onPeerReady(handler: (peerId: string) => void): () => void {
    return this.events.on('peerReady', handler);
  }
  onPeerLost(handler: (peerId: string) => void): () => void {
    return this.events.on('peerLost', handler);
  }

  poll(nowMs: number): void {
    this.polled = true;
    this.now = nowMs;
    if (this.closed || !this.started) return;
    for (const [pid, at] of [...this.rebuildAt]) {
      if (nowMs < at) continue;
      this.rebuildAt.delete(pid);
      this.issueRebuild(pid);
    }
    for (const [pid, link] of [...this.links]) {
      if (link.up) continue;
      if (link.deadline > 0 && nowMs >= link.deadline) {
        this.onConnectTimeout(pid);
        continue;
      }
      if (link.sent && nowMs >= link.retxAt) {
        link.retxAt = nowMs + STAR_TIMINGS.sdpRetransmit;
        this.sendSdp(pid, link);
      }
    }
  }

  close(): void {
    if (this.closed) return;
    this.closed = true;
    for (const off of this.off) off();
    this.off = [];
    for (const pid of [...this.links.keys()]) this.teardown(pid);
    this.rebuildAt.clear();
    // Only the signaling this star joined: a newer star may share CouchGames.webrtc.
    if (this.started && (this.joinedGeneration === undefined || this.signaling.signalingGeneration === this.joinedGeneration)) this.signaling.disconnectSignaling();
  }

  // --- discovery ---------------------------------------------------------------

  private onPeerJoined(pid: string): void {
    // A fresh arrival re-authorises a peer that failed or left, with a fresh budget.
    this.failed.delete(pid);
    this.rebuildLevel.delete(pid);
    this.rebuildAt.delete(pid);
    this.follows.delete(pid);
    this.attempts.delete(pid);
    if (this.departed.delete(pid) && this.links.has(pid)) {
      // Whatever we hold belongs to an incarnation that is gone.
      const link = this.links.get(pid)!;
      if (link.up) {
        this.recentlyLost.add(pid);
        this.events.emit('peerLost', pid);
      }
      this.teardown(pid);
      this.events.emit('gap', pid, 'peer-rejoined');
    }
    this.discover(pid);
  }

  private discover(pid: string): void {
    if (this.closed || !this.started || !this.isHost_ || !pid || pid === this.localId) return;
    if (this.links.has(pid) || this.failed.has(pid)) return;
    if (this.links.size >= STAR_LIMITS.maxPeers) {
      this.events.emit('gap', pid, 'peer-limit');
      return;
    }
    this.attempts.set(pid, 0);
    this.build(pid);
  }

  private onPeerLeft(pid: string): void {
    this.departed.add(pid);
    this.rebuildAt.delete(pid);
    const link = this.links.get(pid);
    // An established link outlives room presence; anything else is torn down.
    if (link && !link.up) this.teardown(pid);
  }

  // --- links -------------------------------------------------------------------

  /** Host: a new connection to `pid` under a new incarnation, and its offer. */
  private build(pid: string): void {
    this.teardown(pid);
    const link = this.makeLink(pid, ++this.incSeq, STAR_TIMINGS.connectTimeout);
    if (!link) return;
    void (async () => {
      try {
        const offer = await link.pc.createOffer();
        if (link.dead) return;
        await link.pc.setLocalDescription(offer);
        if (link.dead) return;
        link.sent = { type: 'offer', sdp: offer.sdp ?? '' };
        link.retxAt = this.time() + STAR_TIMINGS.sdpRetransmit;
        this.sendSdp(pid, link);
      } catch (err) {
        if (!link.dead) this.reject(pid, 'offer-failed', err);
      }
    })();
  }

  private makeLink(pid: string, inc: number, timeoutMs: number): Link | null {
    let pc: RTCPeerConnection;
    try {
      pc = this.factory({ iceServers: this.signaling.iceServers as RTCIceServer[] });
    } catch (err) {
      this.reject(pid, 'pc-init-failed', err);
      this.events.emit('gap', pid, 'pc-init-failed');
      return null;
    }
    const lanes = [
      pc.createDataChannel('couch-reliable', { negotiated: true, id: LANE_RELIABLE }),
      pc.createDataChannel('couch-ordered', { negotiated: true, id: LANE_ORDERED, ordered: true, maxRetransmits: 0 }),
      pc.createDataChannel('couch-unordered', { negotiated: true, id: LANE_UNORDERED, ordered: false, maxRetransmits: 0 }),
    ];
    const link: Link = { pc, inc, lanes, up: false, upSince: 0, remoteSet: false, pendingIce: [], sent: null, retxAt: 0, deadline: this.time() + timeoutMs, untrack: () => {}, dead: false };
    this.links.set(pid, link);
    link.untrack = this.signaling.trackPeerConnection?.(pc) ?? (() => {});
    pc.onicecandidate = (ev) => {
      if (link.dead || !ev.candidate) return;
      const c = ev.candidate;
      this.signaling.sendSignal(pid, { v: STAR_SIGNAL_VERSION, k: 'ice', inc, candidate: c.candidate, mid: c.sdpMid ?? '', index: c.sdpMLineIndex ?? 0 });
    };
    const opened = () => {
      if (!link.dead && lanes.every((ch) => ch.readyState === 'open')) this.linkUp(pid, link);
    };
    for (const ch of lanes) {
      ch.onopen = opened;
      ch.onclose = () => this.linkDown(pid, link);
      ch.onmessage = (ev) => this.receive(pid, link, ev.data);
    }
    pc.onconnectionstatechange = () => {
      if (pc.connectionState === 'failed' || pc.connectionState === 'closed') this.linkDown(pid, link);
    };
    return link;
  }

  private linkUp(pid: string, link: Link): void {
    if (link.up) return;
    link.up = true;
    link.upSince = this.time();
    link.deadline = 0;
    link.sent = null;
    this.rebuildAt.delete(pid);
    this.follows.delete(pid);
    this.events.emit('peerReady', pid);
    if (this.recentlyLost.delete(pid)) this.events.emit('gap', pid, 'peer-reconnected');
  }

  /** A link that came up and then died. The host rebuilds it after a backoff; the guest follows the host's next offer. */
  private linkDown(pid: string, link: Link): void {
    if (link.dead || !link.up || this.links.get(pid) !== link) return;
    link.up = false;
    const upFor = this.time() - link.upSince;
    this.recentlyLost.add(pid);
    this.events.emit('peerLost', pid);
    if (!this.isHost_ || this.closed || this.departed.has(pid) || this.failed.has(pid)) return;
    if (upFor >= STAR_TIMINGS.rebuildStable) this.rebuildLevel.delete(pid);
    const level = this.rebuildLevel.get(pid) ?? 0;
    if (level >= STAR_LIMITS.maxLinkRebuilds) {
      this.teardown(pid);
      this.failed.add(pid);
      console.error(`CouchGames SDK: the WebRTC link to ${pid} died after ${level} rebuilds in a row; giving up`);
      this.events.emit('gap', pid, 'rebuild-exhausted');
      return;
    }
    this.rebuildLevel.set(pid, level + 1);
    this.rebuildAt.set(pid, this.time() + Math.min(STAR_TIMINGS.rebuildBackoffBase * 2 ** level, STAR_TIMINGS.rebuildBackoffMax));
  }

  private issueRebuild(pid: string): void {
    const link = this.links.get(pid);
    if (this.closed || !this.isHost_ || !link || link.up || this.departed.has(pid) || this.failed.has(pid)) return;
    this.attempts.set(pid, 0);
    this.build(pid);
    this.events.emit('gap', pid, 'link-rebuild');
  }

  private onConnectTimeout(pid: string): void {
    if (!this.isHost_) {
      this.giveUp(pid, `the host ${pid} never connected`);
      return;
    }
    const attempts = (this.attempts.get(pid) ?? 0) + 1;
    this.attempts.set(pid, attempts);
    if (attempts >= STAR_LIMITS.maxConnectAttempts) {
      this.giveUp(pid, `${pid} never connected`);
      return;
    }
    this.build(pid);
    this.events.emit('gap', pid, 'handshake-restart');
  }

  private giveUp(pid: string, why: string): void {
    this.teardown(pid);
    this.failed.add(pid);
    console.error(`CouchGames SDK: WebRTC: ${why}; giving up`);
    this.events.emit('gap', pid, 'connect-failed');
  }

  private teardown(pid: string): void {
    const link = this.links.get(pid);
    if (!link) return;
    this.links.delete(pid);
    link.dead = true;
    link.untrack();
    for (const ch of link.lanes) {
      ch.onopen = ch.onclose = ch.onmessage = null;
      try {
        ch.close();
      } catch {
        /* already closed */
      }
    }
    link.pc.onicecandidate = link.pc.onconnectionstatechange = null;
    try {
      link.pc.close();
    } catch {
      /* already closed */
    }
  }

  // --- signaling ---------------------------------------------------------------

  private sendSdp(pid: string, link: Link): void {
    if (!link.sent) return;
    this.signaling.sendSignal(pid, { v: STAR_SIGNAL_VERSION, k: 'sdp', inc: link.inc, type: link.sent.type, sdp: link.sent.sdp });
  }

  private onSignal(from: string, data: Json): void {
    if (this.closed || !this.started || data === null || typeof data !== 'object' || Array.isArray(data)) return;
    const d = data as Record<string, Json>;
    if (d.v !== STAR_SIGNAL_VERSION || typeof d.inc !== 'number' || !Number.isSafeInteger(d.inc)) return this.reject(from, 'bad-signal');
    if (!this.isHost_ && from !== this.hostId()) return this.reject(from, 'not-the-host');
    if (this.isHost_ && this.departed.has(from) && !this.links.has(from)) return;
    if (d.k === 'sdp') this.onSdp(from, d);
    else if (d.k === 'ice') this.onIce(from, d);
    else this.reject(from, 'bad-signal');
  }

  private onSdp(from: string, d: Record<string, Json>): void {
    const type = d.type;
    const sdp = d.sdp;
    if (typeof sdp !== 'string' || sdp.length > STAR_LIMITS.maxSdpChars) return this.reject(from, 'bad-sdp');
    const inc = d.inc as number;
    const link = this.links.get(from);
    if (this.isHost_) {
      // The host is the sole minter: only an answer to its live incarnation counts.
      if (type !== 'answer' || !link || link.inc !== inc || link.remoteSet) return;
      link.remoteSet = true;
      void link.pc
        .setRemoteDescription({ type: 'answer', sdp })
        .then(() => this.flushIce(link))
        .catch((err) => !link.dead && this.reject(from, 'sdp-rejected', err));
      return;
    }
    if (type !== 'offer' || this.failed.has(from)) return;
    if (link && link.inc === inc) {
      // A retransmit: the host may have lost our answer.
      if (link.sent) this.sendSdp(from, link);
      return;
    }
    if (link?.up) return; // an established link is never disturbed
    const follows = this.follows.get(from) ?? 0;
    if (follows >= STAR_LIMITS.maxIncarnationFollows) return this.reject(from, 'too-many-incarnations');
    this.follows.set(from, follows + 1);
    this.teardown(from);
    const fresh = this.makeLink(from, inc, STAR_TIMINGS.guestConnectTimeout);
    if (!fresh) return;
    fresh.remoteSet = true;
    fresh.pendingIce = this.earlyIce.filter((e) => e.inc === inc).map((e) => e.init);
    this.earlyIce = [];
    void (async () => {
      try {
        await fresh.pc.setRemoteDescription({ type: 'offer', sdp });
        if (fresh.dead) return;
        await this.flushIce(fresh);
        const answer = await fresh.pc.createAnswer();
        if (fresh.dead) return;
        await fresh.pc.setLocalDescription(answer);
        if (fresh.dead) return;
        // The guest answers each offer it gets and never re-sends on its own.
        fresh.retxAt = Number.POSITIVE_INFINITY;
        fresh.sent = { type: 'answer', sdp: answer.sdp ?? '' };
        this.sendSdp(from, fresh);
      } catch (err) {
        if (!fresh.dead) this.reject(from, 'sdp-rejected', err);
      }
    })();
  }

  private onIce(from: string, d: Record<string, Json>): void {
    if (typeof d.candidate !== 'string' || d.candidate.length > STAR_LIMITS.maxCandidateChars) return this.reject(from, 'bad-ice');
    const init: RTCIceCandidateInit = { candidate: d.candidate, sdpMid: typeof d.mid === 'string' && d.mid ? d.mid : null, sdpMLineIndex: typeof d.index === 'number' ? d.index : 0 };
    const link = this.links.get(from);
    if (!link || link.inc !== d.inc) {
      // A guest can hear an incarnation's candidates before its offer: keep them for it.
      if (!this.isHost_ && !link?.up && this.earlyIce.length < STAR_LIMITS.maxPendingIce) this.earlyIce.push({ inc: d.inc as number, init });
      return;
    }
    if (!link.remoteSet || !link.pc.remoteDescription) {
      if (link.pendingIce.length < STAR_LIMITS.maxPendingIce) link.pendingIce.push(init);
      return;
    }
    void link.pc.addIceCandidate(init).catch(() => this.reject(from, 'ice-rejected'));
  }

  private async flushIce(link: Link): Promise<void> {
    const pending = link.pendingIce.splice(0);
    for (const init of pending) {
      if (link.dead) return;
      await link.pc.addIceCandidate(init).catch(() => undefined);
    }
  }

  // --- frames ------------------------------------------------------------------

  private send(pid: string, envelope: Envelope): boolean {
    const link = this.links.get(pid);
    if (!link || !link.up) return false;
    const lane = laneForKind(envelope.kind);
    const ch = link.lanes[lane === 'unreliable' ? LANE_UNORDERED : lane === 'unreliable-ordered' ? LANE_ORDERED : LANE_RELIABLE]!;
    if (ch.readyState !== 'open') return false;
    try {
      ch.send(JSON.stringify(toJsonFrame(envelope)));
      return true;
    } catch (err) {
      this.reject(pid, 'send-failed', err);
      return false;
    }
  }

  private receive(pid: string, link: Link, data: unknown): void {
    if (link.dead || this.links.get(pid) !== link) return;
    let frame: unknown;
    try {
      frame = typeof data === 'string' ? JSON.parse(data) : null;
    } catch {
      frame = null;
    }
    const decoded = fromJsonFrame(frame);
    if (!decoded.envelope) return this.reject(pid, decoded.error || 'bad-frame');
    // The sender is the link the frame came in on.
    this.events.emit('envelope', decoded.envelope, pid);
  }

  /** Once per kind of problem: a hostile or broken peer must not fill the log. */
  private reject(pid: string, what: string, err?: unknown): void {
    if (this.warned.has(what)) return;
    if (this.warned.size < 32) this.warned.add(what);
    console.warn(`CouchGames SDK: WebRTC: dropped ${what} from ${pid}`, err ?? '');
  }

  private hostId(): string {
    return this.roster.host()?.userId ?? '';
  }
}
