import { act, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
const listeners: ((e: Event) => void)[] = [];
vi.mock('./messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data: JSON.parse(JSON.stringify(data ?? null)) }),
  addEventListener: (_: string, handler: (e: Event) => void) => listeners.push(handler),
  removeEventListener: (_: string, handler: (e: Event) => void) => {
    const i = listeners.indexOf(handler);
    if (i >= 0) listeners.splice(i, 1);
  },
}));

import { LOCAL_KEY, REQUEST_TIMEOUT_MS, SAVE_DEBOUNCE_MS, readLegacyClips, resetDraftsForTests, useEditDraft } from './libraryDraft';

const deliver = (message: string, body: any) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });
const sent = (message: string) => posted.filter((p) => p.message === message);
const last = (message: string) => sent(message).slice(-1)[0];
const advance = (ms: number) =>
  act(() => {
    vi.advanceTimersByTime(ms);
  });

const A = [{ start: 10, end: 20 }];
const B = [{ start: 10, end: 20 }, { start: 30, end: 40 }];
const draft = (revision: number, segments: any[]) => ({ version: 1, revision, segments });
const answerGet = (id: string, d?: any) => deliver('EditDraft', { requestId: last('EditDraftGet').data.requestId, mediaId: id, ok: true, draft: d });
const answerSave = (id: string, body: any) => deliver('EditDraftSaved', { requestId: last('EditDraftSave').data.requestId, mediaId: id, ...body });
const answerLegacy = (id: string, body: any = { ok: true, unique: true }) =>
  deliver('EditDraftLegacy', { requestId: last('EditDraftLegacyCheck').data.requestId, mediaId: id, ...body });
// the page offers the old draft and the host answers whether the name is the video's alone
function offerChecked(view: { result: { current: ReturnType<typeof useEditDraft> } }, clips: any, answer: any = { ok: true, unique: true }, id = 'm1') {
  act(() => view.result.current.offerLegacy('/x.mp4', clips, 200));
  if (answer) answerLegacy(id, answer);
}

function open(id = 'm1', external = false) {
  return renderHook(({ id, external }) => useEditDraft(id, external), { initialProps: { id, external } });
}

beforeEach(() => {
  vi.useFakeTimers();
  posted.length = 0;
  listeners.length = 0;
  localStorage.clear();
  resetDraftsForTests();
});
afterEach(() => {
  resetDraftsForTests();
  vi.useRealTimers();
});

