import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { Route, Router } from 'react-router-dom';
import { createMemoryHistory } from 'history';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import en from '../internationalization/locales/en.json';
import pt from '../internationalization/locales/pt.json';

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
vi.mock('react-i18next', () => ({ useTranslation: () => ({ t: (key: string, o?: any) => (o ? `${key}${JSON.stringify(o)}` : key) }) }));

import { Editor, EditorProjects } from './Editor';
import { SAVE_AFTER_MS, resetProjectsForTests } from '../helpers/montageSession';
import { resetExportsForTests } from '../helpers/libraryExport';

const A = 'a'.repeat(32);
const B = 'b'.repeat(32);
const deliver = (message: string, body: any) => act(() => listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event)));
const sent = (message: string) => posted.filter((p) => p.message === message);
const last = (message: string) => sent(message)[sent(message).length - 1].data;
const item = (id: string, over: any = {}) => ({ id, kind: 'Session', game: 'My #1 Game', fileName: `${id[0]}-ses.mp4`, capturedAt: '2026-12-01T00:00:00Z', size: 1, durationSec: 60, state: 'ok', folder: 'http://media', thumbnail: 't.jpg', tags: [], badges: [], ...over });
const slide = (name: string, value: string) => fireEvent.change(screen.getByRole('slider', { name }), { target: { value } });
const streams = (list: any[]) => deliver('MediaStreams', { requestId: last('MediaStreams').requestId, mediaId: last('MediaStreams').mediaId, ok: true, durationSec: 60, hasVideo: true, streams: list });
const project = (over: any = {}) => ({ version: 1, id: 'p1', revision: 4, name: 'Best', height: 1080, clips: [{ mediaId: A, start: 0, end: 10 }, { mediaId: B, start: 5, end: 7 }, { mediaId: A, start: 20, end: 25 }], ...over });
const button = (name: string) => screen.getByRole('button', { name }) as HTMLButtonElement;
const strip = () => within(screen.getByRole('list', { name: 'editorClips' })).queryAllByRole('listitem').map((li) => li.textContent!.replace(/^.*?(\d+\. )/, '$1'));

// jsdom plays nothing: the test moves the clocks, and says when a frame is drawn
interface Fake { time: number; paused: boolean; volume: number }
const fakes = new Map<HTMLMediaElement, Fake>();
const fake = (el: HTMLMediaElement) => {
  if (!fakes.has(el)) fakes.set(el, { time: 0, paused: true, volume: 1 });
  return fakes.get(el)!;
};
let frames: FrameRequestCallback[] = [];
const draw = () => act(() => frames.splice(0).forEach((f) => f(0)));
const video = (i: number) => screen.getByTestId(`preview-${i}`) as HTMLVideoElement;
const visible = () => (video(0).className.includes('invisible') ? (video(1).className.includes('invisible') ? -1 : 1) : 0);

beforeEach(() => {
  vi.useFakeTimers();
  frames = [];
  fakes.clear();
  const proto = window.HTMLMediaElement.prototype;
  vi.spyOn(proto, 'currentTime', 'get').mockImplementation(function (this: HTMLMediaElement) { return fake(this).time; });
  vi.spyOn(proto, 'currentTime', 'set').mockImplementation(function (this: HTMLMediaElement, v: number) { fake(this).time = v; });
  vi.spyOn(proto, 'volume', 'get').mockImplementation(function (this: HTMLMediaElement) { return fake(this).volume; });
  vi.spyOn(proto, 'volume', 'set').mockImplementation(function (this: HTMLMediaElement, v: number) { fake(this).volume = v; });
  vi.spyOn(proto, 'paused', 'get').mockImplementation(function (this: HTMLMediaElement) { return fake(this).paused; });
  vi.spyOn(proto, 'readyState', 'get').mockReturnValue(4);
  vi.spyOn(proto, 'play').mockImplementation(function (this: HTMLMediaElement) { fake(this).paused = false; return Promise.resolve(); });
  vi.spyOn(proto, 'pause').mockImplementation(function (this: HTMLMediaElement) { fake(this).paused = true; });
  vi.stubGlobal('requestAnimationFrame', (f: FrameRequestCallback) => frames.push(f));
  vi.stubGlobal('cancelAnimationFrame', () => (frames = []));
});

