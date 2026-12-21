import { useCallback, useEffect, useReducer } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';
import { newRequestId } from './libraryRelink';

// The cut draft of a video (the host: Classes/Editing/EditDraft.cs). The interface names the media by its id and the segments are
// in seconds; nothing here names a file or a folder.
//
//   EditDraftGet {requestId, mediaId}                                  -> EditDraft {requestId, mediaId, ok, code?, draft?}
//   EditDraftSave {requestId, mediaId, baseRevision?, mode?, segments} -> EditDraftSaved {requestId, mediaId, ok, code?, applied, draft?}
//
// draft is {revision, segments:[{start, end}]}; it is absent when the host holds none. The state lives here, not in a component:
// the Player may be closed with a save in flight, and the answer is still applied (and a reopened Player sees it).
//
// What keeps a local change from being lost: a save is one at a time per video and carries the revision it read; an edit made
// while one is in flight waits for it; an answer that is not of the request in hand is ignored; a conflict never overwrites on
// its own (the user keeps theirs or takes the host's); a failure keeps the change and the save is tried again on the next edit
// or when the user asks. A reference (external) is never sent to the host: its draft stays in this browser, by media id.

export interface DraftSegment {
  start: number;
  end: number;
}

export type DraftLoadStatus = 'loading' | 'ready' | 'failed';
export type DraftSaveState = 'idle' | 'pending' | 'saving' | 'failed' | 'conflict';

export const SAVE_DEBOUNCE_MS = 600;
export const REQUEST_TIMEOUT_MS = 15_000;
export const LOCAL_KEY = 'editDraftLocal';
const EPSILON = 1e-6;

interface Inflight {
  requestId: string;
  kind: 'save' | 'migrate';
  segments: DraftSegment[];
  timedOut: boolean;
}

interface Entry {
  mediaId: string;
  // 'local': a reference, kept in this browser
  mode: 'host' | 'local';
  status: DraftLoadStatus;
  loadCode: string | null;
  loadRequestId: string | null;
  // the host holds a draft (even an empty one)
  exists: boolean;
  revision: number;
  // what the host holds, as far as is known, and what the user has now
  synced: DraftSegment[];
  segments: DraftSegment[];
  // bumps when the segments were replaced from outside the user's edits (a load, the host's side taken): the page shows them again
  generation: number;
  saveState: DraftSaveState;
  saveCode: string | null;
  inflight: Inflight | null;
  // the draft the host holds when it differs from the user's changes
  conflict: DraftSegment[] | null;
  // an old local draft being moved to the host
  legacy: { key: string; segments: DraftSegment[] } | null;
  legacyTried: boolean;
  // the host is being asked whether the old draft's name is this video's alone
  legacyCheck: { requestId: string; key: string; clips: { start: number; duration: number }[]; duration: number } | null;
}

const entries = new Map<string, Entry>();
const subscribers = new Set<(...args: any[]) => void>();
const debounce = new Map<string, ReturnType<typeof setTimeout>>();
const timeouts = new Map<string, ReturnType<typeof setTimeout>>();
let listening = false;
let generations = 0;

function emit() {
  subscribers.forEach((s) => (s as () => void)());
}

export function sameSegments(a: DraftSegment[], b: DraftSegment[]): boolean {
  return a.length === b.length && a.every((s, i) => Math.abs(s.start - b[i].start) < EPSILON && Math.abs(s.end - b[i].end) < EPSILON);
}

const clone = (segments: DraftSegment[]) => segments.map((s) => ({ start: s.start, end: s.end }));

function parseSegments(raw: unknown): DraftSegment[] | null {
  if (!Array.isArray(raw)) return null;
  const out: DraftSegment[] = [];
  for (const s of raw) {
    if (!s || typeof s.start !== 'number' || typeof s.end !== 'number' || !isFinite(s.start) || !isFinite(s.end)) return null;
    out.push({ start: s.start, end: s.end });
  }
  return out;
}

function parseDraft(raw: any): { revision: number; segments: DraftSegment[] } | null {
  const segments = parseSegments(raw?.segments);
  const revision = raw?.revision;
  if (!segments || typeof revision !== 'number' || !isFinite(revision) || revision < 0) return null;
  return { revision, segments };
}

function parse(data: any): any {
  if (typeof data?.data !== 'string') return null;
  try {
    const body = JSON.parse(data.data);
    return body && typeof body === 'object' ? body : null;
  } catch {
    return null;
  }
}

// ---- the old draft, in the browser ----

