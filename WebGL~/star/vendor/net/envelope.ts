/**
 * The session's wire envelope and its per-sender receive tracker. A port of
 * the Godot SDK's CouchEnvelope (netcode/envelope.gd), the reference, with
 * the same rejection taxonomy so the shared transport corpus
 * (couch-netcode-fixtures `transport/`) runs unchanged.
 *
 *   { v: 1, epoch, kind, seq, body }
 *
 * - `epoch` is the host-minted session generation (0 = unknown, a guest's
 *   first hello only).
 * - `seq` counts per (sender, kind) from 1. A sender's outgoing counters are
 *   never reset when it adopts a new epoch (see envelope.gd for why).
 * - Sender identity is never in the envelope: the transport stamps it.
 *
 * On the lobby tunnel the body travels as base64 of its JSON, so the header
 * stays readable and is validated before the body is decoded. Godot's codec
 * base64s `var_to_bytes` instead; each engine's games talk only to their own
 * engine, so the wire inside the body is each SDK's own.
 */
import type { Json } from '../types.js';

export const PROTOCOL_VERSION = 1;
export const UNKNOWN_EPOCH = 0;
/** 2^53-1: every backend round-trips through JSON, so a larger integer would not survive. */
export const MAX_SAFE_INT = Number.MAX_SAFE_INTEGER;
/** The most characters an encoded body may have, checked before decoding. */
export const MAX_FRAME_BODY_CHARS = 262144;

export const KIND = {
  hello: 'hello',
  intent: 'intent',
  input: 'input',
  snapshot: 'snapshot',
  resyncRequest: 'resync-request',
  resyncResponse: 'resync-response',
  state: 'state',
  stateAck: 'state-ack',
} as const;
export type Kind = (typeof KIND)[keyof typeof KIND];

export const KINDS: readonly string[] = Object.values(KIND);
/** Reserved kinds (resync-request/-response) are accepted vocabulary, ignored. */
const IMPLEMENTED: readonly string[] = [KIND.hello, KIND.intent, KIND.input, KIND.snapshot, KIND.state, KIND.stateAck];
/** A gap in these is ignorable: the next message of the kind supersedes the lost one. */
const LATEST_WINS: readonly string[] = [KIND.input, KIND.snapshot];
/** A gap in these is ignorable: the sender resends until confirmed. */
const REPLAYED: readonly string[] = [KIND.state, KIND.stateAck];

export type Body = { [key: string]: Json };

export interface Envelope {
  v: number;
  epoch: number;
  kind: string;
  seq: number;
  body: Body;
}

/** A frame as the lobby tunnel carries it: the body is a base64 string. */
export interface JsonFrame {
  v: number;
  epoch: number;
  kind: string;
  seq: number;
  body: string;
}

export function makeEnvelope(kind: string, epoch: number, seq: number, body: Body): Envelope {
  return { v: PROTOCOL_VERSION, epoch, kind, seq, body };
}

export const isImplemented = (kind: string) => IMPLEMENTED.includes(kind);
export const gapIsIgnorable = (kind: string) => LATEST_WINS.includes(kind) || REPLAYED.includes(kind);

const isNumber = (value: unknown): value is number => typeof value === 'number' && Number.isFinite(value);
const isObject = (value: unknown): value is Body => value !== null && typeof value === 'object' && !Array.isArray(value);

function toBase64(text: string): string {
  const bytes = new TextEncoder().encode(text);
  let binary = '';
  for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(binary);
}

const BASE64 = /^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$/;

function fromBase64(text: string): string | null {
  if (!BASE64.test(text)) return null;
  try {
    const binary = atob(text);
    const bytes = Uint8Array.from(binary, (c) => c.charCodeAt(0));
    return new TextDecoder('utf-8', { fatal: true }).decode(bytes);
  } catch {
    return null;
  }
}

