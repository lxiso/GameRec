import { useCallback, useEffect, useRef, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';

// what the host (Classes/Library/WatchCoordinator.cs, WatchScheduler.cs) says of the watched folders

export type GameFrom = 'parentFolder' | 'fixed' | 'unassigned';

export interface WatchScanCounts {
  unchanged: number;
  new: number;
  changed: number;
  restored: number;
  markedMissing: number;
  uncertain: number;
  known: number;
  incomplete: boolean;
}

export interface WatchedRoot {
  id: string;
  // watched: a folder the user chose and that is monitored. unwatched: one that is kept in the list but not monitored (watch off: it only
  // says whether its videos are there, and nothing is added from it). reference: a folder that only holds imported items (not listed)
  kind: 'watched' | 'unwatched' | 'reference';
  label?: string | null;
  path?: string | null;
  state: 'online' | 'offline' | 'disabled' | 'scanning' | 'rejected' | 'unwatched';
  enabled: boolean;
  recursive: boolean;
  gameFrom: GameFrom;
  fixedGame?: string | null;
  stableSeconds: number;
  watcher?: 'active' | 'unavailable' | 'off';
  watcherNote?: string | null;
  rejection?: string | null;
  detail?: string | null;
  lastScanUtc?: string | null;
  nextScanUtc?: string | null;
  lastScanComplete?: boolean;
  scanQueued?: boolean;
  scans?: number;
  lastError?: string | null;
  items: number;
  missing: number;
  // of items: the ones imported by reference, which are the only ones "stop and forget" takes out of the library
  references?: number;
  scan?: WatchScanCounts | null;
}

export interface RootRequest {
  op: 'upsert' | 'remove' | 'rescan';
  // the id the page sent with the request, echoed by the host: only the answer that carries it settles the request
  requestId?: string | null;
  ok: boolean;
  id?: string | null;
  code?: string | null;
  detail?: string | null;
  conflictRootId?: string | null;
  promoted?: boolean;
  offline?: boolean;
  // a removal that also asked for the videos of the folder to leave the library: how many left, how many stayed because they are not
  // references and how many could not leave; forgetCode says why nothing was done
  forgotten?: number | null;
  forgetKept?: number | null;
  forgetFailed?: number | null;
  forgetCode?: string | null;
}

export interface RootsState {
  running: boolean;
  functional: boolean;
  // waiting for a recording to end
  paused: boolean;
  intervalMinutes: number;
  waiting: number;
  ready: number;
  imported: number;
  relinked: number;
  touched: number;
  duplicates: number;
  gaveUp: number;
  referenceRootsTotal: number;
  roots: WatchedRoot[];
  request?: RootRequest | null;
}

// what the form sends: the host fills in what is left out and checks everything again
export interface RootDraft {
  id?: string;
  path: string;
  label?: string;
  enabled: boolean;
  recursive: boolean;
  gameFrom: GameFrom;
  fixedGame?: string;
  stableSeconds: number;
  // left out: monitored (what a folder added here is). Sent only when the user changes it
  watch?: boolean;
}

// a message the host turns down (RootsNotice) or the dialog of the folder cancels
const PICK_CODES = ['PickCancelled', 'PickFailed', 'PickerUnavailable'];

// no answer from the host to a request in this time: the request is given up (a late answer is still shown as the state)
export const REQUEST_TIMEOUT_MS = 15000;
// while the monitoring is not known to run (the host starts it a moment after the page, or it stopped), the state is asked again
export const POLL_MS = 5000;

export const MIN_STABLE_SECONDS = 1;
export const MAX_STABLE_SECONDS = 3600;

function parse<T>(event: Event, message: string): T | null {
  const data = (event as Webview2Event).data;
  if (data?.message !== message) return null;
  try {
    const value = JSON.parse(data.data);
    return value && typeof value === 'object' ? (value as T) : null;
  } catch (e) {
    console.error('bad folders message', e);
    return null;
  }
}

// the quotes that "Copy as path" puts around a path, and the spaces of a paste, are not part of the folder
export function cleanFolder(typed: string): string {
  let path = typed.trim();
  if (path.length >= 2 && path.startsWith('"') && path.endsWith('"')) path = path.slice(1, -1).trim();
  return path;
}

export type DraftProblem = 'path' | 'stable' | 'fixedGame';

// what the form can say before it asks the host (the host checks it all again)
export function draftProblem(draft: RootDraft): DraftProblem | null {
  if (cleanFolder(draft.path) === '') return 'path';
  if (!Number.isInteger(draft.stableSeconds) || draft.stableSeconds < MIN_STABLE_SECONDS || draft.stableSeconds > MAX_STABLE_SECONDS) return 'stable';
  if (draft.gameFrom === 'fixed' && (draft.fixedGame ?? '').trim() === '') return 'fixedGame';
  return null;
}

export function draftOf(root: WatchedRoot): RootDraft {
  return {
    id: root.id,
    path: root.path ?? '',
    label: root.label ?? '',
    enabled: root.enabled,
    recursive: root.recursive,
    gameFrom: root.gameFrom,
    fixedGame: root.fixedGame ?? '',
    stableSeconds: root.stableSeconds,
  };
}

export const EMPTY_DRAFT: RootDraft = { path: '', label: '', enabled: true, recursive: true, gameFrom: 'parentFolder', fixedGame: '', stableSeconds: 5 };

// the message of an upsert: the fields that only matter for the chosen game mode go only with it
export function upsertMessage(draft: RootDraft) {
  const root: Record<string, unknown> = {
    path: cleanFolder(draft.path),
    enabled: draft.enabled,
    recursive: draft.recursive,
    gameFrom: draft.gameFrom,
    stableSeconds: draft.stableSeconds,
  };
  if (draft.id) root.id = draft.id;
  if (typeof draft.watch === 'boolean') root.watch = draft.watch;
  const label = (draft.label ?? '').trim();
  if (label) root.label = label;
  if (draft.gameFrom === 'fixed') root.fixedGame = (draft.fixedGame ?? '').trim();
  return { root };
}

export interface Outcome {
  op: RootRequest['op'];
  ok: boolean;
  code?: string | null;
  detail?: string | null;
  id?: string | null;
  // what the user should know although it worked: the folder is not there now
  offline?: boolean;
  forgotten?: number | null;
  forgetKept?: number | null;
  forgetFailed?: number | null;
  forgetCode?: string | null;
}

let requestCount = 0;

// unique for the life of the page (a retry after a time-out never repeats it); the host takes 1 to 64 of A-Z a-z 0-9 _ -
export function newRequestId(): string {
  requestCount += 1;
  return `q${Date.now().toString(36)}${requestCount.toString(36)}${Math.random().toString(36).slice(2, 8)}`;
}

interface Pending {
  op: RootRequest['op'];
  requestId: string;
  timer: ReturnType<typeof setTimeout>;
}

// the watched folders as the settings page uses them. Nothing is asked until `enabled`. The host answers every request with
// the whole state (RootsState) and pushes it when something changes, so the state is always replaced as a whole, in the order
// it arrives. One request at a time: its buttons are off until the answer, a refusal, or the time-out
export function useWatchedRoots(enabled = true) {
  const [state, setState] = useState<RootsState | null>(null);
  const [outcome, setOutcome] = useState<Outcome | null>(null);
  const [busy, setBusy] = useState<Pending['op'] | null>(null);
  const [picking, setPicking] = useState(false);
  const [picked, setPicked] = useState<{ path: string; n: number } | null>(null);
  const [pickNotice, setPickNotice] = useState<string | null>(null);
  // videos that came in by themselves since the page was opened (or the note was dismissed)
  const [arrived, setArrived] = useState({ imported: 0, relinked: 0 });
  const pending = useRef<Pending | null>(null);
  const mounted = useRef(true);
  const baseline = useRef<{ imported: number; relinked: number } | null>(null);
  const latest = useRef({ imported: 0, relinked: 0 });
  const hasState = useRef(false);
  const functional = useRef(false);
  const pickCount = useRef(0);

  const settle = useCallback((next: Outcome | null) => {
    if (pending.current) clearTimeout(pending.current.timer);
    pending.current = null;
    if (!mounted.current) return;
    setBusy(null);
    setOutcome(next);
  }, []);

  useEffect(() => {
    mounted.current = true;
    const handler = (event: Event) => {
      if (!mounted.current) return;
      const data = (event as Webview2Event).data;
      if (data?.message === 'RootsState') {
        const next = parse<RootsState>(event, 'RootsState');
        if (!next || !Array.isArray(next.roots)) return;
        hasState.current = true;
        functional.current = next.functional === true;
        setState(next);
        // the counters only grow while the host runs; one that goes down is a new run of the host
        const base = baseline.current;
        const imported = Number(next.imported) || 0;
        const relinked = Number(next.relinked) || 0;
        latest.current = { imported, relinked };
        if (base === null) {
          baseline.current = { imported, relinked };
        } else if (imported < base.imported || relinked < base.relinked) {
          baseline.current = { imported, relinked };
          setArrived({ imported: 0, relinked: 0 });
        } else {
          setArrived({ imported: imported - base.imported, relinked: relinked - base.relinked });
        }
        const request = next.request;
        const mine = pending.current;
        // an answer to something that is not what is waited for (an old one, after the time-out, or one with no request id) changes
        // the state only: the same operation on the same folder, sent again, is not the one that was given up
        if (request && mine && request.op === mine.op && request.requestId === mine.requestId) {
          settle({
            op: request.op,
            ok: request.ok === true,
            code: request.code,
            detail: request.detail,
            id: request.id,
            offline: request.offline,
            forgotten: request.forgotten,
            forgetKept: request.forgetKept,
            forgetFailed: request.forgetFailed,
            forgetCode: request.forgetCode,
          });
        }
        return;
      }
      if (data?.message === 'RootsPicked') {
        const chosen = parse<{ path?: string }>(event, 'RootsPicked');
        setPicking(false);
        if (chosen && typeof chosen.path === 'string' && chosen.path !== '') {
          setPickNotice(null);
          setPicked({ path: chosen.path, n: ++pickCount.current });
        }
        return;
      }
      if (data?.message === 'RootsNotice') {
        const notice = parse<{ code?: string; requestId?: string }>(event, 'RootsNotice');
        const code = typeof notice?.code === 'string' ? notice.code : 'Unknown';
        if (PICK_CODES.includes(code)) {
          setPicking(false);
          setPickNotice(code === 'PickCancelled' ? null : code);
        } else if (pending.current && typeof notice?.requestId === 'string' && notice.requestId === pending.current.requestId) {
          // the host did not understand or would not take the request: it never answers it with a state. A notice that names no
          // request (a message too large or not even JSON) cannot be told from one about an earlier request: the time-out ends it
          settle({ op: pending.current.op, ok: false, code });
        }
      }
    };
    addEventListener('message', handler);
    return () => {
      mounted.current = false;
      removeEventListener('message', handler);
      if (pending.current) clearTimeout(pending.current.timer);
      pending.current = null;
    };
  }, [settle]);

  // the state, asked once and again while the monitoring is not known to run (the host starts a moment after the page)
  useEffect(() => {
    if (!enabled) return;
    postMessage('RootsList');
    const timer = setInterval(() => {
      if (!hasState.current || !functional.current) postMessage('RootsList');
    }, POLL_MS);
    return () => clearInterval(timer);
  }, [enabled]);

  const request = useCallback(
    (op: Pending['op'], message: string, body: object) => {
      if (pending.current) return false;
      setOutcome(null);
      setBusy(op);
      const requestId = newRequestId();
      pending.current = {
        op,
        requestId,
        timer: setTimeout(() => settle({ op, ok: false, code: 'NoAnswer' }), REQUEST_TIMEOUT_MS),
      };
      postMessage(message, { ...body, requestId });
      return true;
    },
    [settle],
  );

  const upsert = useCallback((draft: RootDraft) => request('upsert', 'RootsUpsert', upsertMessage(draft)), [request]);
  // forgetItems: the videos the folder brought go out of the library too (never a file of the folder). Off unless asked
  const remove = useCallback((id: string, forgetItems = false) => request('remove', 'RootsRemove', forgetItems ? { id, forgetItems: true } : { id }), [request]);
  const rescan = useCallback((id?: string) => request('rescan', 'RootsRescan', id ? { id } : {}), [request]);

  const pickFolder = useCallback(() => {
    setPickNotice(null);
    setPicking(true);
    postMessage('RootsPick');
  }, []);

  const dismissOutcome = useCallback(() => setOutcome(null), []);
  const dismissArrived = useCallback(() => {
    setArrived({ imported: 0, relinked: 0 });
    baseline.current = { ...latest.current };
  }, []);

  return { state, outcome, busy, picking, picked, pickNotice, arrived, upsert, remove, rescan, pickFolder, dismissOutcome, dismissArrived };
}
