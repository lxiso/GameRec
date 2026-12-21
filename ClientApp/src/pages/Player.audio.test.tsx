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

function play(id: string, videos: Video[]) {
  const isReference = videos.find((v) => v.id === id)?.external === true;
  if (isReference) localStorage.setItem('editDraftLocal', JSON.stringify({ [id]: { segments: SEGMENTS } }));
  const view = render(
    <MemoryRouter initialEntries={[`/player/G/x.mp4/Clips?id=${id}`]}>
      <Route exact path='/player/:game/:video/:videoType'>
        <Player videos={videos} />
      </Route>
    </MemoryRouter>,
  );
  fireEvent.loadedMetadata(document.querySelector('video')!);
  if (!isReference && videos.some((v) => v.id === id)) {
    const get = sent('EditDraftGet').filter((g) => g.data.mediaId === id).pop()!;
    deliver('EditDraft', { requestId: get.data.requestId, mediaId: id, ok: true, draft: { version: 1, revision: 1, segments: SEGMENTS } });
  }
  return view;
}
const streamsRequest = () => sent('MediaStreams').at(-1)!.data;
const answer = (streams: any[], over: any = {}) =>
  deliver('MediaStreams', { requestId: streamsRequest().requestId, mediaId: streamsRequest().mediaId, ok: true, durationSec: 100, hasVideo: true, streams, ...over });
const saveButton = () => document.querySelector('button[title^="playerItem08"]') as HTMLButtonElement;
const box = (index: number) => screen.getByTestId(`audio-track-${index}`) as HTMLInputElement;
const exportRequest = () => sent('ExportStart').at(-1)!.data.request;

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

