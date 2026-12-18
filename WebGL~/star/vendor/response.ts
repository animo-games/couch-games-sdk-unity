/**
 * The platform's answers, made safe to branch on. Both classes accept any
 * value and degrade instead of throwing, because they are the layer between a
 * game and a platform build it may not match: a field of the wrong type reads
 * as the fail-safe value ("did not land", "unavailable"), never as success.
 */
import type { LeaderboardBoard, LeaderboardEntry, LeaderboardMember, LeaderboardPlayer, RawLoadResult, RawResponse, SaveStatus, ScoreEntry } from './types.js';

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

/** A string parsed as JSON (null when empty or unparseable); any other value as it is. */
function parsed(value: unknown): unknown {
  if (typeof value !== 'string') return value;
  if (value.length === 0) return null;
  try {
    return JSON.parse(value) as unknown;
  } catch {
    return null;
  }
}

/** An object, or a JSON string of one; null for anything else. */
function asObject(value: unknown): Record<string, unknown> | null {
  const v = parsed(value);
  return isRecord(v) ? v : null;
}

const asInt = (value: unknown): number | null =>
  typeof value === 'number' && Number.isFinite(value) ? Math.trunc(value) : null;

const isCount = (value: unknown): value is number => typeof value === 'number' && Number.isFinite(value);

/** A score with its place, or null for anything else. */
function asScoreEntry(value: unknown): ScoreEntry | null {
  return isRecord(value) && isCount(value.score) && isCount(value.rank) ? { score: value.score, rank: value.rank } : null;
}

function asMembers(value: unknown): LeaderboardMember[] {
  if (!Array.isArray(value)) return [];
  return value.filter(isRecord).map((m) => ({ name: typeof m.name === 'string' ? m.name : null, guest: m.guest === true, isPlayer: m.isPlayer === true }));
}

/** The lines that have a score and a place; anything else is left out. */
function asEntries(value: unknown): LeaderboardEntry[] {
  if (!Array.isArray(value)) return [];
  return value.flatMap((line) => {
    const entry = asScoreEntry(line);
    return entry ? [{ ...entry, isPlayer: (line as Record<string, unknown>).isPlayer === true, members: asMembers((line as Record<string, unknown>).members) }] : [];
  });
}

function asPlayer(value: unknown): LeaderboardPlayer | null {
  const entry = asScoreEntry(value);
  if (!entry) return null;
  const line = value as Record<string, unknown>;
  return { ...entry, ranked: line.ranked === true, members: asMembers(line.members) };
}

/**
 * One answer from the platform. A payload is either an object (`payload`) or
 * an array (`payloadArray`); `Row` types the array's entries for the calls
 * that answer a list, and `Payload` the object's fields for the calls that
 * document them, every one optional since a failed call has none.
 */
export class CouchResponse<Row = unknown, Payload extends object = Record<string, unknown>> {
  success = false;
  /** Why the call failed. '' on a success, whose message, if it has one, is in `raw.message`. */
  error = '';
  /** An object payload. `{}` when the payload is an array or missing. */
  payload: Payload = {} as Payload;
  /** An array payload, such as `listExperiences()`' rows. `[]` when the payload is an object or missing. */
  payloadArray: Row[] = [];
  metadata: Record<string, unknown> = {};
  /**
   * Saves only: true only when the platform confirmed the save was stored.
   * Branch on this after `saveGame()`, not on `success`: the platform reports
   * a refused write as `success: true, persisted: false` by default.
   */
  persisted = false;
  /** The write was refused because this session never read the save it would replace. */
  conflict = false;
  /** The revision a save produced, or the stored one on a server refusal. Null otherwise. */
  currentRevision: number | null = null;
  /**
   * `listExperiences()` and `gameplayCompleted()`: the player's streak in this
   * game, or null when the answer carries none (a failed call, an older
   * platform). 0 for a guest, a refused completion, or a streak that couldn't
   * be read just then, so 0 is not proof the streak broke.
   */
  streak: number | null = null;
  /** `flushSaves()`: how many saves it sent; 0 when none were waiting. */
  flushed = 0;
  /**
   * `deleteSave()`: true only when the platform deleted the save. Branch on
   * this, not on `success`: a delete that deleted nothing can still succeed.
   */
  deleted = false;
  /** `completeCampaign()`: the campaign was recorded as finished before this call. */
  alreadyCompleted = false;
  /** `requestFullscreen()` and `exitFullscreen()`: whether the game is fullscreen after the call. */
  fullscreen = false;
  /**
   * `submitScore()`: the line of the group that played, after the call: its
   * kept score and its place. Null means nothing was stored: every failure,
   * and the successes that say so in `raw.message` (a `first` board's repeat
   * player, a second player's seat).
   */
  entry: ScoreEntry | null = null;
  /** `submitScore()`: the call changed the line's kept score. */
  improved = false;
  /** `submitScore()`: the line is ranked. False for a line of guests only, whose `entry.rank` is the place it would take. */
  ranked = false;
  /** `getLeaderboard()`: the board's settings. Null on a failed read. */
  board: LeaderboardBoard | null = null;
  /** `getLeaderboard()`: the top lines, then the lines around the player's best, in rank order, no line twice. */
  entries: LeaderboardEntry[] = [];
  /** `getLeaderboard()`: the player's best line; null when they have none in these standings. */
  player: LeaderboardPlayer | null = null;
  /** `getLeaderboard()`: how many lines are ranked. */
  total = 0;
  /** The untouched answer, for fields this SDK doesn't model. */
  raw: RawResponse = {};

