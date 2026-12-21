import { act, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, useHistory } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
const listeners: ((e: Event) => void)[] = [];
vi.mock('../helpers/messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data: JSON.parse(JSON.stringify(data ?? null)) }),
  addEventListener: (_: string, handler: (e: Event) => void) => listeners.push(handler),
  removeEventListener: (_: string, handler: (e: Event) => void) => {
    const i = listeners.indexOf(handler);
    if (i >= 0) listeners.splice(i, 1);
  },
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string) => key, i18n: { language: 'en' } }),
}));

import Player from './Player';
import { ContextMenuContext } from '../Contexts';
import { LOCAL_KEY, REQUEST_TIMEOUT_MS, SAVE_DEBOUNCE_MS, resetDraftsForTests } from '../helpers/libraryDraft';
import { resetExportsForTests } from '../helpers/libraryExport';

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

const video = (over: Partial<Video>): Video =>
  ({ game: 'G', fileName: 'x.mp4', size: 1, date: '2026-01-01T00:00:00', thumbnail: '', folder: 'http://srv/media/T', metadata: { duration: 100, fps: 30 }, ...over }) as Video;
const reference = (id: string) => video({ id, external: true, imported: true, mediaUrl: `http://srv/media/T/.ext/m/${id}/x.mp4`, folder: '' });

// a video of 100 seconds: 10s..30s and 50s..60s
const SEGMENTS = [{ start: 10, end: 30 }, { start: 50, end: 60 }];
const draft = (revision: number, segments: any[]) => ({ version: 1, revision, segments });
// the old drafts are in percentages of the duration
const OLD = [{ id: 1, start: 10, duration: 20 }, { id: 2, start: 50, duration: 10 }];

let menu: ContextMenuItem[] = [];
function play(url: string, videos: Video[]) {
  const view = render(
    <ContextMenuContext.Provider value={{ setItems: (items) => (menu = items), setPosition: () => {} }}>
      <MemoryRouter initialEntries={[url]}>
        <Route exact path='/player/:game/:video/:videoType'>
          <Player videos={videos} />
        </Route>
      </MemoryRouter>
    </ContextMenuContext.Provider>,
  );
  fireEvent.loadedMetadata(document.querySelector('video')!);
  return view;
}
// the host answers the read of the draft of a video
const answerGet = (mediaId: string, d?: any) => deliver('EditDraft', { requestId: last('EditDraftGet').data.requestId, mediaId, ok: true, draft: d });
// the host says whether the name of an old draft is this video's alone, in the whole library
const answerLegacy = (mediaId: string, unique = true) =>
  deliver('EditDraftLegacy', { requestId: last('EditDraftLegacyCheck').data.requestId, mediaId, ok: true, unique });
const answerSave = (mediaId: string, body: any) => deliver('EditDraftSaved', { requestId: last('EditDraftSave').data.requestId, mediaId, ...body });
const clipBoxes = () => [...document.querySelectorAll<HTMLElement>('[data-index]')];
// the user deletes the clip at `index` from the menu of the right button
function deleteClip(index: number) {
  fireEvent.mouseDown(clipBoxes()[index].querySelector('[data-side="left"]')!, { button: 2 });
  act(() => menu[0].onClick!());
}
const legacyEntry = (key: string) => JSON.parse(localStorage.getItem('videoMetadata') || '{}')[key];

beforeEach(() => {
  vi.useFakeTimers();
  posted.length = 0;
  listeners.length = 0;
  menu = [];
  resetExportsForTests();
  resetDraftsForTests();
  Element.prototype.scrollIntoView = vi.fn();
  Object.defineProperty(HTMLMediaElement.prototype, 'duration', { configurable: true, get: () => 100 });
  HTMLMediaElement.prototype.play = vi.fn(() => Promise.resolve());
  HTMLMediaElement.prototype.pause = vi.fn();
});
afterEach(() => {
  resetExportsForTests();
  resetDraftsForTests();
  localStorage.clear();
  vi.useRealTimers();
});

