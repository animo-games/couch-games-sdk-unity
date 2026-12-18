/**
 * Preflight: can this browser open a WebRTC peer connection and reach the ICE
 * (STUN/TURN) servers? A port of the Godot SDK's CouchWebRTCProbe
 * (webrtc/webrtc_probe.gd). It opens a throwaway connection with one data
 * channel, makes an offer and watches which candidate types gather before a
 * deadline: `host` (the connection works), `srflx` (STUN answered: UDP gets
 * out), `relay` (a TURN allocation succeeded). A pass means "not obviously
 * blocked", not "will connect".
 *
 * The routed session runs it once at start: a guest that fails it reports so
 * to the host, which puts it on the lobby tunnel (or refuses it under
 * `requireDatagram`).
 */
import type { RTCIceServerLike } from '../types.js';
import type { PeerConnectionFactory } from './star-transport.js';

export const PROBE_TIMEOUT_MS = 5000;
/** No WebRTC here, or a connection that couldn't make an offer before the deadline. */
export const PROBE_UNAVAILABLE = 'webrtc-unavailable';
/** Not a single candidate gathered. */
export const PROBE_NO_CANDIDATES = 'no-candidates';
/** ICE servers were configured and neither a srflx nor a relay candidate appeared. */
export const PROBE_NO_ROUTE = 'no-route';

export interface ProbeResult {
  ok: boolean;
  reason: string;
  host: boolean;
  srflx: boolean;
  relay: boolean;
  servers: number;
  elapsedMs: number;
}

/** The token after " typ " in a candidate line, or ''. */
export function candidateType(candidate: string): string {
  return /\styp\s+([A-Za-z]+)/.exec(candidate)?.[1] ?? '';
}

/** The verdict for what gathered. srflx without relay passes: a direct path may still form. */
export function classifyProbe(serversConfigured: boolean, seen: { host?: boolean; srflx?: boolean; relay?: boolean }): string {
  if (!seen.host && !seen.srflx && !seen.relay) return PROBE_NO_CANDIDATES;
  if (serversConfigured && !seen.srflx && !seen.relay) return PROBE_NO_ROUTE;
  return '';
}

/** A short sentence for the player; '' for a pass. */
export function describeProbe(reason: string): string {
  switch (reason) {
    case PROBE_UNAVAILABLE:
      return "Your browser has real-time connections (WebRTC) turned off, so you can't join this game. Try another browser or turn off extensions that block WebRTC.";
    case PROBE_NO_ROUTE:
      return 'Your network is blocking the connection to the game. Try a different network, such as mobile data instead of a work or school network.';
    case PROBE_NO_CANDIDATES:
      return "Your device couldn't set up a real-time connection to the game. Try a different network or browser.";
    default:
      return '';
  }
}

/** Whether any server lists a turn: or turns: URL. */
export function hasTurn(servers: RTCIceServerLike[]): boolean {
  return servers.some((s) => {
    const urls = (s as { urls?: string | string[] }).urls;
    return (Array.isArray(urls) ? urls : [urls]).some((u) => /^turns?:/i.test(String(u ?? '').trim()));
  });
}

/** Runs the probe. Never throws. */
export async function probeWebRTC(servers: RTCIceServerLike[], timeoutMs = PROBE_TIMEOUT_MS, factory?: PeerConnectionFactory): Promise<ProbeResult> {
  const started = Date.now();
  const seen = { host: false, srflx: false, relay: false, any: false };
  const result = (reason: string): ProbeResult => ({ ok: reason === '', reason, host: seen.host, srflx: seen.srflx, relay: seen.relay, servers: servers.length, elapsedMs: Date.now() - started });
  const make = factory ?? (typeof RTCPeerConnection === 'function' ? (c: RTCConfiguration) => new RTCPeerConnection(c) : null);
  if (!make) return result(PROBE_UNAVAILABLE);
  let pc: RTCPeerConnection;
  try {
    pc = make({ iceServers: servers as RTCIceServer[] });
    pc.createDataChannel('probe', { negotiated: true, id: 0 });
  } catch {
    return result(PROBE_UNAVAILABLE);
  }
  const turn = hasTurn(servers);
  let done: () => void = () => {};
  const finished = new Promise<void>((resolve) => (done = resolve));
  pc.onicecandidate = (ev) => {
    if (!ev.candidate) return done(); // gathering complete
    seen.any = true;
    let t = candidateType(ev.candidate.candidate);
    if (t === 'prflx') t = 'srflx';
    if (t === 'host' || t === 'srflx' || t === 'relay') seen[t] = true;
    if (servers.length > 0 && seen.relay) done();
    else if (servers.length > 0 && !turn && seen.srflx) done();
    else if (servers.length === 0 && seen.any) done();
  };
  let offered = false;
  const timer = setTimeout(() => done(), Math.max(0, timeoutMs));
  try {
    const offer = await Promise.race([pc.createOffer(), finished.then(() => null)]);
    if (offer) {
      await pc.setLocalDescription(offer);
      offered = true;
      await finished;
    }
  } catch {
    /* reported below */
  } finally {
    clearTimeout(timer);
    pc.onicecandidate = null;
    pc.close();
  }
  return result(offered ? classifyProbe(servers.length > 0, seen) : PROBE_UNAVAILABLE);
}
