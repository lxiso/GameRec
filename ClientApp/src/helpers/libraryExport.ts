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

// What a job makes: a video clip, or one audio track taken out as a file of its own (E4.5b1). Both go through the same messages and
// the same one-job-per-media rule; the kind only decides what the interface says of them.
export type ExportKind = 'video' | 'audio';
export const AUDIO_FORMATS = ['m4a', 'flac', 'wav'] as const;
export type AudioFormat = (typeof AUDIO_FORMATS)[number];
export const DEFAULT_AUDIO_FORMAT: AudioFormat = 'm4a';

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
  // what was asked for; once the host says what it made (ExportResult.kind) that is what is kept
  kind: ExportKind;
  // the format and the track of an audio export (null for a video)
  format: AudioFormat | null;
  track: number | null;
  // the name of the file the host published, only to be shown: it is never sent back, and it is null when it is not a plain name
  fileName: string | null;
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
  'unknown_duration', 'missing_media', 'missing_music', 'revision_conflict',
];

// the codes whose text speaks of "the clip": an audio export has its own wording for them
export const AUDIO_ERROR_CODES = [
  'other', 'invalid_request', 'unexpected', 'process_failed', 'verification_rejected', 'output_missing', 'invalid_name', 'name_exhausted',
  'publish_failed', 'publish_not_supported',
];

// the text for a code: a code the interface does not know is shown as the general one, whatever the host sent
export function exportErrorKey(code: string | null | undefined, kind: ExportKind = 'video'): string {
  const known = code && KNOWN_CODES.includes(code) ? code : 'other';
  return kind === 'audio' && AUDIO_ERROR_CODES.includes(known) ? `exportAudioError_${known}` : `exportError_${known}`;
}

// an audio export has its own wording for every stage but the cancelling one
export const AUDIO_STAGES = ['queued', 'running', 'verifying', 'publishing'];
export function exportStageKey(stage: string | null | undefined, kind: ExportKind = 'video'): string {
  const known = stage && KNOWN_STAGES.includes(stage) ? stage : 'running';
  return kind === 'audio' && AUDIO_STAGES.includes(known) ? `exportAudioStage_${known}` : `exportStage_${known}`;
}

// a name the host published, to be drawn: a plain name (no folder, no control characters) of a sensible length, or nothing
export function shownFileName(value: unknown): string | null {
  if (typeof value !== 'string') return null;
  const name = value.trim();
  if (name === '' || name.length > 200 || /[\u0000-\u001f\u007f-\u009f/\\]/.test(name) || name === '.' || name === '..') return null;
  return name;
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
  const stage = typeof body.stage === 'string' && KNOWN_STAGES.includes(body.stage) ? body.stage
    // a step of the work that has no text of its own (an excerpt of a montage) is work, not waiting
    : typeof body.stage === 'string' && state.stage === 'queued' ? 'running' : state.stage;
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
  // what the host says it made is what is told to the user; a value that is neither video nor audio is not believed
  const kind: ExportKind = body.kind === 'audio' || body.kind === 'video' ? body.kind : state.kind;
  if (body.ok === true) {
    update(state, { kind, phase: 'done', stage: 'done', fraction: 1, code: null, fileName: shownFileName(body.path) });
  } else if (body.code === 'cancelled' || body.state === 'cancelled') {
    update(state, { kind, phase: 'cancelled', code: null });
  } else {
    update(state, { kind, phase: 'failed', code: typeof body.code === 'string' ? body.code : 'unexpected' });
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
  const invalid = audioTracks !== undefined && !validTracks(audioTracks);
  return begin(mediaId, 'video', segments, invalid, audioTracks === undefined ? { kind: 'video', segments } : { kind: 'video', segments, audioTracks }, null, null);
}

// One audio track of the media as a file (m4a, flac or wav), cut by `segments` (seconds). The same one-job-per-media rule as a
// video: while a job of this media is in hand nothing is sent. The host names the file and publishes it in the library's Exports
// folder; no name, folder or destination is sent from here.
export function startAudioExport(mediaId: string | undefined, segments: ExportSegment[], track: number, format: string): boolean {
  const ok = Number.isInteger(track) && track >= 0 && track < MAX_EXPORT_TRACKS && (AUDIO_FORMATS as readonly string[]).includes(format);
  return begin(mediaId, 'audio', segments, !ok, { kind: 'audio', segments, audioTracks: [track], format }, ok ? (format as AudioFormat) : null, ok ? track : null);
}

// a start that is known to fail before it is asked (for example the length of the video is not known) is told by its code
export function failExport(mediaId: string | undefined, kind: ExportKind, code: string): void {
  if (!mediaId || isActive(states.get(mediaId))) return;
  ensureListening();
  set(mediaId, { ...fresh(mediaId, kind, null, null), phase: 'failed', code });
}

function fresh(mediaId: string, kind: ExportKind, format: AudioFormat | null, track: number | null): ExportState {
  return {
    mediaId, requestId: newRequestId(), jobId: null, phase: 'starting', stage: 'queued', fraction: 0, code: null, cancelAsked: false,
    kind, format, track, fileName: null,
  };
}

// A project of the editor as one video. The host exports the project it keeps, when it is still at this revision; the events of the
// job name the project where those of a cut name the media, so the rest is the same
// titleImage: the title of the project, drawn (montageTitle.ts)
export function startMontage(projectId: string, revision: number, titleImage: string | null = null): boolean {
  return launch(projectId, 'video', false, null, null, (requestId) => postMessage('ProjectExport', { requestId, projectId, baseRevision: revision, ...(titleImage && { titleImage }) }));
}

function begin(mediaId: string | undefined, kind: ExportKind, segments: ExportSegment[], invalid: boolean, request: object, format: AudioFormat | null, track: number | null): boolean {
  return launch(mediaId, kind, segments.length === 0 || invalid, format, track, (requestId) => postMessage('ExportStart', { requestId, mediaId, request }));
}

function launch(mediaId: string | undefined, kind: ExportKind, invalid: boolean, format: AudioFormat | null, track: number | null, send: (requestId: string) => void): boolean {
  if (!mediaId) return false;
  if (isActive(states.get(mediaId))) return false;
  ensureListening();
  const base = fresh(mediaId, kind, format, track);
  const requestId = base.requestId;
  if (invalid) {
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
  send(requestId);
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
  const startAudio = useCallback((segments: ExportSegment[], track: number, format: string) => startAudioExport(mediaId, segments, track, format), [mediaId]);
  const fail = useCallback((kind: ExportKind, code: string) => failExport(mediaId, kind, code), [mediaId]);
  const cancel = useCallback(() => cancelExport(mediaId), [mediaId]);
  const dismiss = useCallback(() => dismissExport(mediaId), [mediaId]);
  return { state, start, startAudio, fail, cancel, dismiss };
}
