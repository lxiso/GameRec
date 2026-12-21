import { useCallback, useEffect, useReducer } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';
import { newRequestId } from './libraryRelink';

// The exports of a video (the host: Classes/Editing/ExportMessages.cs). The interface names the media by its id and sends the
// segments in seconds; the host cuts, verifies and publishes in the library's Exports folder and reports by code, never by the
// text of a tool. Nothing here names a file or a folder.
//
//   ExportStart {requestId, mediaId, request} -> ExportStarted {requestId, ok, jobId?, code?}
//   host -> ExportProgress {jobId, mediaId, state, stage, fraction} ... ExportResult {jobId, mediaId, ok, state, code?}
//   ExportCancel {jobId} -> ExportCancelAck {jobId, ok, code?}
//   ExportProgress {jobId} | ExportResult {jobId}: the host sends the last progress, or the result, again (resync)
//
// The state lives here, not in a component: the Player may be closed and opened again, or another video may be played, while
// the job runs, and the events of the job are not lost for that.

export type ExportPhase = 'starting' | 'running' | 'cancelling' | 'done' | 'failed' | 'cancelled';

export interface ExportState {
  mediaId: string;
  requestId: string;
  jobId: string | null;
  phase: ExportPhase;
  // what the host said it is doing (see KNOWN_STAGES) and how far it is, 0..1
  stage: string;
  fraction: number;
  // a stable code, only when the phase is 'failed'
  code: string | null;
  // the user pressed cancel before the host said the id of the job
  cancelAsked: boolean;
}

export interface ExportSegment {
  start: number;
  end: number;
}

export const START_TIMEOUT_MS = 20_000;
export const RESYNC_AFTER_MS = 10_000;
export const MAX_EARLY = 16;

export const KNOWN_STAGES = ['queued', 'running', 'verifying', 'publishing', 'cancelling'];

export const KNOWN_CODES = [
  'invalid_request', 'unknown_media', 'unknown_destination', 'unknown_job', 'not_running', 'too_many_exports', 'shutting_down',
  'unexpected', 'unreadable_source', 'invalid_source', 'destination_rejected', 'destination_not_writable', 'destination_changed',
  'workspace_unavailable', 'arguments_rejected', 'list_failed', 'process_failed', 'process_timed_out', 'output_missing',
  'verification_rejected', 'invalid_name', 'name_exhausted', 'publish_failed', 'publish_not_supported', 'encoder_in_use', 'no_answer',
];

// the text for a code: a code the interface does not know is shown as the general one, whatever the host sent
export function exportErrorKey(code: string | null | undefined): string {
  return code && KNOWN_CODES.includes(code) ? `exportError_${code}` : 'exportError_other';
}

export function exportStageKey(stage: string | null | undefined): string {
  return stage && KNOWN_STAGES.includes(stage) ? `exportStage_${stage}` : 'exportStage_running';
}

export function isActive(state: ExportState | undefined | null): boolean {
  return state?.phase === 'starting' || state?.phase === 'running' || state?.phase === 'cancelling';
}

// the segments the way the host takes them: in seconds, inside the video, start before end. What is not a number, or is empty
// once it is inside the video, is left out (the host checks it all again)
export function toSegments(items: { start: number; duration: number }[], durationSec: number): ExportSegment[] {
  if (!isFinite(durationSec) || durationSec <= 0) return [];
  const out: ExportSegment[] = [];
  for (const item of items) {
    if (!isFinite(item.start) || !isFinite(item.duration)) continue;
    const start = Math.max(0, item.start);
    const end = Math.min(durationSec, item.start + item.duration);
    if (isFinite(start) && isFinite(end) && end > start) out.push({ start, end });
  }
  return out;
}

interface Early {
  progress?: any;
  result?: any;
}

const states = new Map<string, ExportState>();
// what arrived for a job before the answer that gives the id of the job: it is applied when that answer comes
const early = new Map<string, Early>();
// the requests that were given up (no answer in time): if the host answers late, the job it started is cancelled
const abandoned = new Set<string>();
const subscribers = new Set<(...args: any[]) => void>();
const lastEvent = new Map<string, number>();
const timers = new Map<string, ReturnType<typeof setTimeout>>();
let listening = false;
let resyncTimer: ReturnType<typeof setInterval> | null = null;

function emit() {
  subscribers.forEach((s) => (s as () => void)());
}

function set(mediaId: string, next: ExportState) {
  states.set(mediaId, next);
  emit();
}

