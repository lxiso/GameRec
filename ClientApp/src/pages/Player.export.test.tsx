import { act, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, Route } from 'react-router-dom';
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
import { resetExportsForTests } from '../helpers/libraryExport';
import { resetDraftsForTests } from '../helpers/libraryDraft';

const deliver = (message: string, body: any) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });
const sent = (message: string) => posted.filter((p) => p.message === message);

const video = (over: Partial<Video>): Video =>
  ({ game: 'G', fileName: 'x.mp4', size: 1, date: '2026-01-01T00:00:00', thumbnail: '', folder: 'http://srv/media/T', metadata: { duration: 100, fps: 30 }, ...over }) as Video;
const reference = () => video({ id: 'r1', external: true, imported: true, mediaUrl: 'http://srv/media/T/.ext/m/r1/x.mp4', folder: '' });

// two clips in the percentages of a video of 100 seconds: 10s..30s and 50s..60s
function play(url: string, videos: Video[]) {
  const id = new URLSearchParams(url.split('?')[1]).get('id')!;
  const isReference = videos.find((v) => v.id === id)?.external === true;
  // a reference keeps its cuts in the browser, the others are read from the host
  if (isReference) localStorage.setItem('editDraftLocal', JSON.stringify({ [id]: { segments: SEGMENTS } }));
  const tree = (
    <MemoryRouter initialEntries={[url]}>
      <Route exact path='/player/:game/:video/:videoType'>
        <Player videos={videos} />
      </Route>
    </MemoryRouter>
  );
  const view = render(tree);
  fireEvent.loadedMetadata(document.querySelector('video')!);
  if (!isReference) {
    const get = sent('EditDraftGet').filter((g) => g.data.mediaId === id).pop()!;
    deliver('EditDraft', { requestId: get.data.requestId, mediaId: id, ok: true, draft: { version: 1, revision: 1, segments: SEGMENTS } });
  }
  return view;
}
const SEGMENTS = [{ start: 10, end: 30 }, { start: 50, end: 60 }];
const saveButton = () => document.querySelector('button[title^="playerItem08"]') as HTMLButtonElement;

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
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
});

