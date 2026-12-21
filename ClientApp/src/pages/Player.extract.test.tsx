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
  useTranslation: () => ({ t: (key: string, o?: any) => (o ? `${key}${JSON.stringify(o)}` : key), i18n: { language: 'en' } }),
}));

import Player from './Player';
import { resetExportsForTests } from '../helpers/libraryExport';
import { resetDraftsForTests } from '../helpers/libraryDraft';

const deliver = (message: string, body: any) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });
const sent = (message: string) => posted.filter((p) => p.message === message);
const SEGMENTS = [{ start: 10, end: 30 }, { start: 50, end: 60 }];
const stream = (index: number, over: any = {}) => ({ index, codec: 'aac', channels: 2, title: null, durationSec: 100, ...over });

const video = (over: Partial<Video>): Video =>
  ({ game: 'G', fileName: 'x.mp4', size: 1, date: '2026-01-01T00:00:00', thumbnail: '', folder: 'http://srv/media/T', metadata: { duration: 100, fps: 30 }, ...over }) as Video;
const reference = () => video({ id: 'r1', external: true, imported: true, mediaUrl: 'http://srv/media/T/.ext/m/r1/x.mp4', folder: '' });

function play(id: string, videos: Video[], segments: { start: number; end: number }[] = SEGMENTS) {
  const isReference = videos.find((v) => v.id === id)?.external === true;
  if (isReference) localStorage.setItem('editDraftLocal', JSON.stringify({ [id]: { segments } }));
  const view = render(
    <MemoryRouter initialEntries={[`/player/G/x.mp4/Clips?id=${id}`]}>
      <Route exact path='/player/:game/:video/:videoType'>
        <Player videos={videos} />
      </Route>
    </MemoryRouter>,
  );
  fireEvent.loadedMetadata(document.querySelector('video')!);
  if (!isReference) {
    const get = sent('EditDraftGet').filter((g) => g.data.mediaId === id).pop()!;
    deliver('EditDraft', { requestId: get.data.requestId, mediaId: id, ok: true, draft: { version: 1, revision: 1, segments } });
  }
  return view;
}
const answer = (streams: any[], over: any = {}) => {
  const request = sent('MediaStreams').at(-1)!.data;
  deliver('MediaStreams', { requestId: request.requestId, mediaId: request.mediaId, ok: true, durationSec: 100, hasVideo: true, streams, ...over });
};
const extract = (index: number) => screen.getByTestId(`audio-extract-${index}`) as HTMLButtonElement;
const format = () => screen.getByTestId('audio-extract-format') as HTMLSelectElement;
const exportStart = () => sent('ExportStart').at(-1)!.data;
const status = () => screen.getByTestId('export-status');
const started = (jobId = 'j1') => deliver('ExportStarted', { requestId: exportStart().requestId, ok: true, jobId });
const result = (over: any = {}) => deliver('ExportResult', { jobId: 'j1', mediaId: 'a', ok: true, state: 'done', kind: 'audio', path: 'a-audio.m4a', ...over });
const saveButton = () => document.querySelector('button[title^="playerItem08"]') as HTMLButtonElement | null;
let mediaDuration = 100;

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  mediaDuration = 100;
  resetExportsForTests();
  resetDraftsForTests();
  Element.prototype.scrollIntoView = vi.fn();
  Object.defineProperty(HTMLMediaElement.prototype, 'duration', { configurable: true, get: () => mediaDuration });
  HTMLMediaElement.prototype.play = vi.fn(() => Promise.resolve());
  HTMLMediaElement.prototype.pause = vi.fn();
});
afterEach(() => {
  resetExportsForTests();
  resetDraftsForTests();
  localStorage.clear();
});

