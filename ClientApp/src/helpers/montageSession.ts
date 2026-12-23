import { useCallback, useEffect, useReducer, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';
import { newRequestId } from './libraryRelink';
import type { LibraryItem } from './library';
import { MontageClip, MontageDoc, MontageHistory, applyEdit, newHistory, newKey, plain, plainClip, redo, sameDoc, undo } from './montage';

// The projects as the host keeps them. What is edited is saved by itself a moment after the last change, one save at a time,
// each with the revision it started from. It lives here and not in the page: leaving the page does not lose what is not saved yet
//
//   ProjectList -> Projects   ProjectGet -> Project   ProjectCreate, ProjectSave -> ProjectSaved   ProjectDelete -> ProjectDeleted

export const SAVE_AFTER_MS = 700;
export const ANSWER_TIMEOUT_MS = 15_000;

export interface ProjectRow {
  id: string;
  name?: string | null;
  updatedAt?: string | null;
  clips: number;
  totalSec: number;
  state: string; // ok | recovered | unreadable | newer
}

export type SaveState = 'saved' | 'dirty' | 'saving' | 'failed' | 'conflict';

export interface Session {
  id: string;
  status: 'loading' | 'ready' | 'failed';
  // why it could not be opened, or the last save was refused
  code: string | null;
  revision: number;
  history: MontageHistory | null;
  save: SaveState;
  // the host served the copy of the save before, because the file was damaged
  recovered: boolean;
}

interface Pending {
  answer: string;
  done: (body: any | null) => void;
  timer?: ReturnType<typeof setTimeout>;
}

const pending = new Map<string, Pending>();
const sessions = new Map<string, Session>();
const inFlight = new Set<string>();
const timers = new Map<string, ReturnType<typeof setTimeout>>();
const subscribers = new Set<() => void>();
let listening = false;

function handler(event: Event) {
  const data = (event as Webview2Event).data;
  if (typeof data?.data !== 'string' || !['Projects', 'Project', 'ProjectSaved', 'ProjectDeleted', 'ProjectMusic'].includes(data.message)) return;
  let body: any;
  try {
    body = JSON.parse(data.data);
  } catch {
    return;
  }
  const waiting = pending.get(body?.requestId);
  if (!waiting || waiting.answer !== data.message) return;
  pending.delete(body.requestId);
  clearTimeout(waiting.timer);
  waiting.done(body);
}

// done gets the answer, or null when none came in time
function ask(message: string, answer: string, data: object, done: (body: any | null) => void, timeout: number | null = ANSWER_TIMEOUT_MS) {
  if (!listening) {
    listening = true;
    addEventListener('message', handler);
  }
  const requestId = newRequestId();
  const timer = timeout === null ? undefined : setTimeout(() => {
    pending.delete(requestId);
    done(null);
  }, timeout);
  pending.set(requestId, { answer, done, timer });
  postMessage(message, { requestId, ...data });
}

function set(session: Session) {
  sessions.set(session.id, session);
  subscribers.forEach((s) => s());
}

const patch = (id: string, change: Partial<Session>) => {
  const session = sessions.get(id);
  if (session) set({ ...session, ...change });
};

const toDoc = (project: any): MontageDoc => ({
  name: String(project.name ?? ''),
  height: Number(project.height) || 1080,
  clips: (project.clips ?? []).map((c: any) => ({ key: newKey(), mediaId: String(c.mediaId), start: Number(c.start), end: Number(c.end), tracks: c.tracks ?? null, fade: Number(c.fade) || 0, crop: c.crop ?? null })),
  vertical: project.vertical === true,
  title: project.title ?? null,
  music: project.music ?? null,
});

export function openProject(id: string) {
  const there = sessions.get(id);
  // what is not saved yet is newer than what the host has
  if (there?.status === 'ready' && there.save !== 'saved') return;
  if (there?.status !== 'ready') set({ id, status: 'loading', code: null, revision: 0, history: null, save: 'saved', recovered: false });
  load(id);
}

function load(id: string, discard = false) {
  ask('ProjectGet', 'Project', { projectId: id }, (body) => {
    const now = sessions.get(id);
    if (!now || (!discard && now.status === 'ready' && now.save !== 'saved')) return;
    if (body?.ok !== true || !body.project) return patch(id, { status: 'failed', code: body?.code ?? 'no_answer' });
    if (!discard && now.status === 'ready' && now.revision === body.project.revision) return;
    set({ id, status: 'ready', code: null, revision: body.project.revision, history: newHistory(toDoc(body.project)), save: 'saved', recovered: body.recovered === true });
  });
}

// after a conflict: what is here is given up for what the host has
export const reloadProject = (id: string) => load(id, true);

function change(id: string, next: (h: MontageHistory) => MontageHistory) {
  const session = sessions.get(id);
  if (!session?.history || session.save === 'conflict') return;
  const history = next(session.history);
  if (history === session.history) return;
  set({ ...session, history, save: inFlight.has(id) ? 'saving' : 'dirty', code: null });
  clearTimeout(timers.get(id));
  timers.set(id, setTimeout(() => saveNow(id), SAVE_AFTER_MS));
}

export const editProject = (id: string, edit: (doc: MontageDoc) => Partial<MontageDoc>, tag: string | null = null) =>
  change(id, (h) => applyEdit(h, edit(h.present), tag));
export const undoProject = (id: string) => change(id, undo);
export const redoProject = (id: string) => change(id, redo);

export function saveNow(id: string) {
  clearTimeout(timers.get(id));
  timers.delete(id);
  const session = sessions.get(id);
  if (!session?.history || session.save === 'saved' || session.save === 'conflict' || inFlight.has(id)) return;
  const sent = session.history.present;
  inFlight.add(id);
  patch(id, { save: 'saving' });
  ask('ProjectSave', 'ProjectSaved', { projectId: id, baseRevision: session.revision, ...plain(sent) }, (body) => {
    inFlight.delete(id);
    const now = sessions.get(id);
    if (!now?.history) return;
    // a save whose answer was lost and that is sent again meets itself: it is what the host has already
    const done = body?.ok === true || (body?.code === 'revision_conflict' && body.project && sameDoc(toDoc(body.project), sent));
    if (done) {
      const saved = sameDoc(now.history.present, sent);
      patch(id, { revision: body.project.revision, save: saved ? 'saved' : 'dirty', code: null, recovered: false });
      if (!saved) saveNow(id);
    } else if (body?.code === 'revision_conflict') patch(id, { save: 'conflict', code: 'revision_conflict' });
    else patch(id, { save: 'failed', code: body?.code ?? 'no_answer' });
  });
}

export function createProject(name: string, clips: MontageClip[], done: (id: string | null, code: string | null) => void) {
  ask('ProjectCreate', 'ProjectSaved', { name, clips: clips.map(plainClip) }, (body) =>
    done(body?.ok === true ? body.projectId : null, body?.ok === true ? null : body?.code ?? 'no_answer'),
  );
}

export interface MusicInfo {
  id: string;
  name: string;
  state: 'ok' | 'missing';
  // where the preview plays it from, when it can
  url?: string | null;
}

// the user chooses a file in a window of the host: there is no hurry. null and no code: none was chosen
export const pickMusic = (done: (music: MusicInfo | null, code: string | null) => void) =>
  ask('ProjectMusicPick', 'ProjectMusic', {}, (body) => done(body?.ok === true ? body.music : null, body?.ok === true || body?.code === 'cancelled' ? null : body?.code ?? 'no_answer'), null);

// what the host knows of the music with this id. undefined: not answered yet
export function useMusic(id: string | undefined): MusicInfo | undefined {
  const [music, setMusic] = useState<MusicInfo | undefined>();
  useEffect(() => {
    if (!id) return setMusic(undefined);
    let live = true;
    ask('ProjectMusicGet', 'ProjectMusic', { musicId: id }, (body) => live && setMusic(body?.ok === true ? body.music : { id, name: '', state: 'missing' }));
    return () => {
      live = false;
    };
  }, [id]);
  return music?.id === id ? music : undefined;
}

export function resetProjectsForTests() {
  if (listening) removeEventListener('message', handler);
  listening = false;
  pending.forEach((p) => clearTimeout(p.timer));
  timers.forEach((t) => clearTimeout(t));
  [pending, sessions, inFlight, timers].forEach((m) => m.clear());
}

export function useProject(id: string): Session | undefined {
  const [, rerender] = useReducer((n: number) => n + 1, 0);
  useEffect(() => {
    subscribers.add(rerender);
    openProject(id);
    rerender();
    return () => {
      subscribers.delete(rerender);
      // the page is left: what is waiting for the timer goes now
      saveNow(id);
    };
  }, [id]);
  return sessions.get(id);
}

export function useProjects() {
  const [rows, setRows] = useState<ProjectRow[] | null>(null);
  const [code, setCode] = useState<string | null>(null);
  const refresh = useCallback(() => {
    ask('ProjectList', 'Projects', {}, (body) => {
      setCode(body?.ok === true ? null : body?.code ?? 'no_answer');
      setRows(body?.ok === true ? body.projects : []);
    });
  }, []);
  useEffect(refresh, [refresh]);
  const remove = useCallback(
    (id: string) =>
      ask('ProjectDelete', 'ProjectDeleted', { projectId: id }, (body) => {
        if (body?.ok === true) sessions.delete(id);
        refresh();
        if (body?.ok !== true) setCode(body?.code ?? 'no_answer');
      }),
    [refresh],
  );
  return { rows, code, refresh, remove };
}

// what the library knows of the media of a project, by id: where the file is fetched from, how long it is and whether it is there.
// An id that is not in the answer is not in the library any more. null: not answered yet
export function useMediaInfo(ids: string[], refreshKey: unknown): Map<string, LibraryItem> | null {
  const [found, setFound] = useState<Map<string, LibraryItem> | null>(null);
  const key = [...new Set(ids)].sort().join(',');
  useEffect(() => {
    if (key === '') return setFound(new Map());
    const requestId = newRequestId();
    const onPage = (event: Event) => {
      const data = (event as Webview2Event).data;
      if (data?.message !== 'LibraryPage') return;
      const page = JSON.parse(data.data);
      if (page.requestId === requestId) setFound(new Map(page.items.map((i: LibraryItem) => [i.id, i])));
    };
    addEventListener('message', onPage);
    postMessage('LibraryQuery', { requestId, ids: key.split(','), states: ['ok', 'offline', 'missing', 'unreadable', 'incoming'], limit: 500 });
    return () => removeEventListener('message', onPage);
  }, [key, refreshKey]);
  return found;
}

export const mediaAddress = (item: LibraryItem) => item.mediaUrl ?? `${item.folder}/${encodeURIComponent(item.game)}/${encodeURIComponent(item.fileName)}`;
export const pictureAddress = (item: LibraryItem) =>
  item.thumbUrl ?? (item.thumbnail ? `${item.folder}/${encodeURIComponent(item.game)}/.thumbs/${item.thumbnail}` : 'video_thumbnail_placeholder.png');