describe('loading the draft', () => {
  it('asks the host by media id, with a request id and nothing that names a file, and shows what it holds', () => {
    const view = open();
    expect(view.result.current.status).toBe('loading');
    expect(sent('EditDraftGet')).toHaveLength(1);
    expect(last('EditDraftGet').data).toEqual({ requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/), mediaId: 'm1' });
    answerGet('m1', draft(3, B));
    expect(view.result.current.status).toBe('ready');
    expect(view.result.current.segments).toEqual(B);
  });

  it('reads no draft as an empty one at revision 0, and the first save is based on that', () => {
    const view = open();
    answerGet('m1');
    expect(view.result.current.segments).toEqual([]);
    act(() => view.result.current.edit(A));
    advance(SAVE_DEBOUNCE_MS);
    expect(last('EditDraftSave').data).toMatchObject({ mediaId: 'm1', baseRevision: 0, segments: A });
  });

  it('ignores an answer that is not of the request in hand, or of no request', () => {
    const view = open();
    const { requestId } = last('EditDraftGet').data;
    deliver('EditDraft', { requestId: 'other', mediaId: 'm1', ok: true, draft: draft(9, B) });
    deliver('EditDraft', { mediaId: 'm1', ok: true, draft: draft(9, B) });
    expect(view.result.current.status).toBe('loading');
    deliver('EditDraft', { requestId, mediaId: 'm1', ok: true, draft: draft(1, A) });
    // a repeated or late answer does not change what was read
    deliver('EditDraft', { requestId, mediaId: 'm1', ok: true, draft: draft(5, B) });
    expect(view.result.current.segments).toEqual(A);
  });

  it('shows a failure by its code, and retrying asks again with a new request', () => {
    const view = open();
    deliver('EditDraft', { requestId: last('EditDraftGet').data.requestId, mediaId: 'm1', ok: false, code: 'unknown_media' });
    expect(view.result.current.status).toBe('failed');
    expect(view.result.current.loadCode).toBe('unknown_media');
    const first = last('EditDraftGet').data.requestId;
    act(() => view.result.current.retry());
    expect(view.result.current.status).toBe('loading');
    expect(last('EditDraftGet').data.requestId).not.toBe(first);
    // the answer to the first request is late, and is not taken
    deliver('EditDraft', { requestId: first, mediaId: 'm1', ok: true, draft: draft(7, B) });
    expect(view.result.current.status).toBe('loading');
    answerGet('m1', draft(2, A));
    expect(view.result.current.segments).toEqual(A);
  });

  it('gives up with no_answer, and still takes the answer if it comes', () => {
    const view = open();
    advance(REQUEST_TIMEOUT_MS);
    expect(view.result.current.status).toBe('failed');
    expect(view.result.current.loadCode).toBe('no_answer');
    answerGet('m1', draft(1, A));
    expect(view.result.current.status).toBe('ready');
    expect(view.result.current.segments).toEqual(A);
  });

  it('does not take a draft that is not well formed', () => {
    const view = open();
    answerGet('m1', { revision: 1, segments: [{ start: 'x', end: 2 }] });
    expect(view.result.current.status).toBe('failed');
  });
});