describe('extracting one audio track in the Player', () => {
  it('offers one extract button per stream, only once the host has listed them', () => {
    play('a', [video({ id: 'a' })]);
    expect(screen.queryByTestId('audio-extract-0')).toBeNull();
    answer([stream(0), stream(1, { title: 'Mic' })]);
    expect(extract(0)).toBeTruthy();
    expect(extract(1).getAttribute('aria-label')).toBe('audioExtractTrack{"name":"Mic"}');
    expect(screen.queryByTestId('audio-extract-2')).toBeNull();
  });

  it('sends the media id, kind audio, exactly the one track and the cuts in seconds, and nothing that names a file', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0), stream(1), stream(2)]);
    fireEvent.click(extract(1));
    const message = exportStart();
    expect(message).toEqual({ requestId: expect.any(String), mediaId: 'a', request: { kind: 'audio', segments: SEGMENTS, audioTracks: [1], format: 'm4a' } });
    expect(JSON.stringify(message)).not.toMatch(/path|name|destination|folder|http|x\.mp4/i);
  });

  it('is not changed by the tracks chosen for the video export', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0), stream(1)]);
    fireEvent.click(screen.getByTestId('audio-track-0'));
    fireEvent.click(screen.getByText('audioTracksMute'));
    fireEvent.click(extract(0));
    expect(exportStart().request.audioTracks).toEqual([0]);
  });

  it.each(['m4a', 'flac', 'wav'])('sends the format chosen: %s', (chosen) => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0)]);
    fireEvent.change(format(), { target: { value: chosen } });
    fireEvent.click(extract(0));
    expect(exportStart().request.format).toBe(chosen);
  });

  it('offers only the three formats, with m4a first', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0)]);
    expect([...format().options].map((o) => o.value)).toEqual(['m4a', 'flac', 'wav']);
    expect(format().value).toBe('m4a');
  });

  it('takes the whole video when there are no cuts, with the length the host probed', () => {
    play('a', [video({ id: 'a' })], []);
    answer([stream(0)], { durationSec: 90 });
    expect(screen.getByTestId('audio-extract-note').textContent).toBe('audioExtractNoteFull');
    fireEvent.click(extract(0));
    expect(exportStart().request.segments).toEqual([{ start: 0, end: 90 }]);
  });

  it('says how many cuts it follows', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0)]);
    expect(screen.getByTestId('audio-extract-note').textContent).toBe('audioExtractNoteCuts{"count":2}');
  });

  it('falls back to the length of the player when the host did not probe one', () => {
    play('a', [video({ id: 'a' })], []);
    answer([stream(0)], { durationSec: null });
    fireEvent.click(extract(0));
    expect(exportStart().request.segments).toEqual([{ start: 0, end: 100 }]);
  });

  it('falls back to the length the track says when nothing else is known', () => {
    mediaDuration = NaN;
    play('b', [video({ id: 'b', metadata: { duration: 0, fps: 30 } as any })], []);
    answer([stream(0, { durationSec: 42.5 })], { durationSec: null });
    fireEvent.click(extract(0));
    expect(exportStart().request.segments).toEqual([{ start: 0, end: 42.5 }]);
  });

  it('does not invent a length: with none known nothing is sent and the user is told why', () => {
    mediaDuration = NaN;
    play('a', [video({ id: 'a', metadata: { duration: 0, fps: 30 } as any })], []);
    answer([stream(0, { durationSec: null })], { durationSec: null });
    fireEvent.click(extract(0));
    expect(sent('ExportStart')).toHaveLength(0);
    expect(status().textContent).toContain('exportError_unknown_duration');
    expect(status().getAttribute('role')).toBe('alert');
    fireEvent.click(screen.getByText('exportDismiss'));
    expect(screen.queryByTestId('export-status')).toBeNull();
  });

  it('follows what the timeline shows: cuts outside the video are not cuts, so the whole video is taken', () => {
    play('a', [video({ id: 'a' })], [{ start: 500, end: 600 }]);
    answer([stream(0)]);
    expect(screen.getByTestId('audio-extract-note').textContent).toBe('audioExtractNoteFull');
    fireEvent.click(extract(0));
    expect(exportStart().request.segments).toEqual([{ start: 0, end: 100 }]);
  });

  it('shows the audio wording while it runs, and cannot be started twice or together with the video export', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0), stream(1)]);
    fireEvent.click(extract(0));
    expect(status().getAttribute('data-kind')).toBe('audio');
    expect(status().textContent).toContain('exportAudioStage_queued');
    expect(extract(0).disabled).toBe(true);
    expect(extract(1).disabled).toBe(true);
    expect(format().disabled).toBe(true);
    expect(saveButton()!.disabled).toBe(true);
    fireEvent.click(extract(1));
    fireEvent.click(saveButton()!);
    expect(sent('ExportStart')).toHaveLength(1);
    started();
    deliver('ExportProgress', { jobId: 'j1', mediaId: 'a', state: 'running', stage: 'running', fraction: 0.5 });
    expect(status().textContent).toContain('exportAudioStage_running');
    expect(screen.getByRole('progressbar').getAttribute('aria-valuenow')).toBe('50');
  });

  it('tells where the file went, with the name the host gave only as text, and can extract again afterwards', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0)]);
    fireEvent.click(extract(0));
    started();
    result();
    expect(status().textContent).toContain('exportAudioDoneNamed{"name":"a-audio.m4a"}');
    expect(extract(0).disabled).toBe(false);
    fireEvent.click(extract(0));
    expect(sent('ExportStart')).toHaveLength(2);
    expect(JSON.stringify(sent('ExportStart')[1].data)).not.toContain('a-audio');
  });

  it('does not show a name that has a folder in it, and says it generally', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0)]);
    fireEvent.click(extract(0));
    started();
    result({ path: 'C:\\Users\\x\\a.m4a' });
    expect(status().textContent).toBe('exportAudioDoneexportDismiss');
  });

  it('cancels through the same cancel and says nothing was saved', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0)]);
    fireEvent.click(extract(0));
    started();
    fireEvent.click(screen.getByText('exportCancel'));
    expect(sent('ExportCancel')).toEqual([{ message: 'ExportCancel', data: { jobId: 'j1' } }]);
    expect(status().textContent).toContain('exportStage_cancelling');
    result({ ok: false, state: 'cancelled', code: 'cancelled', path: null });
    expect(status().textContent).toContain('exportAudioCancelled');
    expect(extract(0).disabled).toBe(false);
  });

  it('shows an audio failure by its code, and an unknown code as the general audio one', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0)]);
    fireEvent.click(extract(0));
    started();
    result({ ok: false, state: 'failed', code: 'verification_rejected', path: null });
    expect(status().textContent).toContain('exportAudioError_verification_rejected');
    fireEvent.click(screen.getByText('exportDismiss'));
    fireEvent.click(extract(0));
    deliver('ExportStarted', { requestId: exportStart().requestId, ok: true, jobId: 'j2' });
    deliver('ExportResult', { jobId: 'j2', mediaId: 'a', ok: false, state: 'failed', code: 'rm -rf <b>', kind: 'audio' });
    expect(status().textContent).toContain('exportAudioError_other');
    expect(status().textContent).not.toContain('rm -rf');
  });

  it('keeps the wording of a video export for a video result', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0)]);
    fireEvent.click(saveButton()!);
    started();
    result({ kind: 'video', path: 'x-clp.mp4' });
    expect(status().getAttribute('data-kind')).toBe('video');
    expect(status().textContent).toContain('exportDone');
    expect(status().textContent).not.toContain('exportAudioDone');
  });

  it('follows the kind the host says it made over the one that was asked, and not a kind it does not know', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0)]);
    fireEvent.click(extract(0));
    started();
    result({ kind: 'video', path: 'x-clp.mp4' });
    expect(status().textContent).toContain('exportDone');
    fireEvent.click(screen.getByText('exportDismiss'));
    fireEvent.click(extract(0));
    deliver('ExportStarted', { requestId: exportStart().requestId, ok: true, jobId: 'j2' });
    deliver('ExportResult', { jobId: 'j2', mediaId: 'a', ok: true, state: 'done', kind: 'banana', path: 'z.m4a' });
    expect(status().textContent).toContain('exportAudioDoneNamed{"name":"z.m4a"}');
  });

  it('ignores a result or progress of another media, a malformed event and a late event after the end', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0)]);
    fireEvent.click(extract(0));
    started();
    deliver('ExportResult', { jobId: 'j1', mediaId: 'other', ok: true, state: 'done', kind: 'audio', path: 'o.m4a' });
    deliver('ExportProgress', { jobId: 'j1', mediaId: 'other', state: 'running', stage: 'publishing', fraction: 0.9 });
    act(() => listeners.slice().forEach((l) => l({ data: { message: 'ExportResult', data: '{not json' } } as unknown as Event)));
    act(() => listeners.slice().forEach((l) => l({ data: { message: 'ExportProgress', data: 42 } } as unknown as Event)));
    deliver('ExportResult', { jobId: 'nope', ok: true });
    expect(status().textContent).toContain('exportAudioStage_queued');
    expect(screen.getByRole('progressbar').getAttribute('aria-valuenow')).toBe('0');
    result();
    deliver('ExportProgress', { jobId: 'j1', mediaId: 'a', state: 'running', stage: 'running', fraction: 0.3 });
    deliver('ExportResult', { jobId: 'j1', mediaId: 'a', ok: false, state: 'failed', code: 'process_failed', kind: 'audio' });
    expect(status().textContent).toContain('exportAudioDoneNamed');
    expect(screen.queryByRole('progressbar')).toBeNull();
  });

  it('does not show the state of another media while its own is still going', () => {
    const videos = [video({ id: 'a' }), video({ id: 'b' })];
    const view = play('a', videos);
    answer([stream(0)]);
    fireEvent.click(extract(0));
    started();
    view.unmount();
    play('b', videos);
    answer([stream(0)]);
    expect(screen.queryByTestId('export-status')).toBeNull();
    expect(extract(0).disabled).toBe(false);
  });

  it('extracts from a referenced external media by its id, reading only', () => {
    play('r1', [reference()]);
    answer([stream(0), stream(1)]);
    fireEvent.click(extract(1));
    expect(exportStart()).toEqual({ requestId: expect.any(String), mediaId: 'r1', request: { kind: 'audio', segments: SEGMENTS, audioTracks: [1], format: 'm4a' } });
    expect(JSON.stringify(exportStart())).not.toMatch(/\.ext|http|x\.mp4|folder/);
    for (const name of ['EditDraftSave', 'UpdateBookmarks', 'DeleteVideo', 'RenameVideo', 'CreateClips']) expect(sent(name)).toHaveLength(0);
  });

  it('is not offered when the video has no audio', () => {
    play('a', [video({ id: 'a' })]);
    answer([]);
    expect(screen.queryByTestId('audio-extract-0')).toBeNull();
    expect(screen.getByTestId('audio-tracks').textContent).toBe('audioTracksNone');
  });
});