afterEach(() => {
  resetProjectsForTests();
  resetExportsForTests();
  posted.length = 0;
  listeners.length = 0;
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

function open(over: any = {}, items = [item(A), item(B)]) {
  const history = createMemoryHistory({ initialEntries: ['/editor/p1'] });
  const view = render(
    <Router history={history as any}>
      <Route path='/editor/:id'>
        <Editor />
      </Route>
    </Router>,
  );
  deliver('Project', { requestId: last('ProjectGet').requestId, ok: true, recovered: false, project: project(over) });
  if (sent('LibraryQuery').length) deliver('LibraryPage', { requestId: last('LibraryQuery').requestId, items, total: items.length, facets: {} });
  return { history, ...view };
}
const saved = (revision: number, over: any = {}) => deliver('ProjectSaved', { requestId: last('ProjectSave').requestId, ok: true, project: { ...project(), ...last('ProjectSave'), revision }, ...over });
const wait = (ms = SAVE_AFTER_MS) => act(() => void vi.advanceTimersByTime(ms));

describe('the editor', () => {
  it('asks for the media of the project by id, missing ones included, and shows the excerpts in order', () => {
    open();
    expect(last('LibraryQuery')).toMatchObject({ ids: [A, B], states: expect.arrayContaining(['ok', 'missing', 'offline']) });
    expect(strip()).toEqual(['1. a-ses.mp40:10.0', '2. b-ses.mp40:02.0', '3. a-ses.mp40:05.0']);
    expect(video(0).src).toBe('http://media/My%20%231%20Game/a-ses.mp4');
    expect(screen.getByTestId('save-state').textContent).toBe('editorSave_saved');
    wait(5000);
    expect(sent('ProjectSave')).toHaveLength(0);
  });

  it('reorders, duplicates, removes and undoes, and saves once after the last change with the revision it read', () => {
    open();
    fireEvent.click(button('editorLater'));
    expect(strip().map((s) => s.slice(3, 4))).toEqual(['b', 'a', 'a']);
    fireEvent.click(button('editorDuplicate'));
    fireEvent.click(button('editorRemove'));
    expect(strip()).toHaveLength(3);
    fireEvent.keyDown(document, { key: 'z', ctrlKey: true });
    expect(strip()).toHaveLength(4);
    expect(sent('ProjectSave')).toHaveLength(0);
    wait();
    expect(sent('ProjectSave')).toHaveLength(1);
    expect(last('ProjectSave')).toMatchObject({ projectId: 'p1', baseRevision: 4, name: 'Best', height: 1080 });
    expect(last('ProjectSave').clips.map((c: any) => c.mediaId)).toEqual([B, A, A, A]);
    expect(Object.keys(last('ProjectSave').clips[0]).sort()).toEqual(['end', 'mediaId', 'start']);
    saved(5);
    expect(screen.getByTestId('save-state').textContent).toBe('editorSave_saved');
  });

  it('drops an excerpt on the place of another', () => {
    open();
    const items = () => within(screen.getByRole('list', { name: 'editorClips' })).getAllByRole('listitem');
    fireEvent.dragStart(items()[2]);
    fireEvent.dragOver(items()[0]);
    fireEvent.drop(items()[0]);
    expect(strip().map((s) => s.slice(-6))).toEqual(['0:05.0', '0:10.0', '0:02.0'].map((x) => x));
  });

  it('trims with the picture following the end that moves, and undoes the whole drag at once', () => {
    open();
    fireEvent.change(screen.getByRole('slider', { name: 'editorStart' }), { target: { value: '3' } });
    fireEvent.change(screen.getByRole('slider', { name: 'editorStart' }), { target: { value: '4' } });
    expect(video(0).currentTime).toBe(4);
    fireEvent.change(screen.getByRole('slider', { name: 'editorEnd' }), { target: { value: '30' } });
    expect(video(0).currentTime).toBeCloseTo(29.98);
    expect(strip()[0]).toContain('0:26.0');
    fireEvent.click(button('editorUndo'));
    fireEvent.click(button('editorUndo'));
    expect(strip()[0]).toContain('0:10.0');
    expect(button('editorUndo').disabled).toBe(true);
  });

  it('takes a typed time when it is confirmed', () => {
    open();
    const box = screen.getByRole('spinbutton', { name: 'editorEnd (s)' });
    fireEvent.change(box, { target: { value: '8.25' } });
    expect(strip()[0]).toContain('0:10.0');
    fireEvent.keyDown(box, { key: 'Enter' });
    expect(strip()[0]).toContain('0:08.2');
  });

  it('splits where the preview is', () => {
    open();
    fireEvent.change(screen.getByRole('slider', { name: 'editorPosition' }), { target: { value: '4' } });
    fireEvent.click(button('editorSplit'));
    expect(strip().map((s) => s.slice(-6))).toEqual(['0:04.0', '0:06.0', '0:02.0', '0:05.0']);
  });

  it('plays from one excerpt to the next on the other element, which was already waiting there, and stops at the end', () => {
    open();
    fireEvent.click(button('editorPlay'));
    expect([visible(), fake(video(0)).paused, fake(video(1)).paused]).toEqual([0, false, true]);
    expect([video(1).src, video(1).currentTime]).toEqual(['http://media/My%20%231%20Game/b-ses.mp4', 5]);
    fake(video(0)).time = 6;
    draw();
    expect((screen.getByRole('slider', { name: 'editorPosition' }) as HTMLInputElement).value).toBe('6');
    fake(video(0)).time = 9.99;
    draw();
    expect([visible(), fake(video(0)).paused, fake(video(1)).paused]).toEqual([1, true, false]);
    // the first one now waits on the third excerpt
    expect(video(0).currentTime).toBe(20);
    fake(video(1)).time = 7;
    draw();
    expect(visible()).toBe(0);
    fake(video(0)).time = 25;
    draw();
    expect(screen.queryByRole('button', { name: 'editorPlay' })).toBeTruthy();
    expect((screen.getByRole('slider', { name: 'editorPosition' }) as HTMLInputElement).value).toBe('17');
  });

  it('dissolves one excerpt into the next, which goes on from where it is', () => {
    open({ clips: [{ mediaId: A, start: 0, end: 10, fade: 1 }, { mediaId: B, start: 5, end: 9, tracks: [{ index: 0, volume: 0.5 }] }] });
    expect(screen.getByText('0:00.0 / 0:13.0')).toBeTruthy();
    fireEvent.click(button('editorPlay'));
    fake(video(0)).time = 9.5;
    draw();
    expect([visible(), fake(video(0)).paused, fake(video(1)).paused, video(1).currentTime]).toEqual([0, false, false, 5.5]);
    expect([video(1).style.visibility, video(1).style.opacity]).toEqual(['visible', '0.5']);
    expect(video(0).volume).toBeCloseTo(0.707, 2);
    expect(video(1).volume).toBeCloseTo(0.354, 2);
    fake(video(0)).time = 10;
    fake(video(1)).time = 6;
    draw();
    expect([visible(), fake(video(0)).paused, video(1).currentTime, video(1).volume, video(1).style.opacity]).toEqual([1, true, 6, 0.5, '']);
    expect((screen.getByRole('slider', { name: 'editorPosition' }) as HTMLInputElement).value).toBe('10');
  });

  it('a seek in the middle of a dissolve leaves one picture', () => {
    open({ clips: [{ mediaId: A, start: 0, end: 10, fade: 1 }, { mediaId: B, start: 5, end: 9 }] });
    fireEvent.click(button('editorPlay'));
    fake(video(0)).time = 9.5;
    draw();
    slide('editorPosition', '2');
    expect([video(0).currentTime, video(0).volume, video(1).style.visibility, fake(video(1)).paused]).toEqual([2, 1, '', true]);
  });

  it('gives each track of a recording its volume, and says what the preview does not play', () => {
    open();
    streams([{ index: 0, kind: 'combined' }, { index: 1, kind: 'output', label: 'Speakers' }, { index: 2, kind: 'input', label: 'Mic' }]);
    slide('editorSound', '0.5');
    expect(video(0).volume).toBe(0.5);
    expect(screen.queryByText('editorSoundPartial')).toBeNull();
    fireEvent.click(button('editorSeparate'));
    slide('audioTrackInput{"name":"Mic"}', '0.25');
    expect(screen.getByText('editorSoundPartial')).toBeTruthy();
    slide('editorFade', '1.5');
    wait();
    expect(last('ProjectSave').clips[0]).toEqual({ mediaId: A, start: 0, end: 10, tracks: [{ index: 1, volume: 1 }, { index: 2, volume: 0.25 }], fade: 1.5 });
    fireEvent.click(button('editorTogether'));
    expect(screen.queryByText('editorSoundPartial')).toBeNull();
  });

  it('a recording that does not say what its tracks are still has the mix first; a video from elsewhere may not', () => {
    open();
    streams([{ index: 0 }, { index: 1 }, { index: 2 }]);
    fireEvent.click(button('editorSeparate'));
    expect(screen.getAllByRole('slider', { name: /audioTrackN/ }).map((s) => s.getAttribute('aria-label'))).toEqual(['audioTrackN{"n":2}', 'audioTrackN{"n":3}']);
    // asked once for each media
    const asked = sent('MediaStreams').length;
    const strip = within(screen.getByRole('list', { name: 'editorClips' })).getAllByRole('button');
    fireEvent.click(strip[1]);
    fireEvent.click(strip[2]);
    expect(sent('MediaStreams')).toHaveLength(asked + 1);
    expect(button('editorSeparate')).toBeTruthy();
  });

  it('every track of a video from elsewhere is offered', () => {
    open({}, [item(A, { origin: 'imported' }), item(B)]);
    streams([{ index: 0 }, { index: 1 }]);
    fireEvent.click(button('editorSeparate'));
    expect(screen.getAllByRole('slider', { name: /audioTrackN/ })).toHaveLength(2);
  });

  it('a video with one sound has one volume', () => {
    open();
    streams([{ index: 0 }]);
    expect(screen.queryByRole('button', { name: 'editorSeparate' })).toBeNull();
    expect(screen.getByRole('slider', { name: 'editorSound' })).toBeTruthy();
  });

  it('makes a vertical video, with the part of each excerpt that stays, seen as it is chosen', () => {
    open();
    expect(video(0).style.objectFit).toBe('contain');
    fireEvent.change(screen.getByLabelText('editorShape'), { target: { value: '9:16' } });
    expect([video(0).style.objectFit, video(0).style.objectPosition, screen.getByTestId('frame').style.aspectRatio]).toEqual(['cover', '50% 50%', '9 / 16']);
    slide('editorFramingPart', '0.2');
    expect(video(0).style.objectPosition).toBe('20% 20%');
    wait();
    expect(last('ProjectSave')).toMatchObject({ vertical: true, title: null });
    expect(last('ProjectSave').clips.map((c: any) => c.crop)).toEqual([0.2, 0.5, 0.5]);
    fireEvent.change(screen.getByLabelText('editorFraming'), { target: { value: 'whole' } });
    expect(video(0).style.objectFit).toBe('contain');
    expect(screen.queryByRole('slider', { name: 'editorFramingPart' })).toBeNull();
  });

  it('writes a title over the beginning, and exports it as the picture that is shown', () => {
    const texts: string[] = [];
    vi.spyOn(window.HTMLCanvasElement.prototype, 'getContext').mockReturnValue({ measureText: (s: string) => ({ width: s.length * 10 }), strokeText: () => undefined, fillText: (s: string) => texts.push(s) } as any);
    vi.spyOn(window.HTMLCanvasElement.prototype, 'toDataURL').mockReturnValue('data:image/png;base64,UE5H');
    open();
    expect(screen.queryByTestId('title')).toBeNull();
    fireEvent.change(screen.getByRole('textbox', { name: 'editorTitle' }), { target: { value: 'Best of' } });
    fireEvent.change(screen.getByLabelText('editorTitlePlace'), { target: { value: 'top' } });
    slide('editorTitleFor', '3');
    const canvas = screen.getByTestId('title') as HTMLCanvasElement;
    expect([canvas.width, canvas.height, canvas.className.includes('invisible'), texts[0]]).toEqual([1920, 1080, false, 'Best of']);
    slide('editorPosition', '3');
    expect(canvas.className).toContain('invisible');
    fireEvent.click(button('editorExport'));
    expect(last('ProjectSave').title).toEqual({ text: 'Best of', place: 'top', seconds: 3 });
    saved(5);
    expect(last('ProjectExport')).toMatchObject({ projectId: 'p1', baseRevision: 5, titleImage: 'UE5H' });
    fireEvent.change(screen.getByRole('textbox', { name: 'editorTitle' }), { target: { value: ' ' } });
    expect(screen.queryByTestId('title')).toBeNull();
  });

  it('takes a music, plays it with the preview, and refuses to export when its file is gone', () => {
    const made: HTMLAudioElement[] = [];
    const Real = window.Audio;
    vi.stubGlobal('Audio', function (src: string) {
      made.push(new Real(src));
      return made[made.length - 1];
    });
    open();
    fireEvent.click(button('editorMusicAdd'));
    deliver('ProjectMusic', { requestId: last('ProjectMusicPick').requestId, ok: true, music: { id: 'm1', name: 'song.mp3', state: 'ok', url: 'http://media/song.mp3' } });
    deliver('ProjectMusic', { requestId: last('ProjectMusicGet').requestId, ok: true, music: { id: 'm1', name: 'song.mp3', state: 'ok', url: 'http://media/song.mp3' } });
    slide('song.mp3', '0.6');
    slide('editorPosition', '4');
    fireEvent.click(button('editorPlay'));
    expect([made.length, fake(made[0]).paused, made[0].currentTime, made[0].volume]).toEqual([1, false, 4, 0.6]);
    fireEvent.click(button('editorPause'));
    expect(fake(made[0]).paused).toBe(true);
    wait();
    expect(last('ProjectSave').music).toEqual({ id: 'm1', volume: 0.6 });
    fireEvent.click(button('editorMusicRemove'));
    fireEvent.click(button('editorUndo'));
    deliver('ProjectMusic', { requestId: last('ProjectMusicGet').requestId, ok: true, music: { id: 'm1', name: 'song.mp3', state: 'missing' } });
    expect(screen.getByText('editorMusicMissing')).toBeTruthy();
    expect(button('editorExport').disabled).toBe(true);
  });

  it('a window closed without a choice is not an error', () => {
    open();
    fireEvent.click(button('editorMusicAdd'));
    wait(60_000);
    deliver('ProjectMusic', { requestId: last('ProjectMusicPick').requestId, ok: false, code: 'cancelled' });
    expect(screen.queryByRole('alert')).toBeNull();
    expect(button('editorMusicAdd')).toBeTruthy();
  });

  it('stops when the window is hidden', () => {
    open();
    fireEvent.click(button('editorPlay'));
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(true);
    fireEvent(document, new Event('visibilitychange'));
    expect(fake(video(0)).paused).toBe(true);
    expect(button('editorPlay')).toBeTruthy();
  });

  it('shows a video that is gone, steps over it when playing, and does not export', () => {
    open({}, [item(A), item(B, { state: 'missing' })]);
    expect(screen.getByText('editorMissing{"count":1}')).toBeTruthy();
    expect(button('editorExport').disabled).toBe(true);
    fireEvent.click(button('editorPlay'));
    fake(video(0)).time = 10;
    draw();
    expect([visible(), video(1).src, video(1).currentTime]).toEqual([1, 'http://media/My%20%231%20Game/a-ses.mp4', 20]);
    // the rest can still be edited, and taking it out makes the export possible
    const items = within(screen.getByRole('list', { name: 'editorClips' })).getAllByRole('button');
    fireEvent.click(items[1]);
    fireEvent.click(button('editorRemove'));
    expect(button('editorExport').disabled).toBe(false);
  });

  it('saves what is not saved before it exports, and exports that revision', () => {
    open();
    fireEvent.click(button('editorDuplicate'));
    fireEvent.click(button('editorExport'));
    expect(sent('ProjectExport')).toHaveLength(0);
    saved(5);
    expect(last('ProjectExport')).toMatchObject({ projectId: 'p1', baseRevision: 5 });
    deliver('ExportStarted', { requestId: last('ProjectExport').requestId, ok: true, jobId: 'j1' });
    deliver('ExportProgress', { jobId: 'j1', mediaId: 'p1', state: 'running', stage: 'piece0', fraction: 0.4 });
    expect(screen.getByRole('progressbar').getAttribute('aria-valuenow')).toBe('40');
    expect(screen.getByText('exportStage_running')).toBeTruthy();
    expect(button('editorExport').disabled).toBe(true);
    deliver('ExportResult', { jobId: 'j1', mediaId: 'p1', ok: true, state: 'done', kind: 'video', path: 'x-clp.mp4' });
    expect(screen.getByText('exportDone')).toBeTruthy();
  });

  it('a change during a save goes in the next one, with the new revision', () => {
    open();
    fireEvent.click(button('editorDuplicate'));
    wait();
    fireEvent.click(button('editorDuplicate'));
    wait();
    expect(sent('ProjectSave')).toHaveLength(1);
    saved(5);
    expect(sent('ProjectSave')).toHaveLength(2);
    expect(last('ProjectSave')).toMatchObject({ baseRevision: 5 });
    expect(last('ProjectSave').clips).toHaveLength(5);
  });

  it('a conflict stops the editing and offers the saved version', () => {
    open();
    fireEvent.click(button('editorDuplicate'));
    wait();
    saved(9, { ok: false, code: 'revision_conflict', project: project({ revision: 9, name: 'Other' }) });
    expect(button('editorRemove').disabled).toBe(true);
    fireEvent.click(button('editorReload'));
    deliver('Project', { requestId: last('ProjectGet').requestId, ok: true, project: project({ revision: 9, name: 'Other' }) });
    expect((screen.getByRole('textbox', { name: 'editorName' }) as HTMLInputElement).value).toBe('Other');
    expect(screen.getByTestId('save-state').textContent).toBe('editorSave_saved');
  });

  it('a save whose answer was lost is sent again and recognised as its own', () => {
    open();
    fireEvent.click(button('editorDuplicate'));
    wait();
    const first = last('ProjectSave');
    wait(15_000);
    expect(screen.getByText('editorError_no_answer')).toBeTruthy();
    fireEvent.click(button('editorSaveAgain'));
    deliver('ProjectSaved', { requestId: last('ProjectSave').requestId, ok: false, code: 'revision_conflict', project: { ...project(), ...first, revision: 5 } });
    expect(screen.getByTestId('save-state').textContent).toBe('editorSave_saved');
  });

  it('leaving the page saves what was waiting', () => {
    const { unmount } = open();
    fireEvent.click(button('editorDuplicate'));
    unmount();
    expect(sent('ProjectSave')).toHaveLength(1);
  });

  it('adds a video of the library, whole, at the end', () => {
    open({ clips: [] });
    expect(screen.getByText('editorNoClips')).toBeTruthy();
    fireEvent.click(button('editorAdd'));
    expect(last('LibraryQuery')).toMatchObject({ kinds: ['Session'], states: ['ok'] });
    deliver('LibraryPage', { requestId: last('LibraryQuery').requestId, items: [item(B)], total: 1, facets: {} });
    fireEvent.click(screen.getByText('b-ses.mp4'));
    wait();
    expect(last('ProjectSave').clips).toEqual([{ mediaId: B, start: 0, end: 60 }]);
  });
});

describe('the list of projects', () => {
  it('opens, creates, and says which cannot be read', () => {
    const history = createMemoryHistory({ initialEntries: ['/editor'] });
    render(
      <Router history={history as any}>
        <EditorProjects />
      </Router>,
    );
    deliver('Projects', { requestId: last('ProjectList').requestId, ok: true, projects: [{ id: 'p1', name: 'Best', clips: 2, totalSec: 65, state: 'ok' }, { id: 'p2', clips: 0, totalSec: 0, state: 'unreadable' }] });
    expect(screen.getByText('editorUnreadable')).toBeTruthy();
    fireEvent.click(screen.getByText('Best'));
    expect(history.location.pathname).toBe('/editor/p1');
    fireEvent.click(button('editorNew'));
    deliver('ProjectSaved', { requestId: last('ProjectCreate').requestId, ok: true, projectId: 'p9', project: project({ id: 'p9' }) });
    expect(history.location.pathname).toBe('/editor/p9');
  });

  it('every text is in English and in Portuguese', () => {
    const keys = (file: any) => Object.keys(file.translation ?? file).filter((k) => k.startsWith('editor')).map((k) => k.replace(/_(one|many|other)$/, '')).filter((k, i, all) => all.indexOf(k) === i).sort();
    expect(keys(pt)).toEqual(keys(en));
  });
});