describe('saving the draft', () => {
  it('holds a series of edits back and sends one save with the last, then bases the next on the revision it got', () => {
    const view = open();
    answerGet('m1', draft(4, A));
    act(() => view.result.current.edit([{ start: 11, end: 20 }]));
    advance(SAVE_DEBOUNCE_MS - 100);
    act(() => view.result.current.edit([{ start: 12, end: 20 }]));
    advance(SAVE_DEBOUNCE_MS - 100);
    act(() => view.result.current.edit([{ start: 13, end: 20 }]));
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(view.result.current.saveState).toBe('pending');
    advance(SAVE_DEBOUNCE_MS);
    expect(sent('EditDraftSave')).toHaveLength(1);
    expect(last('EditDraftSave').data).toMatchObject({ mediaId: 'm1', baseRevision: 4, segments: [{ start: 13, end: 20 }] });
    expect(last('EditDraftSave').data.mode).toBeUndefined();
    expect(view.result.current.saveState).toBe('saving');
    answerSave('m1', { ok: true, applied: true, draft: draft(5, [{ start: 13, end: 20 }]) });
    expect(view.result.current.saveState).toBe('idle');
    act(() => view.result.current.edit(B));
    advance(SAVE_DEBOUNCE_MS);
    expect(last('EditDraftSave').data.baseRevision).toBe(5);
  });

  it('holds an edit made while a save is in flight and sends it, on the new revision, when the answer comes', () => {
    const view = open();
    answerGet('m1', draft(1, A));
    act(() => view.result.current.edit(B));
    advance(SAVE_DEBOUNCE_MS);
    act(() => view.result.current.edit([{ start: 1, end: 2 }]));
    advance(SAVE_DEBOUNCE_MS * 3);
    expect(sent('EditDraftSave')).toHaveLength(1);
    answerSave('m1', { ok: true, applied: true, draft: draft(2, B) });
    expect(sent('EditDraftSave')).toHaveLength(2);
    expect(last('EditDraftSave').data).toMatchObject({ baseRevision: 2, segments: [{ start: 1, end: 2 }] });
    answerSave('m1', { ok: true, applied: true, draft: draft(3, [{ start: 1, end: 2 }]) });
    expect(view.result.current.saveState).toBe('idle');
    expect(view.result.current.segments).toEqual([{ start: 1, end: 2 }]);
  });

  it('does not take the answer of another request, nor a repeated one, for the one in flight', () => {
    const view = open();
    answerGet('m1', draft(1, A));
    act(() => view.result.current.edit(B));
    advance(SAVE_DEBOUNCE_MS);
    deliver('EditDraftSaved', { requestId: 'other', mediaId: 'm1', ok: true, applied: true, draft: draft(9, B) });
    deliver('EditDraftSaved', { mediaId: 'm1', ok: true, applied: true, draft: draft(9, B) });
    expect(view.result.current.saveState).toBe('saving');
    const { requestId } = last('EditDraftSave').data;
    deliver('EditDraftSaved', { requestId, mediaId: 'm1', ok: true, applied: true, draft: draft(2, B) });
    // the same answer again changes nothing
    deliver('EditDraftSaved', { requestId, mediaId: 'm1', ok: false, code: 'write_failed', applied: false });
    expect(view.result.current.saveState).toBe('idle');
    act(() => view.result.current.edit(A));
    advance(SAVE_DEBOUNCE_MS);
    expect(last('EditDraftSave').data.baseRevision).toBe(2);
  });

  it('saves an empty list when the last clip is deleted, and nothing when there was never a draft', () => {
    const view = open();
    answerGet('m1', draft(2, A));
    act(() => view.result.current.edit([]));
    advance(SAVE_DEBOUNCE_MS);
    expect(last('EditDraftSave').data).toMatchObject({ baseRevision: 2, segments: [] });
    answerSave('m1', { ok: true, applied: true, draft: draft(3, []) });
    expect(view.result.current.saveState).toBe('idle');

    posted.length = 0;
    const other = open('m2');
    answerGet('m2');
    act(() => other.result.current.edit([]));
    advance(SAVE_DEBOUNCE_MS);
    expect(sent('EditDraftSave')).toHaveLength(0);
  });

  it('keeps the change on a failure, says so, and sends again when asked', () => {
    const view = open();
    answerGet('m1', draft(1, A));
    act(() => view.result.current.edit(B));
    advance(SAVE_DEBOUNCE_MS);
    answerSave('m1', { ok: false, code: 'write_failed', applied: false });
    expect(view.result.current.saveState).toBe('failed');
    expect(view.result.current.saveCode).toBe('write_failed');
    expect(view.result.current.segments).toEqual(B);
    advance(60_000);
    expect(sent('EditDraftSave')).toHaveLength(1); // no loop of retries
    act(() => view.result.current.retry());
    expect(sent('EditDraftSave')).toHaveLength(2);
    expect(last('EditDraftSave').data).toMatchObject({ baseRevision: 1, segments: B });
    answerSave('m1', { ok: true, applied: true, draft: draft(2, B) });
    expect(view.result.current.saveState).toBe('idle');
  });

  it('gives up on a save with no answer, keeps the change, and a conflict with the same segments is no loss', () => {
    const view = open();
    answerGet('m1', draft(1, A));
    act(() => view.result.current.edit(B));
    advance(SAVE_DEBOUNCE_MS);
    advance(REQUEST_TIMEOUT_MS);
    expect(view.result.current.saveState).toBe('failed');
    expect(view.result.current.saveCode).toBe('no_answer');
    act(() => view.result.current.retry());
    expect(sent('EditDraftSave')).toHaveLength(2);
    // the host had applied the first one: the second meets a conflict and the draft it holds is what the user has
    answerSave('m1', { ok: false, code: 'revision_conflict', applied: false, draft: draft(2, B) });
    expect(view.result.current.saveState).toBe('idle');
    expect(view.result.current.conflict).toBeNull();
    expect(view.result.current.segments).toEqual(B);
  });
});