  static from<Row = unknown, Payload extends object = Record<string, unknown>>(value: unknown): CouchResponse<Row, Payload> {
    const res = new CouchResponse<Row, Payload>();
    const raw = isRecord(value) ? (value as RawResponse) : {};
    res.raw = raw;
    res.success = raw.success === true;
    res.error = res.success ? '' : String(raw.error ?? raw.message ?? 'Unknown error');
    const payload = parsed(raw.payload);
    if (isRecord(payload)) res.payload = payload as Payload;
    else if (Array.isArray(payload)) res.payloadArray = payload as Row[];
    res.metadata = asObject(raw.metadata) ?? {};
    // Missing or non-boolean means the platform did not confirm a write.
    res.persisted = raw.persisted === true;
    res.conflict = raw.conflict === true;
    res.currentRevision = asInt(raw.currentRevision);
    res.streak = asInt(raw.streak);
    res.flushed = asInt(raw.flushed) ?? 0;
    res.deleted = raw.deleted === true;
    res.alreadyCompleted = raw.alreadyCompleted === true;
    res.fullscreen = raw.fullscreen === true;
    res.entry = asScoreEntry(raw.entry);
    res.improved = raw.improved === true;
    res.ranked = raw.ranked === true;
    res.board = isRecord(raw.board) && typeof raw.board.key === 'string' ? (raw.board as unknown as LeaderboardBoard) : null;
    res.entries = asEntries(raw.entries);
    res.player = asPlayer(raw.player);
    res.total = asInt(raw.total) ?? 0;
    return res;
  }

  static failure(error: string): CouchResponse {
    return CouchResponse.from({ success: false, error });
  }
}

/**
 * What `loadSaveResult()` returns. Only `isNewPlayer()` means it is safe to
 * start fresh; `unavailable` says nothing about whether a save exists.
 */
export class SaveLoadResult {
  status: SaveStatus = 'unavailable';
  message = '';
  payload: Record<string, unknown> = {};
  metadata: Record<string, unknown> = {};
  /** The revision `payload` was read at. Pass it as `expectedRevision` to overwrite deliberately. */
  revision: number | null = null;
  /**
   * True while this player is joined to someone else's session. `payload` is
   * then their own save: a merge base, not the live board (the host owns that).
   */
  hostAuthoritative = false;

  isFound(): boolean {
    return this.status === 'found';
  }
  /** Confirmed by the platform: this player has no save. */
  isNewPlayer(): boolean {
    return this.status === 'not_found';
  }
  isUnavailable(): boolean {
    return this.status === 'unavailable';
  }
  /** `isNewPlayer()`, named for what the answer is for. */
  isSafeToStartFresh(): boolean {
    return this.isNewPlayer();
  }

  static from(value: unknown): SaveLoadResult {
    const res = new SaveLoadResult();
    const raw = isRecord(value) ? (value as RawLoadResult) : {};
    const status = String(raw.status ?? '');
    res.status = status === 'found' || status === 'not_found' || status === 'unavailable' ? status : 'unavailable';
    res.message = raw.message == null ? '' : String(raw.message);
    const payload = asObject(raw.payload);
    if (payload) res.payload = payload;
    // A "found" without a usable payload is the most dangerous answer there is:
    // the platform has already synced this session, so a game that started from
    // nothing would have its next save admitted over the one it failed to read.
    if (res.status === 'found' && !payload) {
      res.status = 'unavailable';
      res.message = 'The platform reported a save but its payload could not be read';
    }
    res.metadata = asObject(raw.metadata) ?? {};
    res.revision = res.status === 'found' ? asInt(raw.revision) : null;
    res.hostAuthoritative = raw.hostAuthoritative === true;
    return res;
  }

  static unavailable(message: string, hostAuthoritative = false): SaveLoadResult {
    return SaveLoadResult.from({ status: 'unavailable', message, hostAuthoritative });
  }
}