// the segments of a video, by its media id (the drafts of references, which the host does not take)
function readLocal(mediaId: string): DraftSegment[] | null {
  try {
    const all = JSON.parse(localStorage.getItem(LOCAL_KEY) || '{}');
    return parseSegments(all?.[mediaId]?.segments);
  } catch {
    return null;
  }
}

function writeLocal(mediaId: string, segments: DraftSegment[]): boolean {
  try {
    let all: any = {};
    try {
      all = JSON.parse(localStorage.getItem(LOCAL_KEY) || '{}') ?? {};
    } catch {
      all = {};
    }
    all[mediaId] = { version: 1, segments };
    localStorage.setItem(LOCAL_KEY, JSON.stringify(all));
    return true;
  } catch {
    return false;
  }
}

// The old drafts: videoMetadata["/<file name>"].clips, in percentages of the duration. null when there is none, or it is not
// something that can be told apart from a draft; [] when it holds no clips.
export function readLegacyClips(key: string): { start: number; duration: number }[] | null {
  try {
    const clips = JSON.parse(localStorage.getItem('videoMetadata') || '{}')?.[key]?.clips;
    if (!Array.isArray(clips)) return null;
    for (const c of clips) if (!c || typeof c.start !== 'number' || typeof c.duration !== 'number') return null;
    return clips;
  } catch {
    return null;
  }
}

export function clearLegacy(key: string) {
  try {
    const all = JSON.parse(localStorage.getItem('videoMetadata') || '{}');
    if (all && typeof all === 'object' && key in all) {
      delete all[key];
      localStorage.setItem('videoMetadata', JSON.stringify(all));
    }
  } catch {
    // nothing readable: nothing to clear
  }
}

// ---- the messages ----

function ensureListening() {
  if (listening) return;
  listening = true;
  addEventListener('message', handler);
  window.addEventListener('pagehide', flushAll);
}

function flushAll() {
  entries.forEach((e) => flush(e.mediaId));
}

function clearTimer(map: Map<string, ReturnType<typeof setTimeout>>, key: string) {
  const timer = map.get(key);
  if (timer) clearTimeout(timer);
  map.delete(key);
}

function dirty(e: Entry) {
  return !sameSegments(e.segments, e.synced);
}

function sendGet(e: Entry) {
  ensureListening();
  const requestId = newRequestId();
  e.status = 'loading';
  e.loadCode = null;
  e.loadRequestId = requestId;
  clearTimer(timeouts, `get:${e.mediaId}`);
  timeouts.set(
    `get:${e.mediaId}`,
    setTimeout(() => {
      timeouts.delete(`get:${e.mediaId}`);
      // the answer may still come: the id stays, and it is taken if it does
      if (e.loadRequestId === requestId && e.status === 'loading') {
        e.status = 'failed';
        e.loadCode = 'no_answer';
        emit();
      }
    }, REQUEST_TIMEOUT_MS),
  );
  postMessage('EditDraftGet', { requestId, mediaId: e.mediaId });
}

function schedule(e: Entry) {
  clearTimer(debounce, e.mediaId);
  debounce.set(
    e.mediaId,
    setTimeout(() => {
      debounce.delete(e.mediaId);
      send(e);
    }, SAVE_DEBOUNCE_MS),
  );
}

function send(e: Entry) {
  if (e.mode !== 'host' || e.status !== 'ready' || e.conflict) return;
  if (e.inflight && !e.inflight.timedOut) return; // its answer sends what is left
  if (!dirty(e)) {
    if (e.saveState !== 'saving') e.saveState = 'idle';
    e.saveCode = null;
    emit();
    return;
  }
  ensureListening();
  const requestId = newRequestId();
  const segments = clone(e.segments);
  const migrate = !!e.legacy && !e.exists && sameSegments(segments, e.legacy.segments);
  e.inflight = { requestId, kind: migrate ? 'migrate' : 'save', segments, timedOut: false };
  e.saveState = 'saving';
  e.saveCode = null;
  clearTimer(timeouts, `save:${e.mediaId}`);
  timeouts.set(
    `save:${e.mediaId}`,
    setTimeout(() => {
      timeouts.delete(`save:${e.mediaId}`);
      if (e.inflight?.requestId !== requestId) return;
      // the change is kept; if the host did apply it, the retry meets a conflict with the same segments and that is no loss
      e.inflight.timedOut = true;
      e.saveState = 'failed';
      e.saveCode = 'no_answer';
      emit();
    }, REQUEST_TIMEOUT_MS),
  );
  emit();
  postMessage(
    'EditDraftSave',
    migrate
      ? { requestId, mediaId: e.mediaId, mode: 'ifAbsent', segments }
      : { requestId, mediaId: e.mediaId, baseRevision: e.revision, segments },
  );
}