function update(state: ExportState, patch: Partial<ExportState>) {
  set(state.mediaId, { ...state, ...patch });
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

const byRequest = (requestId: unknown) =>
  typeof requestId === 'string' ? [...states.values()].find((s) => s.requestId === requestId) : undefined;
const byJob = (jobId: unknown) => (typeof jobId === 'string' ? [...states.values()].find((s) => s.jobId === jobId) : undefined);

function clearTimer(requestId: string) {
  const timer = timers.get(requestId);
  if (timer) clearTimeout(timer);
  timers.delete(requestId);
}

function stopResyncIfIdle() {
  if (resyncTimer && ![...states.values()].some((s) => s.phase === 'running' || s.phase === 'cancelling')) {
    clearInterval(resyncTimer);
    resyncTimer = null;
  }
}

function ensureResync() {
  if (resyncTimer) return;
  resyncTimer = setInterval(() => {
    const now = Date.now();
    for (const s of states.values()) {
      if (s.jobId && (s.phase === 'running' || s.phase === 'cancelling') && now - (lastEvent.get(s.jobId) ?? 0) >= RESYNC_AFTER_MS) {
        lastEvent.set(s.jobId, now);
        postMessage('ExportProgress', { jobId: s.jobId });
      }
    }
  }, RESYNC_AFTER_MS / 2);
}

function applyProgress(state: ExportState, body: any) {
  // a late progress, or one of the job before the cancel was acknowledged, does not bring a finished job back
  if (state.phase !== 'running' && state.phase !== 'cancelling') return;
  const raw = typeof body.fraction === 'number' && isFinite(body.fraction) ? body.fraction : 0;
  const stage = typeof body.stage === 'string' && KNOWN_STAGES.includes(body.stage) ? body.stage : state.stage;
  update(state, {
    stage,
    // it only moves forward
    fraction: Math.max(state.fraction, Math.min(1, Math.max(0, raw))),
    phase: stage === 'cancelling' ? 'cancelling' : state.phase,
  });
}

function applyResult(state: ExportState, body: any) {
  if (state.phase === 'done' || state.phase === 'failed' || state.phase === 'cancelled') return;
  if (state.jobId) lastEvent.delete(state.jobId);
  if (body.ok === true) {
    update(state, { phase: 'done', stage: 'done', fraction: 1, code: null });
  } else if (body.code === 'cancelled' || body.state === 'cancelled') {
    update(state, { phase: 'cancelled', code: null });
  } else {
    update(state, { phase: 'failed', code: typeof body.code === 'string' ? body.code : 'unexpected' });
  }
  stopResyncIfIdle();
}

// an event of a job that is not in hand: a job of another video is not shown, and the one that is still to be named is kept
function remember(jobId: string, kind: keyof Early, body: any) {
  if (![...states.values()].some((s) => s.phase === 'starting' || s.phase === 'cancelling') || typeof jobId !== 'string') return;
  if (!early.has(jobId) && early.size >= MAX_EARLY) early.delete(early.keys().next().value as string);
  early.set(jobId, { ...early.get(jobId), [kind]: body });
}

function handleStarted(body: any) {
  const state = byRequest(body.requestId);
  if (!state || (state.phase !== 'starting' && state.phase !== 'cancelling') || state.jobId) {
    // the answer to a request that was given up: the job is there, and nobody is waiting for it
    if (typeof body.requestId === 'string' && abandoned.delete(body.requestId) && body.ok === true && typeof body.jobId === 'string') {
      postMessage('ExportCancel', { jobId: body.jobId });
    }
    return;
  }
  clearTimer(state.requestId);
  if (body.ok !== true || typeof body.jobId !== 'string' || body.jobId === '') {
    update(state, { phase: 'failed', code: typeof body.code === 'string' ? body.code : 'unexpected' });
    return;
  }
  const jobId: string = body.jobId;
  lastEvent.set(jobId, Date.now());
  let next: ExportState = { ...state, jobId, phase: state.cancelAsked ? 'cancelling' : 'running' };
  set(state.mediaId, next);
  ensureResync();
  if (state.cancelAsked) postMessage('ExportCancel', { jobId });
  const waiting = early.get(jobId);
  early.delete(jobId);
  if (waiting?.progress && waiting.progress.mediaId === state.mediaId) applyProgress(states.get(state.mediaId)!, waiting.progress);
  if (waiting?.result && waiting.result.mediaId === state.mediaId) applyResult(states.get(state.mediaId)!, waiting.result);
}

function handleProgress(body: any) {
  const state = byJob(body.jobId);
  if (!state) return remember(body.jobId, 'progress', body);
  // an event that says it is of another video is not of this job
  if (typeof body.mediaId === 'string' && body.mediaId !== state.mediaId) return;
  lastEvent.set(state.jobId!, Date.now());
  applyProgress(state, body);
}

function handleResult(body: any) {
  const state = byJob(body.jobId);
  if (!state) return remember(body.jobId, 'result', body);
  if (typeof body.mediaId === 'string' && body.mediaId !== state.mediaId) return;
  applyResult(state, body);
}

function handleCancelAck(body: any) {
  const state = byJob(body.jobId);
  if (!state || state.phase !== 'cancelling') return;
  if (body.ok === true) return;
  if (body.code === 'not_running' || body.code === 'unknown_job') {
    // it ended (or the host does not know it): what it ended as is asked for
    postMessage('ExportResult', { jobId: state.jobId });
    return;
  }
  // the host could not be told: it goes on, and the user may press cancel again
  update(state, { phase: 'running' });
}

function handler(event: Event) {
  const data = (event as Webview2Event).data;
  const name = data?.message;
  if (name !== 'ExportStarted' && name !== 'ExportProgress' && name !== 'ExportResult' && name !== 'ExportCancelAck') return;
  const body = parse(data);
  if (!body) return;
  switch (name) {
    case 'ExportStarted': return handleStarted(body);
    case 'ExportProgress': return handleProgress(body);
    case 'ExportResult': return handleResult(body);
    case 'ExportCancelAck': return handleCancelAck(body);
  }
}

function ensureListening() {
  if (listening) return;
  listening = true;
  addEventListener('message', handler);
}

// for the tests: back to the state of a page just opened
export function resetExportsForTests() {
  if (listening) removeEventListener('message', handler);
  listening = false;
  timers.forEach((t) => clearTimeout(t));
  timers.clear();
  if (resyncTimer) clearInterval(resyncTimer);
  resyncTimer = null;
  states.clear();
  early.clear();
  abandoned.clear();
  lastEvent.clear();
  emit();
}

// the audio tracks the host takes: whole numbers from 0, none repeated, no more than it keeps (an empty list is a video with no audio)
export const MAX_EXPORT_TRACKS = 64;
function validTracks(tracks: unknown): boolean {
  return (
    Array.isArray(tracks) &&
    tracks.length <= MAX_EXPORT_TRACKS &&
    tracks.every((t) => Number.isInteger(t) && t >= 0) &&
    new Set(tracks).size === tracks.length
  );
}

// One export at a time for a video: a second press while one is in hand is not sent. `segments` are in seconds. `audioTracks` are
// the audio streams to keep, by the index the host gave in MediaStreams: left out (undefined) the host keeps all of them, [] keeps
// none.
export function startExport(mediaId: string | undefined, segments: ExportSegment[], audioTracks?: number[]): boolean {
  if (!mediaId) return false;
  if (isActive(states.get(mediaId))) return false;
  ensureListening();
  const requestId = newRequestId();
  const base: ExportState = { mediaId, requestId, jobId: null, phase: 'starting', stage: 'queued', fraction: 0, code: null, cancelAsked: false };
  if (segments.length === 0 || (audioTracks !== undefined && !validTracks(audioTracks))) {
    set(mediaId, { ...base, phase: 'failed', code: 'invalid_request' });
    return false;
  }
  set(mediaId, base);
  timers.set(
    requestId,
    setTimeout(() => {
      timers.delete(requestId);
      const state = byRequest(requestId);
      if (!state || state.jobId || !isActive(state)) return;
      abandoned.add(requestId);
      update(state, { phase: 'failed', code: 'no_answer' });
    }, START_TIMEOUT_MS),
  );
  postMessage('ExportStart', {
    requestId,
    mediaId,
    request: audioTracks === undefined ? { kind: 'video', segments } : { kind: 'video', segments, audioTracks },
  });
  return true;
}

export function cancelExport(mediaId: string | undefined) {
  const state = mediaId ? states.get(mediaId) : undefined;
  if (!state || (state.phase !== 'starting' && state.phase !== 'running')) return;
  if (state.jobId) {
    update(state, { phase: 'cancelling' });
    postMessage('ExportCancel', { jobId: state.jobId });
  } else {
    // the job has no id yet: it is cancelled the moment the host says it
    update(state, { cancelAsked: true, phase: 'cancelling' });
  }
}

// what the user has seen of a finished export is put away
export function dismissExport(mediaId: string | undefined) {
  const state = mediaId ? states.get(mediaId) : undefined;
  if (!state || isActive(state)) return;
  states.delete(mediaId!);
  emit();
}

// the state of the export of a video, and what starts, cancels and dismisses it. Coming back to a video whose job is in hand asks
// the host where it is: the events of the time away are not kept
export function useExport(mediaId: string | undefined) {
  const [, rerender] = useReducer((n: number) => n + 1, 0);
  useEffect(() => {
    subscribers.add(rerender);
    // what changed between the render and the subscription is not missed
    rerender();
    return () => void subscribers.delete(rerender);
  }, []);
  const state = mediaId ? states.get(mediaId) : undefined;
  const jobId = state?.jobId ?? null;
  const running = state?.phase === 'running' || state?.phase === 'cancelling';

  useEffect(() => {
    ensureListening();
    if (jobId && running) {
      lastEvent.set(jobId, Date.now());
      postMessage('ExportProgress', { jobId });
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [mediaId]);

  const start = useCallback((segments: ExportSegment[], audioTracks?: number[]) => startExport(mediaId, segments, audioTracks), [mediaId]);
  const cancel = useCallback(() => cancelExport(mediaId), [mediaId]);
  const dismiss = useCallback(() => dismissExport(mediaId), [mediaId]);
  return { state, start, cancel, dismiss };
}