describe('a conflict', () => {
  function conflicted() {
    const view = open();
    answerGet('m1', draft(1, A));
    act(() => view.result.current.edit(B));
    advance(SAVE_DEBOUNCE_MS);
    answerSave('m1', { ok: false, code: 'revision_conflict', applied: false, draft: draft(5, [{ start: 1, end: 2 }]) });
    return view;
  }

  it('overwrites nothing: the user keeps theirs or takes the saved one', () => {
    const view = conflicted();
    expect(view.result.current.saveState).toBe('conflict');
    expect(view.result.current.conflict).toEqual([{ start: 1, end: 2 }]);
    expect(view.result.current.segments).toEqual(B);
    advance(60_000);
    act(() => view.result.current.edit([{ start: 3, end: 4 }]));
    advance(SAVE_DEBOUNCE_MS * 2);
    expect(sent('EditDraftSave')).toHaveLength(1); // nothing goes while the user has not chosen
    expect(view.result.current.segments).toEqual([{ start: 3, end: 4 }]);
  });

  it('keeping theirs sends their segments on the revision of the host', () => {
    const view = conflicted();
    act(() => view.result.current.keepMine());
    expect(last('EditDraftSave').data).toMatchObject({ baseRevision: 5, segments: B });
    answerSave('m1', { ok: true, applied: true, draft: draft(6, B) });
    expect(view.result.current.saveState).toBe('idle');
    expect(view.result.current.conflict).toBeNull();
  });

  it('taking the saved one replaces theirs, shows it again, and sends nothing', () => {
    const view = conflicted();
    const before = view.result.current.generation;
    act(() => view.result.current.useHost());
    expect(view.result.current.segments).toEqual([{ start: 1, end: 2 }]);
    expect(view.result.current.generation).toBeGreaterThan(before);
    expect(view.result.current.saveState).toBe('idle');
    advance(SAVE_DEBOUNCE_MS * 2);
    expect(sent('EditDraftSave')).toHaveLength(1);
  });

  it('is told when the changes made while the draft could not be read differ from what is then read', () => {
    const view = open();
    deliver('EditDraft', { requestId: last('EditDraftGet').data.requestId, mediaId: 'm1', ok: false, code: 'unexpected' });
    act(() => view.result.current.edit(B));
    act(() => view.result.current.retry());
    answerGet('m1', draft(4, A));
    expect(view.result.current.saveState).toBe('conflict');
    expect(view.result.current.segments).toEqual(B);
    expect(view.result.current.conflict).toEqual(A);
    expect(sent('EditDraftSave')).toHaveLength(0);
  });
});

describe('leaving and coming back', () => {
  it('sends what is waiting when the player is closed, and applies the answer with nobody watching', () => {
    const view = open();
    answerGet('m1', draft(1, A));
    act(() => view.result.current.edit(B));
    view.unmount();
    expect(sent('EditDraftSave')).toHaveLength(1);
    expect(last('EditDraftSave').data).toMatchObject({ baseRevision: 1, segments: B });
    answerSave('m1', { ok: true, applied: true, draft: draft(2, B) });
    // opened again: nothing waits, so it reads the host
    const again = open();
    expect(sent('EditDraftGet')).toHaveLength(2);
    answerGet('m1', draft(2, B));
    expect(again.result.current.segments).toEqual(B);
  });

  it('does not lose a change that has not reached the host: opening again keeps it and the save goes on', () => {
    const view = open();
    answerGet('m1', draft(1, A));
    act(() => view.result.current.edit(B));
    view.unmount();
    const again = open();
    expect(sent('EditDraftGet')).toHaveLength(1);
    expect(again.result.current.segments).toEqual(B);
    expect(again.result.current.saveState).toBe('saving');
    answerSave('m1', { ok: true, applied: true, draft: draft(2, B) });
    expect(again.result.current.saveState).toBe('idle');
  });

  it('keeps a change that failed to save when the player is opened again, and sends it again', () => {
    const view = open();
    answerGet('m1', draft(1, A));
    act(() => view.result.current.edit(B));
    advance(SAVE_DEBOUNCE_MS);
    answerSave('m1', { ok: false, code: 'write_failed', applied: false });
    view.unmount();
    const again = open();
    expect(again.result.current.segments).toEqual(B);
    expect(sent('EditDraftSave')).toHaveLength(2);
    expect(last('EditDraftSave').data.segments).toEqual(B);
  });

  it('keeps the drafts of two videos apart', () => {
    const one = open('m1');
    const two = open('m2');
    deliver('EditDraft', { requestId: sent('EditDraftGet')[0].data.requestId, mediaId: 'm1', ok: true, draft: draft(1, A) });
    deliver('EditDraft', { requestId: sent('EditDraftGet')[1].data.requestId, mediaId: 'm2', ok: true, draft: draft(8, B) });
    act(() => one.result.current.edit(B));
    advance(SAVE_DEBOUNCE_MS);
    expect(last('EditDraftSave').data).toMatchObject({ mediaId: 'm1', baseRevision: 1 });
    expect(two.result.current.segments).toEqual(B);
    expect(two.result.current.saveState).toBe('idle');
  });
});