describe('the audio tracks in the Player', () => {
  it('asks the host for the streams of the media by its id, and shows them while it waits', () => {
    play('a', [video({ id: 'a' })]);
    expect(sent('MediaStreams')).toHaveLength(1);
    expect(sent('MediaStreams')[0].data).toEqual({ requestId: expect.any(String), mediaId: 'a' });
    expect(JSON.stringify(sent('MediaStreams')[0].data)).not.toMatch(/videoPath|folder|x\.mp4|http/);
    expect(screen.getByTestId('audio-tracks').textContent).toBe('audioTracksLoading');
  });

  it('lists each stream by its title or Track N, with codec, channels and duration, all selected by default', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(1, { codec: 'opus', channels: 1, title: 'Microphone', durationSec: 65 }), stream(0, { channels: 6 })]);
    const text = screen.getByTestId('audio-tracks').textContent!;
    expect(text).toContain('audioTrackN{"n":1}');
    expect(text).toContain('aac · audioChannelsN{"count":6} · 01:40');
    expect(text).toContain('Microphone');
    expect(text).toContain('opus · audioChannelsMono · 01:05');
    expect(box(0).checked).toBe(true);
    expect(box(1).checked).toBe(true);
    expect(screen.getByTestId('audio-tracks-note').textContent).toContain('"count":2,"total":2');
  });

  it('exports all tracks by default without sending a list, so the host keeps them all', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0), stream(1)]);
    fireEvent.click(saveButton());
    expect(exportRequest()).toEqual({ kind: 'video', segments: SEGMENTS });
  });

  it('exports only the selected tracks, by the index the host gave', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0), stream(1), stream(2)]);
    fireEvent.click(box(1));
    expect(box(1).checked).toBe(false);
    fireEvent.click(saveButton());
    expect(exportRequest()).toEqual({ kind: 'video', segments: SEGMENTS, audioTracks: [0, 2] });
  });

  it('exports with no audio only when the user chose it, says so, and can go back to all', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0), stream(1)]);
    fireEvent.click(screen.getByText('audioTracksMute'));
    expect(screen.getByTestId('audio-tracks-note').textContent).toBe('audioTracksMutedNote');
    expect(box(0).checked).toBe(false);
    fireEvent.click(saveButton());
    expect(exportRequest()).toEqual({ kind: 'video', segments: SEGMENTS, audioTracks: [] });

    deliver('ExportStarted', { requestId: sent('ExportStart')[0].data.requestId, ok: true, jobId: 'j1' });
    deliver('ExportResult', { jobId: 'j1', mediaId: 'a', ok: true, state: 'done', kind: 'video' });
    fireEvent.click(screen.getByText('audioTracksAll'));
    fireEvent.click(saveButton());
    expect(exportRequest()).toEqual({ kind: 'video', segments: SEGMENTS });
  });

  it('exports an empty selection after unchecking every box by hand as no audio too', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0), stream(1)]);
    fireEvent.click(box(0));
    fireEvent.click(box(1));
    fireEvent.click(saveButton());
    expect(exportRequest().audioTracks).toEqual([]);
  });

  it('locks the choice while an export is in hand', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0), stream(1)]);
    fireEvent.click(box(0));
    fireEvent.click(saveButton());
    expect(box(1).disabled).toBe(true);
    expect((screen.getByText('audioTracksMute') as HTMLButtonElement).disabled).toBe(true);
    deliver('ExportStarted', { requestId: sent('ExportStart')[0].data.requestId, ok: true, jobId: 'j1' });
    deliver('ExportResult', { jobId: 'j1', mediaId: 'a', ok: true, state: 'done', kind: 'video' });
    expect(box(1).disabled).toBe(false);
    expect(box(0).checked).toBe(false);
  });

  it('works with a referenced (external) video: same request by id, no path, nothing else said about the source', () => {
    play('r1', [reference()]);
    expect(sent('MediaStreams')[0].data).toEqual({ requestId: expect.any(String), mediaId: 'r1' });
    answer([stream(0), stream(1, { title: 'Game' })]);
    fireEvent.click(box(0));
    fireEvent.click(saveButton());
    expect(sent('ExportStart')[0].data).toMatchObject({ mediaId: 'r1', request: { kind: 'video', segments: SEGMENTS, audioTracks: [1] } });
    expect(posted.map((p) => p.message)).toEqual(['MediaStreams', 'ExportStart']);
    expect(JSON.stringify(posted)).not.toMatch(/http|\.ext|x\.mp4|folder/);
  });

  it('says there is no audio for a source without it, offers no choice, and sends no track list', () => {
    play('a', [video({ id: 'a' })]);
    answer([]);
    expect(screen.getByTestId('audio-tracks').textContent).toBe('audioTracksNone');
    expect(screen.queryByText('audioTracksMute')).toBeNull();
    fireEvent.click(saveButton());
    expect(exportRequest()).toEqual({ kind: 'video', segments: SEGMENTS });
  });

  it('shows a failure by its code, keeps exporting possible with the default, and retries with a new request', () => {
    play('a', [video({ id: 'a' })]);
    answer([], { ok: false, code: 'unreadable_source', reason: 'ffprobe C:\\secret\\x.mp4' });
    const alert = screen.getByTestId('audio-tracks');
    expect(alert.getAttribute('role')).toBe('alert');
    expect(alert.textContent).toContain('audioTracksError_unreadable_source');
    expect(alert.textContent).not.toMatch(/ffprobe|secret/);
    const first = streamsRequest().requestId;
    fireEvent.click(screen.getByText('audioTracksRetry'));
    expect(sent('MediaStreams')).toHaveLength(2);
    expect(streamsRequest().requestId).not.toBe(first);
    answer([stream(0)]);
    expect(box(0).checked).toBe(true);
  });

  it('exports with the default while the streams are still loading or failed', () => {
    play('a', [video({ id: 'a' })]);
    fireEvent.click(saveButton());
    expect(exportRequest()).toEqual({ kind: 'video', segments: SEGMENTS });
  });

  it('ignores malformed messages and answers of another request or media, and fails on duplicate indexes', () => {
    play('a', [video({ id: 'a' })]);
    act(() => {
      listeners.slice().forEach((l) => l({ data: { message: 'MediaStreams', data: '{broken' } } as unknown as Event));
      listeners.slice().forEach((l) => l({ data: { message: 'MediaStreams', data: 42 } } as unknown as Event));
    });
    deliver('MediaStreams', { requestId: 'zzz', mediaId: 'a', ok: true, streams: [stream(0)] });
    deliver('MediaStreams', { requestId: streamsRequest().requestId, mediaId: 'b', ok: true, streams: [stream(0)] });
    expect(screen.getByTestId('audio-tracks').textContent).toBe('audioTracksLoading');
    answer([stream(0), stream(0)]);
    expect(screen.getByTestId('audio-tracks').textContent).toContain('audioTracksError_invalid_response');
    expect(screen.queryByTestId('audio-track-0')).toBeNull();
  });

  it('drops a late answer of the first request after a retry, and one that arrives after the page was closed (nothing to apply it to)', () => {
    const view = play('a', [video({ id: 'a' })]);
    const late = { requestId: streamsRequest().requestId, mediaId: 'a', ok: true, streams: [stream(0), stream(1), stream(2)] };
    answer([], { ok: false, code: 'no_answer' });
    fireEvent.click(screen.getByText('audioTracksRetry'));
    deliver('MediaStreams', late);
    expect(screen.getByTestId('audio-tracks').textContent).toBe('audioTracksLoading');
    view.unmount();
    expect(() => deliver('MediaStreams', { ...late, requestId: streamsRequest().requestId })).not.toThrow();
  });

  it('reads the streams again for another video and does not carry the choice over', () => {
    const videos = [video({ id: 'a' }), video({ id: 'b', fileName: 'y.mp4' })];
    const first = play('a', videos);
    answer([stream(0), stream(1)]);
    fireEvent.click(box(0));
    first.unmount();
    document.body.innerHTML = '';
    const second = render(
      <MemoryRouter initialEntries={['/player/G/y.mp4/Clips?id=b']}>
        <Route exact path='/player/:game/:video/:videoType'>
          <Player videos={videos} />
        </Route>
      </MemoryRouter>,
    );
    fireEvent.loadedMetadata(document.querySelector('video')!);
    expect(streamsRequest().mediaId).toBe('b');
    answer([stream(0), stream(1)]);
    expect(box(0).checked).toBe(true);
    second.unmount();
  });

  it('works with the cut editor: the cuts that are exported are the edited ones and the tracks are the chosen ones', () => {
    play('a', [video({ id: 'a' })]);
    answer([stream(0), stream(1)]);
    const playerVideo = document.querySelector('video')!;
    playerVideo.currentTime = 20;
    fireEvent.timeUpdate(playerVideo);
    fireEvent.click(screen.getByRole('button', { name: 'cutSplit' }));
    fireEvent.click(box(0));
    fireEvent.click(saveButton());
    expect(exportRequest()).toEqual({
      kind: 'video',
      segments: [{ start: 10, end: 20 }, { start: 20, end: 30 }, { start: 50, end: 60 }],
      audioTracks: [1],
    });
    // choosing tracks changed nothing of the draft, and nothing was written about the source
    expect(sent('EditDraftSave').every((p) => !('audioTracks' in p.data))).toBe(true);
    expect(sent('UpdateBookmarks')).toEqual([]);
  });

  it('shows nothing for a video the page cannot name to the host', () => {
    play('missing', [video({ id: undefined })]);
    expect(sent('MediaStreams')).toEqual([]);
    expect(screen.queryByTestId('audio-tracks')).toBeNull();
  });
});