describe('the cuts of the player come from the host', () => {
  it('reads the draft by media id, with nothing that names a file, and puts it on the timeline as clips', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    expect(sent('EditDraftGet')).toHaveLength(1);
    expect(last('EditDraftGet').data).toEqual({ requestId: expect.any(String), mediaId: 'a' });
    expect(clipBoxes()).toHaveLength(0);
    answerGet('a', draft(2, SEGMENTS));
    expect(clipBoxes().map((c) => [c.style.left, c.style.width])).toEqual([['10%', '20%'], ['50%', '10%']]);
    // what was read is not written back
    advance(SAVE_DEBOUNCE_MS * 4);
    expect(sent('EditDraftSave')).toEqual([]);
  });

  it('does not take an answer of another request for the one it asked', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    deliver('EditDraft', { requestId: 'nobody', mediaId: 'a', ok: true, draft: draft(2, SEGMENTS) });
    expect(clipBoxes()).toHaveLength(0);
    answerGet('a', draft(1, [{ start: 0, end: 10 }]));
    expect(clipBoxes()).toHaveLength(1);
  });

  it('saves an edit by media id on the revision it read, after a moment, once', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a', draft(2, SEGMENTS));
    deleteClip(1);
    expect(sent('EditDraftSave')).toHaveLength(0);
    advance(SAVE_DEBOUNCE_MS);
    expect(sent('EditDraftSave')).toHaveLength(1);
    expect(last('EditDraftSave').data).toEqual({ requestId: expect.any(String), mediaId: 'a', baseRevision: 2, segments: [SEGMENTS[0]] });
    expect(JSON.stringify(last('EditDraftSave').data)).not.toMatch(/videoPath|folder|x\.mp4|http|\/G\//);
    answerSave('a', { ok: true, applied: true, draft: draft(3, [SEGMENTS[0]]) });
    advance(SAVE_DEBOUNCE_MS * 4);
    expect(sent('EditDraftSave')).toHaveLength(1);
    // and nothing is written to the old place
    expect(localStorage.getItem('videoMetadata')).toBeNull();
  });

  it('persists the empty draft when the last clip is deleted', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a', draft(4, [SEGMENTS[0]]));
    deleteClip(0);
    expect(clipBoxes()).toHaveLength(0);
    advance(SAVE_DEBOUNCE_MS);
    expect(last('EditDraftSave').data).toMatchObject({ mediaId: 'a', baseRevision: 4, segments: [] });
  });

  it('sends what is waiting when the player is closed, and the answer is taken with the page gone', () => {
    const view = play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a', draft(2, SEGMENTS));
    deleteClip(0);
    view.unmount();
    expect(last('EditDraftSave').data).toMatchObject({ mediaId: 'a', baseRevision: 2, segments: [SEGMENTS[1]] });
    answerSave('a', { ok: true, applied: true, draft: draft(3, [SEGMENTS[1]]) });
    // opened again, the host's draft is what is shown
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a', draft(3, [SEGMENTS[1]]));
    expect(clipBoxes().map((c) => c.style.left)).toEqual(['50%']);
  });

  it('shows what could not be saved, keeps the clips, and tries again from the button', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a', draft(2, SEGMENTS));
    deleteClip(0);
    advance(SAVE_DEBOUNCE_MS);
    answerSave('a', { ok: false, code: 'write_failed', applied: false });
    expect(screen.getByTestId('draft-status').textContent).toContain('draftSaveFailed');
    expect(clipBoxes()).toHaveLength(1);
    fireEvent.click(screen.getByText('draftRetry'));
    expect(sent('EditDraftSave')).toHaveLength(2);
    expect(last('EditDraftSave').data).toMatchObject({ baseRevision: 2, segments: [SEGMENTS[1]] });
    answerSave('a', { ok: true, applied: true, draft: draft(3, [SEGMENTS[1]]) });
    expect(screen.queryByTestId('draft-status')).toBeNull();
  });

  it('shows a draft that could not be read, and reads it again from the button', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    advance(REQUEST_TIMEOUT_MS);
    expect(screen.getByTestId('draft-status').textContent).toContain('draftLoadFailed');
    fireEvent.click(screen.getByText('draftRetry'));
    expect(sent('EditDraftGet')).toHaveLength(2);
    answerGet('a', draft(1, SEGMENTS));
    expect(clipBoxes()).toHaveLength(2);
    expect(screen.queryByTestId('draft-status')).toBeNull();
  });

  it('on a conflict keeps the clips of the user until they choose, and keeping them sends them on the new revision', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a', draft(2, SEGMENTS));
    deleteClip(0);
    advance(SAVE_DEBOUNCE_MS);
    answerSave('a', { ok: false, code: 'revision_conflict', applied: false, draft: draft(5, [{ start: 70, end: 80 }]) });
    expect(screen.getByTestId('draft-status').textContent).toContain('draftConflict');
    expect(clipBoxes().map((c) => c.style.left)).toEqual(['50%']);
    fireEvent.click(screen.getByText('draftKeepMine'));
    expect(last('EditDraftSave').data).toMatchObject({ baseRevision: 5, segments: [SEGMENTS[1]] });
    answerSave('a', { ok: true, applied: true, draft: draft(6, [SEGMENTS[1]]) });
    expect(screen.queryByTestId('draft-status')).toBeNull();
  });

  it('on a conflict, taking the saved draft shows it and sends nothing', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a', draft(2, SEGMENTS));
    deleteClip(0);
    advance(SAVE_DEBOUNCE_MS);
    answerSave('a', { ok: false, code: 'revision_conflict', applied: false, draft: draft(5, [{ start: 70, end: 80 }]) });
    fireEvent.click(screen.getByText('draftUseSaved'));
    expect(clipBoxes().map((c) => c.style.left)).toEqual(['70%']);
    advance(SAVE_DEBOUNCE_MS * 4);
    expect(sent('EditDraftSave')).toHaveLength(1);
    expect(screen.queryByTestId('draft-status')).toBeNull();
  });
});