describe('a reference', () => {
  it('keeps its draft in the browser by media id and says nothing to the host', () => {
    const view = open('r1', true);
    expect(view.result.current.status).toBe('ready');
    act(() => view.result.current.edit(A));
    act(() => view.result.current.edit([]));
    act(() => view.result.current.edit(B));
    advance(60_000);
    expect(posted).toEqual([]);
    expect(JSON.parse(localStorage.getItem(LOCAL_KEY)!)).toEqual({ r1: { version: 1, segments: B } });
    view.unmount();
    expect(open('r1', true).result.current.segments).toEqual(B);
  });

  it('keeps an emptied draft emptied', () => {
    const view = open('r1', true);
    act(() => view.result.current.edit(A));
    act(() => view.result.current.edit([]));
    view.unmount();
    expect(open('r1', true).result.current.segments).toEqual([]);
    expect(JSON.parse(localStorage.getItem(LOCAL_KEY)!).r1.segments).toEqual([]);
  });
});

describe('moving the old local draft to the host', () => {
  const legacy = (clips: any) =>
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips }, '/y.mp4': { clips: [{ id: 1, start: 5, duration: 5 }] } }));
  const entry = (key: string) => JSON.parse(localStorage.getItem('videoMetadata')!)[key];
  const OLD = [{ id: 1, start: 10, duration: 20 }, { id: 2, start: 50, duration: 10 }];
  const OLD_SECONDS = [{ start: 20, end: 60 }, { start: 100, end: 120 }]; // of a video of 200 s

  it('sends it once as ifAbsent, in seconds, with no base revision, and clears only that entry when the host says ok', () => {
    legacy(OLD);
    const view = open();
    answerGet('m1');
    offerChecked(view, readLegacyClips('/x.mp4')!);
    expect(sent('EditDraftSave')).toHaveLength(1);
    expect(last('EditDraftSave').data).toEqual({ requestId: expect.any(String), mediaId: 'm1', mode: 'ifAbsent', segments: OLD_SECONDS });
    expect(view.result.current.segments).toEqual(OLD_SECONDS);
    expect(entry('/x.mp4')).toBeDefined();
    answerSave('m1', { ok: true, applied: true, draft: draft(1, OLD_SECONDS) });
    expect(entry('/x.mp4')).toBeUndefined();
    expect(entry('/y.mp4')).toBeDefined();
    expect(view.result.current.saveState).toBe('idle');
    // offered again: nothing is sent
    offerChecked(view, OLD);
    expect(sent('EditDraftSave')).toHaveLength(1);
  });

  it('keeps the old entry when the host refuses or does not answer, and shows the clips meanwhile', () => {
    legacy(OLD);
    const view = open();
    answerGet('m1');
    offerChecked(view, OLD);
    answerSave('m1', { ok: false, code: 'invalid_segments', applied: false });
    expect(entry('/x.mp4')).toBeDefined();
    expect(view.result.current.saveState).toBe('failed');
    expect(view.result.current.segments).toEqual(OLD_SECONDS);
    act(() => view.result.current.retry());
    expect(last('EditDraftSave').data.mode).toBe('ifAbsent');
    advance(REQUEST_TIMEOUT_MS);
    expect(entry('/x.mp4')).toBeDefined();
  });

  it('never overwrites a draft the host already has: it takes the one of the host and then clears the old entry', () => {
    legacy(OLD);
    const view = open();
    answerGet('m1');
    offerChecked(view, OLD);
    // the host got a draft in between: ifAbsent does not write and answers with it
    answerSave('m1', { ok: true, applied: false, draft: draft(3, B) });
    expect(view.result.current.segments).toEqual(B);
    expect(view.result.current.saveState).toBe('idle');
    expect(entry('/x.mp4')).toBeUndefined();
    expect(sent('EditDraftSave')).toHaveLength(1);
  });

  it('sends nothing when the host holds a draft, even an empty one, and clears the old entry as confirmed', () => {
    legacy(OLD);
    const view = open();
    answerGet('m1', draft(2, []));
    offerChecked(view, OLD);
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(view.result.current.segments).toEqual([]);
    expect(entry('/x.mp4')).toBeUndefined();
    expect(entry('/y.mp4')).toBeDefined();
  });

  it('clears an old entry with no clips, and leaves one that holds no valid cut where it is', () => {
    legacy([]);
    let view = open();
    answerGet('m1');
    offerChecked(view, []);
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(entry('/x.mp4')).toBeUndefined();

    legacy([{ id: 1, start: 99, duration: 0 }]);
    resetDraftsForTests();
    posted.length = 0;
    view = open();
    answerGet('m1');
    offerChecked(view, [{ start: 99, duration: 0 }]);
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(entry('/x.mp4')).toBeDefined();
  });

  it('reads an old entry only when it is shaped like one', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/a.mp4': { clips: 'x' }, '/b.mp4': { clips: [{ start: 'a' }] }, '/c.mp4': {} }));
    expect(readLegacyClips('/a.mp4')).toBeNull();
    expect(readLegacyClips('/b.mp4')).toBeNull();
    expect(readLegacyClips('/c.mp4')).toBeNull();
    expect(readLegacyClips('/none.mp4')).toBeNull();
    localStorage.setItem('videoMetadata', 'not json');
    expect(readLegacyClips('/a.mp4')).toBeNull();
  });

  it('moves the old draft of a reference to the browser by media id, and never to the host', () => {
    legacy(OLD);
    const view = open('r1', true);
    offerChecked(view, OLD, undefined, 'r1');
    expect(posted.map((p) => p.message)).toEqual(['EditDraftLegacyCheck']);
    expect(JSON.parse(localStorage.getItem(LOCAL_KEY)!).r1.segments).toEqual(OLD_SECONDS);
    expect(view.result.current.segments).toEqual(OLD_SECONDS);
    expect(entry('/x.mp4')).toBeUndefined();
  });

  it('does not overwrite the draft a reference already has in the browser', () => {
    localStorage.setItem(LOCAL_KEY, JSON.stringify({ r1: { version: 1, segments: B } }));
    legacy(OLD);
    const view = open('r1', true);
    offerChecked(view, OLD, undefined, 'r1');
    expect(view.result.current.segments).toEqual(B);
    expect(entry('/x.mp4')).toBeUndefined();
  });
});