// the host's draft against what the user has: taken when the user has changed nothing, a conflict when they differ
function reconcile(e: Entry, host: { revision: number; segments: DraftSegment[] }) {
  e.exists = true;
  e.revision = host.revision;
  e.synced = clone(host.segments);
  if (!dirty(e)) {
    e.conflict = null;
    e.saveState = 'idle';
  } else {
    e.conflict = clone(host.segments);
    e.saveState = 'conflict';
  }
}

function adopt(e: Entry, segments: DraftSegment[]) {
  e.segments = clone(segments);
  e.synced = clone(segments);
  e.generation = ++generations;
}

function entryFor(body: any, matches: (e: Entry) => boolean): Entry | undefined {
  if (typeof body.requestId !== 'string') return undefined;
  const e = typeof body.mediaId === 'string' ? entries.get(body.mediaId) : undefined;
  // the media id is cut by the host at 64: the request is what ties the answer, so look for it by that too
  return e && matches(e) ? e : [...entries.values()].find(matches);
}

function handleDraft(body: any) {
  const e = entryFor(body, (x) => x.loadRequestId === body.requestId);
  if (!e) return; // late: of a request that was replaced
  clearTimer(timeouts, `get:${e.mediaId}`);
  e.loadRequestId = null;
  if (body.ok !== true) {
    e.status = 'failed';
    e.loadCode = typeof body.code === 'string' ? body.code : 'unexpected';
    emit();
    return;
  }
  const host = body.draft == null ? { revision: 0, segments: [] } : parseDraft(body.draft);
  if (!host) {
    e.status = 'failed';
    e.loadCode = 'unexpected';
    emit();
    return;
  }
  e.status = 'ready';
  e.loadCode = null;
  e.exists = body.draft != null;
  e.revision = host.revision;
  if (!dirty(e)) {
    // nothing of the user's to keep
    adopt(e, host.segments);
  } else if (body.draft == null) {
    // changes made while the draft could not be read, and the host holds none: nothing to choose between
    e.synced = [];
    schedule(e);
  } else if (sameSegments(e.segments, host.segments)) {
    e.synced = clone(host.segments);
    e.saveState = 'idle';
  } else {
    // changes made while the draft could not be read: the user chooses
    e.synced = clone(host.segments);
    e.conflict = clone(host.segments);
    e.saveState = 'conflict';
  }
  emit();
}

function handleSaved(body: any) {
  const e = entryFor(body, (x) => x.inflight?.requestId === body.requestId);
  if (!e || !e.inflight) return;
  const flight = e.inflight;
  clearTimer(timeouts, `save:${e.mediaId}`);
  e.inflight = null;
  const host = body.draft == null ? null : parseDraft(body.draft);

  if (body.ok === true) {
    if (!host) {
      // an answer that says ok without the draft: what was sent is taken as held, the revision is read again on the next save
      e.saveState = 'failed';
      e.saveCode = 'unexpected';
    } else if (flight.kind === 'migrate' && body.applied !== true) {
      // the host already had a draft: it is never overwritten, and it is the one the old local one gives way to
      if (e.legacy) clearLegacy(e.legacy.key);
      e.legacy = null;
      if (sameSegments(e.segments, flight.segments)) adopt(e, host.segments);
      reconcile(e, host);
    } else {
      if (e.legacy) clearLegacy(e.legacy.key);
      e.legacy = null;
      e.exists = true;
      e.revision = host.revision;
      e.synced = clone(host.segments);
      e.saveState = dirty(e) ? 'pending' : 'idle';
      e.saveCode = null;
    }
    emit();
    // edited while it was in the host's hands
    if (dirty(e) && !e.conflict && e.saveState !== 'failed') send(e);
    return;
  }

  if (body.code === 'revision_conflict' && host) {
    reconcile(e, host);
    // the host holds a draft: the old local one is not needed to move it any more
    if (e.legacy) clearLegacy(e.legacy.key);
    e.legacy = null;
    emit();
    return;
  }
  e.saveState = 'failed';
  e.saveCode = typeof body.code === 'string' ? body.code : 'unexpected';
  emit();
}

function handler(event: Event) {
  const data = (event as Webview2Event).data;
  const name = data?.message;
  if (name !== 'EditDraft' && name !== 'EditDraftSaved' && name !== 'EditDraftLegacy') return;
  const body = parse(data);
  if (!body) return;
  if (name === 'EditDraft') handleDraft(body);
  else if (name === 'EditDraftLegacy') handleLegacyCheck(body);
  else handleSaved(body);
}