describe('moving the old drafts of the browser', () => {
  it('moves the draft of a video with an unambiguous name once, shows it, and clears only that entry after the host says ok', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: OLD }, '/other.mp4': { clips: OLD } }));
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' }), video({ id: 'o', fileName: 'other.mp4' })]);
    expect(sent('EditDraftSave')).toHaveLength(0);
    answerGet('a');
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(last('EditDraftLegacyCheck').data).toEqual({ requestId: expect.any(String), mediaId: 'a', legacyName: 'x.mp4' });
    expect(clipBoxes()).toHaveLength(0);
    answerLegacy('a');
    expect(sent('EditDraftSave')).toHaveLength(1);
    expect(last('EditDraftSave').data).toEqual({ requestId: expect.any(String), mediaId: 'a', mode: 'ifAbsent', segments: SEGMENTS });
    expect(clipBoxes().map((c) => c.style.left)).toEqual(['10%', '50%']);
    expect(legacyEntry('/x.mp4')).toBeDefined();
    answerSave('a', { ok: true, applied: true, draft: draft(1, SEGMENTS) });
    expect(legacyEntry('/x.mp4')).toBeUndefined();
    expect(legacyEntry('/other.mp4')).toBeDefined();
    advance(SAVE_DEBOUNCE_MS * 4);
    expect(sent('EditDraftSave')).toHaveLength(1);
  });

  it('keeps the old draft when the host fails, and the clips stay on the timeline', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: OLD } }));
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a');
    answerLegacy('a');
    answerSave('a', { ok: false, code: 'write_failed', applied: false });
    expect(legacyEntry('/x.mp4')).toBeDefined();
    expect(clipBoxes()).toHaveLength(2);
    expect(screen.getByTestId('draft-status').textContent).toContain('draftSaveFailed');
  });

  it('does not overwrite a draft of the host: it is the one shown, and the old entry is cleared as confirmed', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: OLD } }));
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a', draft(3, [{ start: 70, end: 80 }]));
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(clipBoxes().map((c) => c.style.left)).toEqual(['70%']);
    // the host holds a draft of this video, but the old entry is cleared only once the name is known to be this video's alone
    expect(legacyEntry('/x.mp4')).toBeDefined();
    answerLegacy('a');
    expect(legacyEntry('/x.mp4')).toBeUndefined();
  });

  it('does not move the draft of a name that two videos have, whichever is opened, and keeps it', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: OLD } }));
    const two = [video({ id: 'a', folder: 'http://srv/media/T1' }), video({ id: 'b', folder: 'http://srv/media/T2' })];
    play('/player/G/x.mp4/Clips?id=b', two);
    answerGet('b');
    advance(SAVE_DEBOUNCE_MS * 4);
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(sent('EditDraftLegacyCheck')).toHaveLength(0);
    expect(clipBoxes()).toHaveLength(0);
    expect(legacyEntry('/x.mp4')).toBeDefined();
  });

  it('does not move the draft of a video found only by part of its name', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: OLD } }));
    play('/player/G/x.mp4/Clips', [video({ id: 'a', fileName: 'xx.mp4.mkv' })]);
    answerGet('a');
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(legacyEntry('/x.mp4')).toBeDefined();
  });

  it('drops an old entry that holds no clips', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: [] } }));
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a');
    answerLegacy('a');
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(legacyEntry('/x.mp4')).toBeUndefined();
  });
});