describe('the old draft is moved only when the host says its name is the video\'s alone', () => {
  const OLD = [{ id: 1, start: 10, duration: 20 }];
  const legacy = () => localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: OLD } }));
  const entry = () => JSON.parse(localStorage.getItem('videoMetadata')!)['/x.mp4'];

  it('asks by media id and the bare name, nothing else, and sends nothing to save before the answer', () => {
    legacy();
    const view = open();
    answerGet('m1');
    offerChecked(view, OLD, null);
    expect(sent('EditDraftLegacyCheck')).toHaveLength(1);
    expect(last('EditDraftLegacyCheck').data).toEqual({ requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/), mediaId: 'm1', legacyName: 'x.mp4' });
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(view.result.current.segments).toEqual([]);
    expect(entry()).toBeDefined();
  });

  it.each([
    ['not unique', { ok: true, unique: false }],
    ['a failure', { ok: false, code: 'unexpected', unique: false }],
    ['an unknown media', { ok: false, code: 'unknown_media', unique: false }],
    ['no flag', { ok: true }],
  ])('keeps the old entry untouched and the timeline empty when the host says %s', (_, answer) => {
    legacy();
    const view = open();
    answerGet('m1');
    offerChecked(view, OLD, answer);
    advance(SAVE_DEBOUNCE_MS * 4);
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(view.result.current.segments).toEqual([]);
    expect(entry()).toEqual({ clips: OLD });
  });

  it('does not clear the old entry because the host holds a draft of this media when the name is not unique', () => {
    legacy();
    const view = open();
    answerGet('m1', { version: 1, revision: 2, segments: [{ start: 1, end: 2 }] });
    offerChecked(view, OLD, { ok: true, unique: false });
    expect(entry()).toEqual({ clips: OLD });
  });

  it('keeps the old entry and moves nothing when the host does not answer, and asks again when the video is opened again', () => {
    legacy();
    let view = open();
    answerGet('m1');
    offerChecked(view, OLD, null);
    advance(REQUEST_TIMEOUT_MS);
    // a late answer is of a request that is gone
    answerLegacy('m1');
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(entry()).toEqual({ clips: OLD });
    offerChecked(view, OLD, null);
    expect(sent('EditDraftLegacyCheck')).toHaveLength(2);
  });

  it('does not take an answer of another request', () => {
    legacy();
    const view = open();
    answerGet('m1');
    offerChecked(view, OLD, null);
    deliver('EditDraftLegacy', { requestId: 'other', mediaId: 'm1', ok: true, unique: true });
    deliver('EditDraftLegacy', { mediaId: 'm1', ok: true, unique: true });
    expect(sent('EditDraftSave')).toHaveLength(0);
  });

  it('does not move a draft over what the user did while the host was asked', () => {
    legacy();
    const view = open();
    answerGet('m1');
    offerChecked(view, OLD, null);
    act(() => view.result.current.edit([{ start: 1, end: 2 }]));
    answerLegacy('m1');
    expect(view.result.current.segments).toEqual([{ start: 1, end: 2 }]);
    advance(SAVE_DEBOUNCE_MS);
    expect(last('EditDraftSave').data).not.toHaveProperty('mode');
    expect(entry()).toEqual({ clips: OLD });
  });

  it('does not ask for a name that is not a bare file name', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/a/b.mp4': { clips: OLD }, '/..\\x.mp4': { clips: OLD }, '/':{ clips: OLD }, ['/' + 'n'.repeat(300)]: { clips: OLD } }));
    const view = open();
    answerGet('m1');
    for (const key of ['/a/b.mp4', '/..\\x.mp4', '/', '/' + 'n'.repeat(300), 'x.mp4']) act(() => view.result.current.offerLegacy(key, OLD, 200));
    expect(sent('EditDraftLegacyCheck')).toHaveLength(0);
  });

  it('asks about a reference too, and moves nothing to the host', () => {
    legacy();
    const view = open('r1', true);
    offerChecked(view, OLD, { ok: true, unique: false }, 'r1');
    expect(JSON.parse(localStorage.getItem(LOCAL_KEY) || '{}')).toEqual({});
    expect(entry()).toEqual({ clips: OLD });
    expect(sent('EditDraftSave')).toHaveLength(0);
  });
});