// ---- what the page does ----

function open(mediaId: string, external: boolean) {
  const mode = external ? 'local' : 'host';
  const held = entries.get(mediaId);
  // what has not reached the host is not thrown away by coming back to the video
  if (held && held.mode === mode && (mode === 'local' || dirty(held) || held.inflight || held.conflict || held.status === 'loading')) {
    held.generation = ++generations;
    if (held.status === 'failed') sendGet(held);
    else flush(mediaId);
    emit();
    return;
  }
  const e: Entry = {
    mediaId, mode, status: 'loading', loadCode: null, loadRequestId: null, exists: false, revision: 0, synced: [], segments: [],
    generation: ++generations, saveState: 'idle', saveCode: null, inflight: null, conflict: null, legacy: null, legacyTried: false, legacyCheck: null,
  };
  entries.set(mediaId, e);
  if (mode === 'local') {
    const stored = readLocal(mediaId);
    e.status = 'ready';
    e.exists = stored != null;
    e.segments = clone(stored ?? []);
    e.synced = clone(stored ?? []);
  } else {
    sendGet(e);
  }
  emit();
}

function edit(mediaId: string, segments: DraftSegment[]) {
  const e = entries.get(mediaId);
  if (!e || sameSegments(e.segments, segments)) return;
  e.segments = clone(segments);
  if (e.mode === 'local') {
    // the browser's own storage: no messages to hold back
    e.saveState = writeLocal(mediaId, e.segments) ? 'idle' : 'failed';
    e.saveCode = e.saveState === 'failed' ? 'local_write_failed' : null;
    if (e.saveState === 'idle') {
      e.synced = clone(e.segments);
      e.exists = true;
    }
  } else if (!e.conflict) {
    e.saveState = e.inflight && !e.inflight.timedOut ? 'saving' : 'pending';
    if (e.status === 'ready') schedule(e);
  }
  emit();
}

function flush(mediaId: string) {
  const e = entries.get(mediaId);
  if (!e) return;
  clearTimer(debounce, mediaId);
  send(e);
}

// The old local draft of a video the host holds no draft of: it is sent once (ifAbsent, so a draft of the host is never
// overwritten) and the old entry is cleared only when the host has answered ok. `clips` are percentages of the duration.
//
// The old drafts are by file name, and the lists the page has hold only part of the library (a game, a page, a filter), so the
// page cannot tell that the name is this video's alone. The host can, against its whole index (references, offline and missing
// media included): nothing is applied, and nothing of the old entry is cleared, until it has said so. If it says no, fails or
// does not answer, the old entry stays where it is, untouched.
export const LEGACY_NAME_MAX = 255;

function offerLegacy(mediaId: string, key: string, clips: { start: number; duration: number }[], duration: number) {
  const e = entries.get(mediaId);
  if (!e || e.status !== 'ready' || e.legacyTried || e.legacyCheck || !isFinite(duration) || duration <= 0) return;
  if (e.mode === 'host' && (e.inflight || e.conflict)) return;
  const name = key.startsWith('/') ? key.slice(1) : '';
  if (!name || name.length > LEGACY_NAME_MAX || /[\\/\u0000-\u001f]/.test(name)) return;
  e.legacyTried = true;
  ensureListening();
  const requestId = newRequestId();
  e.legacyCheck = { requestId, key, clips, duration };
  clearTimer(timeouts, `legacy:${mediaId}`);
  timeouts.set(
    `legacy:${mediaId}`,
    setTimeout(() => {
      timeouts.delete(`legacy:${mediaId}`);
      // no answer: nothing was moved; the old entry stays and it is asked again the next time the video is opened
      if (e.legacyCheck?.requestId === requestId) {
        e.legacyCheck = null;
        e.legacyTried = false;
      }
    }, REQUEST_TIMEOUT_MS),
  );
  postMessage('EditDraftLegacyCheck', { requestId, mediaId, legacyName: name });
}

function handleLegacyCheck(body: any) {
  const e = entryFor(body, (x) => x.legacyCheck?.requestId === body.requestId);
  if (!e || !e.legacyCheck) return;
  const check = e.legacyCheck;
  e.legacyCheck = null;
  clearTimer(timeouts, `legacy:${e.mediaId}`);
  if (body.ok !== true) {
    // a failure of the host (not an answer about the name) may pass: it is asked again on the next opening
    if (body.code === 'unexpected') e.legacyTried = false;
    return;
  }
  if (body.unique !== true) return; // ambiguous: the old entry is kept as it is, and nothing is moved
  applyLegacy(e, check.key, check.clips, check.duration);
}

