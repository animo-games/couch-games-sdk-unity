/**
 * The WebRTC star for Unity WebGL builds.
 *
 * Unity's WebGL player has no WebRTC of its own, so the C# session driver
 * reaches the browser's through this bundle: the web SDK's CouchStarTransport
 * and its path probe (vendored, unchanged, under vendor/), over the platform's
 * `window.CouchGames.webrtc` signaling. build.mjs bundles this file into
 * Runtime/Plugins/WebGL/CouchGamesStar.jspre; CouchGamesUnity.jslib exposes it
 * to C# (CGU_Star*), and Runtime/CouchGamesStar.cs implements ISessionWebRtc
 * over those calls.
 *
 * Calls go one way, C# to JS. What the star reports back (frames, links up and
 * down, gaps, the answers to start and probe) waits in one queue that C# drains
 * every frame, so nothing calls into the Unity module from a browser callback.
 */
import { CouchWebRTC } from './vendor/webrtc.js';
import { CouchStarTransport, isWebRTCAvailable } from './vendor/net/star-transport.js';
import { probeWebRTC } from './vendor/net/webrtc-probe.js';
import { fromJsonFrame, toJsonFrame } from './vendor/net/envelope.js';

// The same reasons as the C# driver's (CouchLobbySession.ErrorNoWebRtc and
// ErrorSignalingUnavailable) and the web SDK's.
const ERROR_NO_WEBRTC = 'no-webrtc-implementation';
const ERROR_SIGNALING_UNAVAILABLE = 'signaling-unavailable';

type Row = { userId: string; username?: string; role?: string; controllerSlot?: number; status?: string };
type Roster = { isHost: boolean; me: Row | null; host: Row | null };
type Handler = (...args: any[]) => void;

interface PlatformRtc {
  connectSignaling?(roomId?: string): Promise<unknown>;
  disconnectSignaling?(): void;
  sendSignal?(target: string, data: unknown): void;
  requestIceServers?(): void;
  requestPeers?(): void;
  onSignal?(cb: (from: string, data: unknown) => void): void;
  onPeerJoined?(cb: (peer: string) => void): void;
  onPeerLeft?(cb: (peer: string) => void): void;
  onPeerExists?(cb: (peer: string) => void): void;
  onSignalingClosed?(cb: (room: string) => void): void;
  onIceServers?(cb: (servers: unknown) => void): void;
  onPeers?(cb: (peers: unknown) => void): void;
}

function platformRtc(): PlatformRtc | null {
  const sdk = (globalThis as { CouchGames?: { webrtc?: PlatformRtc } }).CouchGames;
  return sdk?.webrtc ?? null;
}

function plain<T>(value: unknown, fallback: T): T {
  if (value == null) return fallback;
  try {
    return JSON.parse(JSON.stringify(value)) as T;
  } catch {
    return fallback;
  }
}

/**
 * The part of the web SDK's platform backend that CouchWebRTC uses. The
 * platform's webrtc callbacks are additive and can't be taken off, so they are
 * registered once, the first time a star needs them, and fan out from here.
 */
class RtcBackend {
  private handlers = new Map<string, Set<Handler>>();
  private ok = false;
  private hooked = false;

  available(): boolean {
    this.hook();
    return this.ok;
  }

  private hook(): void {
    if (this.hooked) return;
    const rtc = platformRtc();
    // onSignalingClosed marks the bridge revision whose peer ids are user ids.
    if (!rtc || typeof rtc.onSignalingClosed !== 'function') return;
    this.hooked = true;
    this.ok = true;
    rtc.onSignal?.((sender, data) => {
      let value: unknown = data;
      if (typeof value === 'string') {
        try {
          value = JSON.parse(value);
        } catch {
          /* leave it a string */
        }
      }
      this.emit('webrtcSignal', String(sender), plain(value, null));
    });
    rtc.onPeerJoined?.((peer) => this.emit('webrtcPeerJoined', String(peer)));
    rtc.onPeerLeft?.((peer) => this.emit('webrtcPeerLeft', String(peer)));
    rtc.onPeerExists?.((peer) => this.emit('webrtcPeerExists', String(peer)));
    rtc.onSignalingClosed((room) => this.emit('webrtcClosed', room == null ? '' : String(room)));
    rtc.onIceServers?.((servers) => {
      const list = plain<unknown>(servers, []);
      if (Array.isArray(list)) this.emit('webrtcIceServers', list);
    });
    rtc.onPeers?.((peers) => {
      const list = plain<unknown>(peers, []);
      if (Array.isArray(list)) this.emit('webrtcPeers', list.map(String));
    });
  }

  on(event: string, handler: Handler): () => void {
    let set = this.handlers.get(event);
    if (!set) this.handlers.set(event, (set = new Set()));
    set.add(handler);
    return () => set!.delete(handler);
  }

  private emit(event: string, ...args: unknown[]): void {
    for (const handler of [...(this.handlers.get(event) ?? [])]) {
      try {
        handler(...args);
      } catch (err) {
        console.error('CouchGames star:', err);
      }
    }
  }