describe('a reference', () => {
  it('reads and keeps its cuts in the browser by media id, says nothing about them to the host and writes nothing to the old place', () => {
    localStorage.setItem(LOCAL_KEY, JSON.stringify({ r1: { version: 1, segments: SEGMENTS } }));
    play('/player/G/x.mp4/Clips?id=r1', [reference('r1')]);
    expect(clipBoxes()).toHaveLength(2);
    deleteClip(0);
    deleteClip(0);
    advance(SAVE_DEBOUNCE_MS * 4);
    // the only thing said is the read of the audio tracks, which writes nothing
    expect(posted.map((p) => p.message)).toEqual(['MediaStreams']);
    expect(JSON.parse(localStorage.getItem(LOCAL_KEY)!)).toEqual({ r1: { version: 1, segments: [] } });
    expect(localStorage.getItem('videoMetadata')).toBeNull();
  });

  it('keeps the old draft of an unambiguous name as the draft of the reference, in the browser', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: OLD } }));
    play('/player/G/x.mp4/Clips?id=r1', [reference('r1')]);
    expect(clipBoxes()).toHaveLength(0);
    expect(legacyEntry('/x.mp4')).toBeDefined();
    answerLegacy('r1');
    expect(clipBoxes().map((c) => c.style.left)).toEqual(['10%', '50%']);
    expect(posted.map((p) => p.message).filter((m) => m !== 'MediaStreams')).toEqual(['EditDraftLegacyCheck']);
    expect(JSON.parse(localStorage.getItem(LOCAL_KEY)!).r1.segments).toEqual(SEGMENTS);
    expect(legacyEntry('/x.mp4')).toBeUndefined();
  });

  it('keeps the drafts of two references with one name apart', () => {
    localStorage.setItem(LOCAL_KEY, JSON.stringify({ r1: { version: 1, segments: SEGMENTS }, r2: { version: 1, segments: [{ start: 1, end: 2 }] } }));
    play('/player/G/x.mp4/Clips?id=r2', [reference('r1'), reference('r2')]);
    expect(clipBoxes().map((c) => c.style.left)).toEqual(['1%']);
  });
});

describe('the old draft is moved only when the host says the name is this video\'s alone', () => {
  it('moves nothing when the page sees one video of that name but the host knows of another (another game, outside the list the page holds)', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: OLD } }));
    // the list of the page holds only this game: the page cannot see the x.mp4 of the other
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a');
    answerLegacy('a', false);
    advance(SAVE_DEBOUNCE_MS * 4);
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(clipBoxes()).toHaveLength(0);
    expect(legacyEntry('/x.mp4')).toEqual({ clips: OLD });
  });

  it('keeps the old draft through the user\'s own edit and save when the name was not unique', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: OLD } }));
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a', draft(2, SEGMENTS));
    answerLegacy('a', false);
    deleteClip(0);
    advance(SAVE_DEBOUNCE_MS);
    answerSave('a', { ok: true, applied: true, draft: draft(3, [SEGMENTS[1]]) });
    expect(last('EditDraftSave').data).not.toHaveProperty('mode');
    expect(legacyEntry('/x.mp4')).toEqual({ clips: OLD });
  });

  it('keeps the old draft when the host does not answer the question', () => {
    localStorage.setItem('videoMetadata', JSON.stringify({ '/x.mp4': { clips: OLD } }));
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a');
    advance(REQUEST_TIMEOUT_MS);
    expect(sent('EditDraftSave')).toHaveLength(0);
    expect(legacyEntry('/x.mp4')).toEqual({ clips: OLD });
  });
});