describe('saving the clips from the player', () => {
  it('asks the host to export the media by its id, in seconds, and no longer uses CreateClips', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    fireEvent.click(saveButton());
    expect(sent('CreateClips')).toEqual([]);
    expect(sent('ExportStart')).toHaveLength(1);
    expect(sent('ExportStart')[0].data).toEqual({ requestId: expect.any(String), mediaId: 'a', request: { kind: 'video', segments: SEGMENTS } });
    expect(JSON.stringify(sent('ExportStart')[0].data)).not.toMatch(/videoPath|folder|x\.mp4|http/);
  });

  it('exports a reference through the host by its id, and writes nothing about the source', () => {
    play('/player/G/x.mp4/Clips?id=r1', [reference()]);
    fireEvent.click(saveButton());
    expect(sent('ExportStart')[0].data).toMatchObject({ mediaId: 'r1', request: { kind: 'video', segments: SEGMENTS } });
    const [started] = sent('ExportStart');
    deliver('ExportStarted', { requestId: started.data.requestId, ok: true, jobId: 'j1' });
    deliver('ExportProgress', { jobId: 'j1', mediaId: 'r1', state: 'running', stage: 'running', fraction: 0.5 });
    deliver('ExportResult', { jobId: 'j1', mediaId: 'r1', ok: true, state: 'done', kind: 'video' });
    // the only things the page said to the host: the read of the tracks and the start (nothing was cut with a path, no bookmark, no metadata)
    expect(posted.map((p) => p.message)).toEqual(['MediaStreams', 'ExportStart']);
    expect(screen.getByTestId('export-status').textContent).toContain('exportDone');
  });

  it('does not send a second export for a second click while the first is in hand', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    fireEvent.click(saveButton());
    fireEvent.click(saveButton());
    expect(saveButton().disabled).toBe(true);
    deliver('ExportStarted', { requestId: sent('ExportStart')[0].data.requestId, ok: true, jobId: 'j1' });
    fireEvent.click(saveButton());
    expect(sent('ExportStart')).toHaveLength(1);
  });

  it('shows the progress, and the bar follows the host', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    fireEvent.click(saveButton());
    deliver('ExportStarted', { requestId: sent('ExportStart')[0].data.requestId, ok: true, jobId: 'j1' });
    deliver('ExportProgress', { jobId: 'j1', mediaId: 'a', state: 'running', stage: 'running', fraction: 0.42 });
    const bar = screen.getByRole('progressbar');
    expect(bar.getAttribute('aria-valuenow')).toBe('42');
    expect(screen.getByTestId('export-status').textContent).toContain('exportStage_running');
  });

  it('cancels from the button and shows that it was cancelled, and the button is usable again', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    fireEvent.click(saveButton());
    deliver('ExportStarted', { requestId: sent('ExportStart')[0].data.requestId, ok: true, jobId: 'j1' });
    fireEvent.click(screen.getByText('exportCancel'));
    fireEvent.click(screen.getByText('exportCancel'));
    expect(sent('ExportCancel')).toEqual([{ message: 'ExportCancel', data: { jobId: 'j1' } }]);
    deliver('ExportResult', { jobId: 'j1', mediaId: 'a', ok: false, state: 'cancelled', code: 'cancelled' });
    expect(screen.getByTestId('export-status').textContent).toContain('exportCancelled');
    expect(saveButton().disabled).toBe(false);
  });

  it('shows a failure by its code and never the text the host sent with it', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    fireEvent.click(saveButton());
    deliver('ExportStarted', { requestId: sent('ExportStart')[0].data.requestId, ok: true, jobId: 'j1' });
    deliver('ExportResult', {
      jobId: 'j1', mediaId: 'a', ok: false, state: 'failed', code: 'process_failed', reason: 'ffmpeg exited with code 1 at C:\\Users\\me\\secret.mp4', path: 'C:\\x',
    });
    const status = screen.getByTestId('export-status');
    expect(status.textContent).toContain('exportError_process_failed');
    expect(status.textContent).not.toMatch(/ffmpeg|secret|C:/);
    expect(status.getAttribute('role')).toBe('alert');
    fireEvent.click(screen.getByText('exportDismiss'));
    expect(screen.queryByTestId('export-status')).toBeNull();
  });

  it('shows the general text for a code it does not know, and for a refused start', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    fireEvent.click(saveButton());
    deliver('ExportStarted', { requestId: sent('ExportStart')[0].data.requestId, ok: false, code: 'brand_new_code' });
    expect(screen.getByTestId('export-status').textContent).toContain('exportError_other');
  });

  it('does not show the events of a job of another video, nor an answer to another request', () => {
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    expect(screen.queryByTestId('export-status')).toBeNull();
    deliver('ExportProgress', { jobId: 'jz', mediaId: 'b', state: 'running', stage: 'running', fraction: 0.9 });
    deliver('ExportResult', { jobId: 'jz', mediaId: 'b', ok: true, state: 'done' });
    deliver('ExportStarted', { requestId: 'nobody', ok: true, jobId: 'jz' });
    expect(screen.queryByTestId('export-status')).toBeNull();
    fireEvent.click(saveButton());
    deliver('ExportProgress', { jobId: 'jz', mediaId: 'b', state: 'running', stage: 'running', fraction: 0.9 });
    expect(screen.getByRole('progressbar').getAttribute('aria-valuenow')).toBe('0');
  });

  it('keeps the job when the player is closed and opened again, and asks where it is', () => {
    const first = play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    fireEvent.click(saveButton());
    deliver('ExportStarted', { requestId: sent('ExportStart')[0].data.requestId, ok: true, jobId: 'j1' });
    first.unmount();
    deliver('ExportProgress', { jobId: 'j1', mediaId: 'a', state: 'running', stage: 'verifying', fraction: 0.8 });
    play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    expect(screen.getByRole('progressbar').getAttribute('aria-valuenow')).toBe('80');
    expect(sent('ExportProgress')).toEqual([{ message: 'ExportProgress', data: { jobId: 'j1' } }]);
    expect(saveButton().disabled).toBe(true);
    deliver('ExportResult', { jobId: 'j1', mediaId: 'a', ok: true, state: 'done', kind: 'video' });
    expect(screen.getByTestId('export-status').textContent).toContain('exportDone');
    expect(sent('ExportStart')).toHaveLength(1);
  });
});