  webrtcAvailable(): boolean {
    return this.available();
  }
  async webrtcConnect(roomId?: string): Promise<unknown> {
    const rtc = platformRtc();
    if (!this.available() || !rtc?.connectSignaling) return { success: false, error: 'WebRTC bridge not available' };
    try {
      return plain(await (roomId ? rtc.connectSignaling(roomId) : rtc.connectSignaling()), {});
    } catch (err) {
      return { success: false, error: err instanceof Error ? err.message : String(err) };
    }
  }
  webrtcSend(target: string, data: unknown): void {
    if (this.available()) platformRtc()?.sendSignal?.(target, data);
  }
  webrtcRequestIceServers(): void {
    if (this.available()) platformRtc()?.requestIceServers?.();
  }
  webrtcRequestPeers(): void {
    if (this.available()) platformRtc()?.requestPeers?.();
  }
  webrtcDisconnect(): void {
    if (this.available()) platformRtc()?.disconnectSignaling?.();
  }
}

const backend = new RtcBackend();
let webrtc: CouchWebRTC | null = null;

function signaling(): CouchWebRTC {
  if (!webrtc) {
    webrtc = new CouchWebRTC();
    webrtc.attach(backend as never);
  }
  return webrtc;
}

interface Entry {
  star: CouchStarTransport;
  roster: Roster;
  /** The last poll's time, and when (performance.now()) it was given. */
  now: number;
  at: number;
}

const stars = new Map<number, Entry>();
let nextHandle = 1;
/** What C# drains every frame: [handle, kind, ...]. */
let queue: unknown[][] = [];

function push(...item: unknown[]): void {
  queue.push(item);
}

function parseRoster(json: string): Roster {
  const raw = plain<Partial<Roster>>(JSON.parse(json || '{}'), {});
  return { isHost: raw.isHost === true, me: raw.me ?? null, host: raw.host ?? null };
}

const bridge = {
  /** Why this page can't run a star, or ''. */
  unavailable(): string {
    if (!isWebRTCAvailable()) return ERROR_NO_WEBRTC;
    return backend.available() ? '' : ERROR_SIGNALING_UNAVAILABLE;
  },

  create(rosterJson: string, nowMs: number): number {
    const handle = nextHandle++;
    const entry: Entry = { star: null as unknown as CouchStarTransport, roster: parseRoster(rosterJson), now: nowMs, at: performance.now() };
    const roster = {
      isHost: () => entry.roster.isHost,
      me: () => entry.roster.me,
      host: () => entry.roster.host,
    };
    const star = new CouchStarTransport(signaling(), roster, { clock: () => entry.now + (performance.now() - entry.at) });
    entry.star = star;
    star.onEnvelope((envelope, sender) => push(handle, 'envelope', sender, JSON.stringify(toJsonFrame(envelope))));
    star.onPeerReady((peer) => push(handle, 'ready', peer));
    star.onPeerLost((peer) => push(handle, 'lost', peer));
    star.onTransportGap((peer, reason) => push(handle, 'gap', peer, reason));
    stars.set(handle, entry);
    return handle;
  },

  roster(handle: number, rosterJson: string): void {
    const entry = stars.get(handle);
    if (entry) entry.roster = parseRoster(rosterJson);
  },

  start(handle: number): void {
    const entry = stars.get(handle);
    if (!entry) return void push(handle, 'started', false, 'closed');
    entry.star.start().then(
      (res) => push(handle, 'started', res.success, res.error ?? ''),
      (err) => push(handle, 'started', false, err instanceof Error ? err.message : String(err)),
    );
  },

  /** peer '' sends to the authority (the host). */
  send(handle: number, peer: string, frameJson: string): boolean {
    const entry = stars.get(handle);
    if (!entry) return false;
    const decoded = fromJsonFrame(JSON.parse(frameJson));
    if (!decoded.envelope) return false;
    return peer === '' ? entry.star.sendToAuthority(decoded.envelope) : entry.star.sendToPeer(peer, decoded.envelope);
  },

  connected(handle: number): string {
    return JSON.stringify(stars.get(handle)?.star.connectedPeers() ?? []);
  },

  poll(handle: number, nowMs: number): void {
    const entry = stars.get(handle);
    if (!entry) return;
    entry.now = nowMs;
    entry.at = performance.now();
    entry.star.poll(nowMs);
  },

  close(handle: number): void {
    const entry = stars.get(handle);
    if (!entry) return;
    stars.delete(handle);
    entry.star.close();
  },

  /** The path probe against the signaling's ICE servers; answers as [0, 'probe', id, ok, reason]. */
  probe(id: number, timeoutMs: number): void {
    probeWebRTC(signaling().iceServers, timeoutMs).then(
      (res) => push(0, 'probe', id, res.ok, res.reason),
      (err) => push(0, 'probe', id, false, err instanceof Error ? err.message : String(err)),
    );
  },

  /** Everything queued since the last drain, as JSON, or '' when nothing is. */
  drain(): string {
    if (queue.length === 0) return '';
    const out = JSON.stringify(queue);
    queue = [];
    return out;
  },
};

(globalThis as { CouchGamesUnityStar?: typeof bridge }).CouchGamesUnityStar = bridge;