describe('what the draft puts on the timeline is not taken for an edit of the user', () => {
  it('writes nothing back when the draft is read, on leaving the page or on pagehide', () => {
    const view = play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    answerGet('a', draft(2, SEGMENTS));
    expect(clipBoxes()).toHaveLength(2);
    act(() => {
      window.dispatchEvent(new Event('pagehide'));
    });
    view.unmount();
    advance(SAVE_DEBOUNCE_MS * 4);
    expect(sent('EditDraftSave')).toEqual([]);
  });

  it('writes nothing back when the draft is empty or could not be read, on leaving the page or on pagehide', () => {
    const view = play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    act(() => {
      window.dispatchEvent(new Event('pagehide'));
    });
    answerGet('a', draft(2, []));
    act(() => {
      window.dispatchEvent(new Event('pagehide'));
    });
    view.unmount();
    expect(sent('EditDraftSave')).toEqual([]);

    posted.length = 0;
    resetDraftsForTests();
    const failed = play('/player/G/x.mp4/Clips?id=b', [video({ id: 'b' })]);
    advance(REQUEST_TIMEOUT_MS);
    act(() => {
      window.dispatchEvent(new Event('pagehide'));
    });
    failed.unmount();
    expect(sent('EditDraftSave')).toEqual([]);
  });

  it('does not save the empty timeline over a draft that arrives after the player was told to leave', () => {
    const view = play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    act(() => {
      window.dispatchEvent(new Event('pagehide'));
    });
    answerGet('a', draft(2, SEGMENTS));
    view.unmount();
    advance(SAVE_DEBOUNCE_MS * 4);
    expect(sent('EditDraftSave')).toEqual([]);
  });

  it('reads the draft of a reference without rewriting it', () => {
    const stored = { r1: { version: 1, segments: SEGMENTS } };
    localStorage.setItem(LOCAL_KEY, JSON.stringify(stored));
    const view = play('/player/G/x.mp4/Clips?id=r1', [reference('r1')]);
    act(() => {
      window.dispatchEvent(new Event('pagehide'));
    });
    view.unmount();
    expect(localStorage.getItem(LOCAL_KEY)).toBe(JSON.stringify(stored));
  });
});

describe('going from one video to another', () => {
  it('puts the draft of the next video on the timeline by the next video\'s length, not by the last one\'s', () => {
    localStorage.setItem(LOCAL_KEY, JSON.stringify({ r1: { version: 1, segments: SEGMENTS }, r2: { version: 1, segments: [{ start: 10, end: 20 }] } }));
    let length = 100;
    Object.defineProperty(HTMLMediaElement.prototype, 'duration', { configurable: true, get: () => length });
    let go: (url: string) => void = () => {};
    const Go = () => {
      const history = useHistory();
      go = (url) => history.push(url);
      return null;
    };
    render(
      <ContextMenuContext.Provider value={{ setItems: (items) => (menu = items), setPosition: () => {} }}>
        <MemoryRouter initialEntries={['/player/G/x.mp4/Clips?id=r1']}>
          <Go />
          <Route exact path='/player/:game/:video/:videoType'>
            <Player videos={[reference('r1'), reference('r2')]} />
          </Route>
        </MemoryRouter>
      </ContextMenuContext.Provider>,
    );
    fireEvent.loadedMetadata(document.querySelector('video')!);
    expect(clipBoxes().map((c) => c.style.left)).toEqual(['10%', '50%']);

    length = 200;
    act(() => go('/player/G/x.mp4/Clips?id=r2'));
    fireEvent.loadedMetadata(document.querySelector('video')!);
    // 10s..20s of 200 s
    expect(clipBoxes().map((c) => [c.style.left, c.style.width])).toEqual([['5%', '5%']]);
    expect(JSON.parse(localStorage.getItem(LOCAL_KEY)!)).toEqual({ r1: { version: 1, segments: SEGMENTS }, r2: { version: 1, segments: [{ start: 10, end: 20 }] } });
  });
});