/** Frames an envelope for the JSON-only lobby tunnel. Extra keys never reach the wire. */
export function toJsonFrame(envelope: Envelope): JsonFrame {
  return { v: envelope.v ?? PROTOCOL_VERSION, epoch: envelope.epoch ?? UNKNOWN_EPOCH, kind: envelope.kind ?? '', seq: envelope.seq ?? 0, body: toBase64(JSON.stringify(envelope.body ?? {})) };
}

export type Decoded = { envelope: Envelope; error: '' } | { envelope: null; error: string };

/**
 * Decodes and validates a frame off the lobby tunnel. Rejects, in order:
 * not-a-dictionary, bad-version, unknown-kind, bad-epoch, bad-seq, bad-body
 * (not a string), oversized-body, undecodable-body, bad-body (not an object).
 * Unknown extra top-level keys are ignored.
 */
export function fromJsonFrame(frame: unknown): Decoded {
  const fail = (error: string): Decoded => ({ envelope: null, error });
  if (!isObject(frame)) return fail('not-a-dictionary');
  const f = frame as Record<string, unknown>;
  if (!isNumber(f.v) || Math.trunc(f.v) !== PROTOCOL_VERSION) return fail('bad-version');
  if (typeof f.kind !== 'string' || !KINDS.includes(f.kind)) return fail('unknown-kind');
  if (!isNumber(f.epoch)) return fail('bad-epoch');
  const epoch = Math.trunc(f.epoch);
  if (epoch < 0 || epoch > MAX_SAFE_INT) return fail('bad-epoch');
  if (!isNumber(f.seq)) return fail('bad-seq');
  const seq = Math.trunc(f.seq);
  if (seq < 1 || seq > MAX_SAFE_INT) return fail('bad-seq');
  if (typeof f.body !== 'string') return fail('bad-body');
  if (f.body.length > MAX_FRAME_BODY_CHARS) return fail('oversized-body');
  const text = fromBase64(f.body);
  if (text === null) return fail('undecodable-body');
  let body: unknown;
  try {
    body = JSON.parse(text);
  } catch {
    return fail('bad-body');
  }
  if (!isObject(body)) return fail('bad-body');
  return { envelope: makeEnvelope(f.kind, epoch, seq, body), error: '' };
}

export interface Observed {
  accept: boolean;
  reset: boolean;
  duplicate: boolean;
  gap: number;
  reason: string;
}

/** One per remote sender: its epoch and per-kind sequence counters. */
export class ReceiveTracker {
  epoch = UNKNOWN_EPOCH;
  private lastSeq = new Map<string, number>();
  private rebased = false;

  reset(epoch: number): void {
    this.epoch = epoch;
    this.lastSeq.clear();
    this.rebased = false;
  }

  /** Like reset(), but the first frame of each kind sets its high-water mark with gap 0: the sender may be a new process. */
  rebase(epoch: number): void {
    this.epoch = epoch;
    this.lastSeq.clear();
    this.rebased = true;
  }

  /**
   * Classifies one envelope. `adoptNewEpoch` is the role policy: a guest
   * adopts any epoch different from the tracked one (resetting every
   * counter); a host rejects a mismatch.
   */
  observe(envelope: Envelope, adoptNewEpoch: boolean): Observed {
    const { epoch, kind, seq } = envelope;
    if (epoch !== this.epoch) {
      if (!adoptNewEpoch) return { accept: false, reset: false, duplicate: false, gap: 0, reason: 'epoch-mismatch' };
      this.reset(epoch);
      // This frame's seq is the new epoch's high-water mark, so a replay of it is a duplicate.
      this.lastSeq.set(kind, seq);
      return { accept: true, reset: true, duplicate: false, gap: 0, reason: '' };
    }
    if (this.rebased && !this.lastSeq.has(kind)) {
      this.lastSeq.set(kind, seq);
      return { accept: true, reset: false, duplicate: false, gap: 0, reason: '' };
    }
    const last = this.lastSeq.get(kind) ?? 0;
    if (seq <= last) return { accept: false, reset: false, duplicate: true, gap: 0, reason: 'duplicate' };
    this.lastSeq.set(kind, seq);
    return { accept: true, reset: false, duplicate: false, gap: seq - last - 1, reason: '' };
  }
}