function applyLegacy(e: Entry, key: string, clips: { start: number; duration: number }[], duration: number) {
  const mediaId = e.mediaId;
  // what the page does meanwhile is not undone by an answer that comes late
  if (entries.get(mediaId) !== e || e.status !== 'ready') return;
  if (e.mode === 'host' && (e.inflight || e.conflict)) return;
  const segments: DraftSegment[] = [];
  for (const c of clips) {
    const start = Math.max(0, (c.start / 100) * duration);
    const end = Math.min(duration, ((c.start + c.duration) / 100) * duration);
    if (isFinite(start) && isFinite(end) && end > start) segments.push({ start, end });
  }
  // a draft of the host (even an empty one) is never overwritten, and it is the confirmation that the old one is not needed
  if (e.exists) {
    clearLegacy(key);
    return;
  }
  if (clips.length === 0) {
    clearLegacy(key);
    return;
  }
  // clips that are not a valid cut stay where they are
  if (segments.length === 0 || dirty(e)) return;
  if (e.mode === 'local') {
    if (writeLocal(mediaId, segments)) {
      clearLegacy(key);
      adopt(e, segments);
      e.exists = true;
      emit();
    }
    return;
  }
  e.legacy = { key, segments: clone(segments) };
  e.segments = clone(segments);
  e.generation = ++generations;
  send(e);
}

function keepMine(mediaId: string) {
  const e = entries.get(mediaId);
  if (!e || !e.conflict) return;
  e.conflict = null;
  e.saveState = 'pending';
  flush(mediaId);
}

function useHost(mediaId: string) {
  const e = entries.get(mediaId);
  if (!e || !e.conflict) return;
  const host = e.conflict;
  e.conflict = null;
  adopt(e, host);
  e.saveState = 'idle';
  e.saveCode = null;
  emit();
}

function retry(mediaId: string) {
  const e = entries.get(mediaId);
  if (!e) return;
  if (e.status === 'failed') {
    sendGet(e);
    emit();
    return;
  }
  if (e.inflight?.timedOut) e.inflight = null;
  flush(mediaId);
}

// for the tests: back to the state of a page just opened
export function resetDraftsForTests() {
  if (listening) {
    removeEventListener('message', handler);
    window.removeEventListener('pagehide', flushAll);
  }
  listening = false;
  debounce.forEach((t) => clearTimeout(t));
  debounce.clear();
  timeouts.forEach((t) => clearTimeout(t));
  timeouts.clear();
  entries.clear();
  emit();
}

const EMPTY = {
  status: 'loading' as DraftLoadStatus,
  loadCode: null as string | null,
  generation: 0,
  segments: [] as DraftSegment[],
  saveState: 'idle' as DraftSaveState,
  saveCode: null as string | null,
  conflict: null as DraftSegment[] | null,
  external: false,
};

// The draft of a video: what is shown, how the save is going, and what edits, keeps and retries it. A reference is kept in this
// browser. Leaving the page sends what is waiting.
export function useEditDraft(mediaId: string | undefined, external: boolean) {
  const [, rerender] = useReducer((n: number) => n + 1, 0);
  useEffect(() => {
    subscribers.add(rerender);
    rerender();
    return () => void subscribers.delete(rerender);
  }, []);
  useEffect(() => {
    if (!mediaId) return;
    ensureListening();
    open(mediaId, external);
    return () => flush(mediaId);
  }, [mediaId, external]);

  const e = mediaId ? entries.get(mediaId) : undefined;
  const view = e
    ? {
        status: e.status, loadCode: e.loadCode, generation: e.generation, segments: e.segments, saveState: e.saveState,
        saveCode: e.saveCode, conflict: e.conflict, external: e.mode === 'local',
      }
    : EMPTY;

  const editSegments = useCallback((segments: DraftSegment[]) => mediaId && edit(mediaId, segments), [mediaId]);
  const flushNow = useCallback(() => mediaId && flush(mediaId), [mediaId]);
  const offer = useCallback(
    (key: string, clips: { start: number; duration: number }[], duration: number) => mediaId && offerLegacy(mediaId, key, clips, duration),
    [mediaId],
  );
  const doRetry = useCallback(() => mediaId && retry(mediaId), [mediaId]);
  const doKeepMine = useCallback(() => mediaId && keepMine(mediaId), [mediaId]);
  const doUseHost = useCallback(() => mediaId && useHost(mediaId), [mediaId]);
  return { ...view, edit: editSegments, flush: flushNow, offerLegacy: offer, retry: doRetry, keepMine: doKeepMine, useHost: doUseHost };
}
