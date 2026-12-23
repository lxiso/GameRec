import { act, fireEvent, render, screen } from '@testing-library/react';
import { Route, Router } from 'react-router-dom';
import { createMemoryHistory } from 'history';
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
import { PREVIEW_MIN_GAP_MS, PREVIEW_SEEK_DEBOUNCE_MS, PREVIEW_TIMEOUT_MS, parseWindow, previewBase } from '../helpers/libraryPreview';

const BASE = 'http://srv/media/T';
const ID1 = 'a'.repeat(32);
const ID2 = 'b'.repeat(32);
const ID3 = 'c'.repeat(32);

const deliver = (message: string, body: any) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });
const sent = (message: string) => posted.filter((p) => p.message === message);
const prepares = () => sent('AudioPreviewPrepare');
const cancels = () => sent('AudioPreviewCancel');
const stream = (index: number) => ({ index, codec: 'aac', channels: 2, title: null, durationSec: 300 });
const video = (over: Partial<Video>): Video =>
  ({ game: 'G', fileName: 'x.mp4', size: 1, date: '2026-01-01T00:00:00', thumbnail: '', folder: BASE, metadata: { duration: 300, fps: 30 }, ...over }) as Video;

// a media element whose clock and state the test drives (jsdom plays nothing)
function drive(el: HTMLMediaElement, init: { paused: boolean }) {
  const state = { currentTime: 0, paused: init.paused, seeking: false, ended: false, duration: 300, played: 0, pauses: 0 };
  Object.defineProperty(el, 'currentTime', { configurable: true, get: () => state.currentTime, set: (v: number) => (state.currentTime = v) });
  Object.defineProperty(el, 'paused', { configurable: true, get: () => state.paused });
  Object.defineProperty(el, 'seeking', { configurable: true, get: () => state.seeking });
  Object.defineProperty(el, 'ended', { configurable: true, get: () => state.ended });
  Object.defineProperty(el, 'duration', { configurable: true, get: () => state.duration });
  el.play = vi.fn(() => {
    state.played += 1;
    return Promise.resolve();
  });
  el.pause = vi.fn(() => {
    state.pauses += 1;
  });
  return state;
}

let audios: HTMLAudioElement[] = [];
let audioClock: ReturnType<typeof drive>[] = [];
const RealAudio = window.Audio;

let view: ReturnType<typeof render>;
let history: ReturnType<typeof createMemoryHistory>;
let videoEl: HTMLVideoElement;
let clock: ReturnType<typeof drive>;
const videos = [video({ id: 'a' }), video({ id: 'b', fileName: 'y.mp4' })];

function open(startPlaying = true, id = 'a') {
  history = createMemoryHistory({ initialEntries: [`/player/G/x.mp4/Clips?id=${id}`] });
  view = render(
    <Router history={history}>
      <Route exact path='/player/:game/:video/:videoType'>
        <Player videos={videos} />
      </Route>
    </Router>,
  );
  videoEl = document.querySelector('video')!;
  clock = drive(videoEl, { paused: !startPlaying });
  fireEvent.loadedMetadata(videoEl);
  const get = sent('EditDraftGet').pop();
  if (get) deliver('EditDraft', { requestId: get.data.requestId, mediaId: id, ok: true, draft: { version: 1, revision: 1, segments: [] } });
  const request = sent('MediaStreams').at(-1)!.data;
  deliver('MediaStreams', { requestId: request.requestId, mediaId: request.mediaId, ok: true, durationSec: 300, hasVideo: true, streams: [stream(0), stream(1)] });
}
const previewButton = (i: number) => screen.getByTestId(`audio-preview-${i}`);
const status = () => screen.queryByTestId('audio-preview-status')?.textContent ?? '';
const audio = () => audios.at(-1)!;
const lastPrepare = () => prepares().at(-1)!.data;
const reply = (request: any, over: any = {}, id = ID1) =>
  deliver('AudioPreview', {
    requestId: request.requestId,
    correlationId: 'abcd1234',
    mediaId: request.mediaId,
    trackIndex: request.trackIndex,
    ok: true,
    previewId: id,
    url: `${BASE}/.pv/${id}.m4a`,
    startSec: request.startSec,
    durationSec: 60,
    reused: false,
    ...over,
  });
const seekVideo = (to: number) => {
  clock.currentTime = to;
  fireEvent.seeking(videoEl);
  fireEvent.seeked(videoEl);
  act(() => {
    vi.advanceTimersByTime(PREVIEW_SEEK_DEBOUNCE_MS + 1);
  });
};
// the audio of a window has loaded
const loadAudio = () => {
  audioClock.at(-1)!.currentTime = 0;
  fireEvent(audio(), new Event('loadedmetadata'));
};
// a window ready and loaded for the moment the video is at
function ready(id = ID1) {
  fireEvent.click(previewButton(0));
  reply(lastPrepare(), {}, id);
  loadAudio();
}

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(new Date('2026-01-01T00:00:00Z'));
  posted.length = 0;
  listeners.length = 0;
  audios = [];
  audioClock = [];
  resetExportsForTests();
  resetDraftsForTests();
  Element.prototype.scrollIntoView = vi.fn();
  HTMLMediaElement.prototype.load = vi.fn();
  window.Audio = function () {
    const a = new RealAudio();
    audios.push(a);
    audioClock.push(drive(a, { paused: true }));
    return a;
  } as any;
});
afterEach(() => {
  view?.unmount();
  window.Audio = RealAudio;
  vi.useRealTimers();
  resetExportsForTests();
  resetDraftsForTests();
  localStorage.clear();
});

describe('the audio track preview helpers', () => {
  it('takes the base of the media from the address of the video, and trusts nothing else', () => {
    expect(previewBase('http://localhost:3001/media/tok/.ext/m/r1/x.mp4', null)).toBe('http://localhost:3001/media/tok');
    expect(previewBase(undefined, 'http://localhost:3001/media/tok')).toBe('http://localhost:3001/media/tok');
    expect(previewBase(undefined, 'C:/Videos')).toBeNull();
    expect(previewBase('file:///C:/a.mp4', '')).toBeNull();
    // the installed application opens its videos as files: the host says where it serves from
    expect(previewBase(undefined, 'file:///C:/Videos', 'http://localhost:3001/media/tok')).toBe('http://localhost:3001/media/tok');
    expect(previewBase(undefined, 'file:///C:/Videos', 'file:///C:/Videos')).toBeNull();
  });

  it('accepts only the exact address under the base, a 32 hex id and a sane window', () => {
    const good = { previewId: ID1, url: `${BASE}/.pv/${ID1}.m4a`, startSec: 4, durationSec: 60 };
    expect(parseWindow(good, BASE)).toEqual({ start: 4, dur: 60, url: good.url });
    expect(parseWindow({ ...good, url: `http://evil/media/T/.pv/${ID1}.m4a` }, BASE)).toBeNull();
    expect(parseWindow({ ...good, url: `${BASE}/.pv/${ID2}.m4a` }, BASE)).toBeNull();
    expect(parseWindow({ ...good, url: `${BASE}/../x/.pv/${ID1}.m4a` }, BASE)).toBeNull();
    expect(parseWindow({ ...good, previewId: 'zz' }, BASE)).toBeNull();
    expect(parseWindow({ ...good, durationSec: 0 }, BASE)).toBeNull();
    expect(parseWindow({ ...good, startSec: -1 }, BASE)).toBeNull();
    expect(parseWindow({ ...good, startSec: 'a' }, BASE)).toBeNull();
  });
});

describe('the audio track preview in the Player', () => {
  it('previews a track by its own button, apart from the export checkboxes, and mutes the video while it prepares', () => {
    open();
    clock.currentTime = 100;
    expect(prepares()).toHaveLength(0);
    fireEvent.click(previewButton(1));
    expect(prepares()).toHaveLength(1);
    expect(lastPrepare()).toEqual({ requestId: expect.any(String), mediaId: 'a', trackIndex: 1, startSec: 98 });
    expect(JSON.stringify(lastPrepare())).not.toMatch(/http|x\.mp4|folder/);
    expect(videoEl.muted).toBe(true);
    expect(status()).toContain('audioPreviewPreparing');
    expect(previewButton(1).getAttribute('aria-pressed')).toBe('true');
    expect(previewButton(0).getAttribute('aria-pressed')).toBe('false');
    // the export choice is another one
    expect((screen.getByTestId('audio-track-0') as HTMLInputElement).checked).toBe(true);
    fireEvent.click(screen.getByTestId('audio-track-1'));
    expect(prepares()).toHaveLength(1);
    expect(previewButton(1).getAttribute('aria-pressed')).toBe('true');
    // the wrong native track is not played meanwhile
    expect(audios[0].src).toBe('');
    expect(audioClock[0].played).toBe(0);
  });

  it('plays the window in step with the video: play, pause, rate, volume', () => {
    open();
    clock.currentTime = 100;
    ready();
    expect(audio().src).toBe(`${BASE}/.pv/${ID1}.m4a`);
    expect(audioClock[0].currentTime).toBe(2);
    expect(audioClock[0].played).toBe(1);
    expect(status()).toContain('audioPreviewPlaying');
    expect(videoEl.muted).toBe(true);

    videoEl.playbackRate = 2;
    fireEvent.rateChange(videoEl);
    expect(audio().playbackRate).toBe(2);
    videoEl.volume = 0.25;
    fireEvent.volumeChange(videoEl);
    expect(audio().volume).toBe(0.25);

    clock.paused = true;
    fireEvent.pause(videoEl);
    expect(audioClock[0].pauses).toBeGreaterThan(0);
    const played = audioClock[0].played;
    clock.currentTime = 105;
    clock.paused = false;
    fireEvent.play(videoEl);
    expect(audioClock[0].played).toBe(played + 1);
    // the audio is put where the video is (it had drifted)
    expect(audioClock[0].currentTime).toBe(105 - 98);
    expect(prepares()).toHaveLength(1);
  });

  it('keeps the audio quiet while the video is paused, and plays it when the video starts', () => {
    open(false);
    clock.currentTime = 10;
    ready();
    expect(audioClock[0].played).toBe(0);
    clock.paused = false;
    fireEvent.play(videoEl);
    expect(audioClock[0].played).toBe(1);
  });

  it('seeks inside the window without asking again, and corrects drift on timeupdate', () => {
    open();
    clock.currentTime = 100;
    ready();
    seekVideo(130);
    expect(prepares()).toHaveLength(1);
    expect(audioClock[0].currentTime).toBe(130 - 98);
    // many timeupdates: no request, no seek of the audio while it is in step
    audioClock[0].currentTime = 131 - 98;
    clock.currentTime = 131;
    for (let i = 0; i < 20; i++) fireEvent.timeUpdate(videoEl);
    expect(prepares()).toHaveLength(1);
    expect(audioClock[0].currentTime).toBe(131 - 98);
  });

  it('after a seek out of the window it stops the audio, asks once for a new window and plays it when it comes', () => {
    open();
    clock.currentTime = 100;
    ready();
    const first = lastPrepare();
    act(() => {
      vi.advanceTimersByTime(PREVIEW_MIN_GAP_MS + 1);
    });
    clock.currentTime = 250;
    fireEvent.seeking(videoEl);
    fireEvent.seeked(videoEl);
    expect(audioClock[0].pauses).toBeGreaterThan(0);
    // the debounce: nothing is asked while the seeks go on
    clock.currentTime = 200;
    fireEvent.seeking(videoEl);
    expect(prepares()).toHaveLength(1);
    fireEvent.seeked(videoEl);
    act(() => {
      vi.advanceTimersByTime(PREVIEW_SEEK_DEBOUNCE_MS + 1);
    });
    expect(prepares()).toHaveLength(2);
    expect(lastPrepare().startSec).toBe(198);
    expect(status()).toContain('audioPreviewPreparing');
    // the answer to the old one is not heard
    reply(first, {}, ID3);
    expect(audio().src).toBe(`${BASE}/.pv/${ID1}.m4a`);
    reply(lastPrepare(), {}, ID2);
    expect(audio().src).toBe(`${BASE}/.pv/${ID2}.m4a`);
    loadAudio();
    expect(audioClock[0].currentTime).toBe(2);
    expect(status()).toContain('audioPreviewPlaying');
  });

  it('a new seek out of the window while one is on its way cancels it', () => {
    open();
    clock.currentTime = 10;
    fireEvent.click(previewButton(0));
    const first = lastPrepare();
    act(() => {
      vi.advanceTimersByTime(PREVIEW_MIN_GAP_MS + 1);
    });
    seekVideo(200);
    expect(prepares()).toHaveLength(2);
    expect(cancels().map((c) => c.data.requestId)).toEqual([first.requestId]);
  });

  it('asks for the next window once as the end nears, and swaps to it', () => {
    open();
    clock.currentTime = 100;
    ready();
    // window 98..158
    clock.currentTime = 140;
    for (let i = 0; i < 5; i++) fireEvent.timeUpdate(videoEl);
    expect(prepares()).toHaveLength(1);
    clock.currentTime = 150;
    for (let i = 0; i < 20; i++) fireEvent.timeUpdate(videoEl);
    expect(prepares()).toHaveLength(2);
    expect(lastPrepare().startSec).toBe(148);
    const next = lastPrepare();
    // still plays the window in hand, with no gap, until the next one is there
    expect(audio().src).toBe(`${BASE}/.pv/${ID1}.m4a`);
    clock.currentTime = 152;
    audioClock[0].currentTime = 152 - 98;
    const pauses = audioClock[0].pauses;
    reply(next, {}, ID2);
    // the next one loads in an element of its own; the one in hand goes on playing until that one can play
    expect(audios).toHaveLength(2);
    expect(audios[1].src).toBe(`${BASE}/.pv/${ID2}.m4a`);
    loadAudio();
    expect(audioClock[1].currentTime).toBe(152 - 148);
    expect(audioClock[1].played).toBe(0);
    expect(audioClock[0].pauses).toBe(pauses);
    expect(audios[0].src).toBe(`${BASE}/.pv/${ID1}.m4a`);
    fireEvent(audios[1], new Event('canplay'));
    expect(audioClock[1].played).toBe(1);
    expect(audios[0].getAttribute('src')).toBeNull();
    expect(status()).toContain('audioPreviewPlaying');
    for (let i = 0; i < 20; i++) fireEvent.timeUpdate(videoEl);
    expect(prepares()).toHaveLength(2);
  });

  it('keeps the next window for later when the video goes back before it, and asks for no other', () => {
    open();
    clock.currentTime = 100;
    ready();
    clock.currentTime = 150;
    fireEvent.timeUpdate(videoEl);
    const next = lastPrepare();
    seekVideo(110);
    reply(next, {}, ID2);
    loadAudio();
    fireEvent(audios[1], new Event('canplay'));
    expect(audioClock[1].played).toBe(0);
    expect(audios[0].src).toBe(`${BASE}/.pv/${ID1}.m4a`);
    clock.currentTime = 149;
    audioClock[0].currentTime = 149 - 98;
    fireEvent.timeUpdate(videoEl);
    expect(audioClock[1].played).toBe(1);
    expect(audioClock[1].currentTime).toBe(1);
    expect(prepares()).toHaveLength(2);
  });

  it('a next window that does not go on from the one in hand is not asked for without end', () => {
    open();
    clock.currentTime = 100;
    ready();
    clock.currentTime = 150;
    for (let i = 0; i < 40; i++) {
      fireEvent.timeUpdate(videoEl);
      if (prepares().length > 1) reply(lastPrepare(), { startSec: 200 }, ID2);
      act(() => {
        vi.advanceTimersByTime(100);
      });
    }
    expect(prepares().length).toBeLessThanOrEqual(5);
    expect(screen.getByTestId('audio-preview-status').getAttribute('role')).toBe('alert');
  });

  it('a track that ends before the video is silent from there on: no request, no failure, no start over', () => {
    open();
    clock.currentTime = 100;
    fireEvent.click(previewButton(0));
    // the track ends at 98 + 20
    reply(lastPrepare(), { durationSec: 20 });
    loadAudio();
    clock.currentTime = 117.9;
    audioClock[0].currentTime = 19.9;
    fireEvent.timeUpdate(videoEl);
    const played = audioClock[0].played;
    // the element ends a little before the video gets there: play() now would start it over from 0
    audioClock[0].ended = true;
    fireEvent(audio(), new Event('ended'));
    fireEvent.timeUpdate(videoEl);
    expect(audioClock[0].played).toBe(played);
    for (const at of [118, 130, 170]) {
      clock.currentTime = at;
      fireEvent.timeUpdate(videoEl);
    }
    seekVideo(250);
    expect(prepares()).toHaveLength(1);
    expect(audioClock[0].played).toBe(played);
    expect(status()).toContain('audioPreviewPlaying');
    expect(videoEl.muted).toBe(true);
    // and it is heard again when the video goes back
    audioClock[0].ended = false;
    seekVideo(105);
    expect(audioClock[0].currentTime).toBe(105 - 98);
    expect(audioClock[0].played).toBe(played + 1);
    expect(prepares()).toHaveLength(1);
  });

  it('asks for nothing in the last moments of the video', () => {
    open();
    clock.currentTime = 250;
    ready();
    clock.duration = 308;
    for (const at of [300, 307.8, 307.99, 308]) {
      clock.currentTime = at;
      fireEvent.timeUpdate(videoEl);
    }
    expect(prepares()).toHaveLength(1);
    expect(status()).toContain('audioPreviewPlaying');
  });

  it('an old play() refused late does not leave the audio playing under a paused video', async () => {
    open();
    clock.currentTime = 100;
    const refuse: ((e: Error) => void)[] = [];
    fireEvent.click(previewButton(0));
    audio().play = vi.fn(() => new Promise<void>((_, reject) => refuse.push(reject)));
    reply(lastPrepare());
    loadAudio();
    fireEvent.pause(videoEl);
    fireEvent.play(videoEl);
    expect(refuse).toHaveLength(2);
    await act(async () => {
      refuse[0](Object.assign(new Error('x'), { name: 'AbortError' }));
      await Promise.resolve();
    });
    const pauses = audioClock[0].pauses;
    fireEvent.pause(videoEl);
    expect(audioClock[0].pauses).toBe(pauses + 1);
  });

  it('does not ask for a next window past the end of the media, nor while the video is paused', () => {
    open();
    clock.currentTime = 100;
    ready();
    clock.paused = true;
    clock.currentTime = 150;
    for (let i = 0; i < 5; i++) fireEvent.timeUpdate(videoEl);
    expect(prepares()).toHaveLength(1);
    clock.paused = false;
    clock.duration = 158.5;
    for (let i = 0; i < 5; i++) fireEvent.timeUpdate(videoEl);
    expect(prepares()).toHaveLength(1);
  });

  it('when the video leaves the window before the next is ready the video stays quiet instead of playing the wrong track', () => {
    open();
    clock.currentTime = 100;
    ready();
    clock.currentTime = 150;
    fireEvent.timeUpdate(videoEl);
    expect(prepares()).toHaveLength(2);
    clock.currentTime = 159;
    fireEvent.timeUpdate(videoEl);
    expect(videoEl.muted).toBe(true);
    expect(status()).toContain('audioPreviewPreparing');
    expect(audioClock[0].pauses).toBeGreaterThan(0);
    expect(prepares()).toHaveLength(2);
  });

  it('cancels the one on its way when another track is chosen, and ignores its answer', () => {
    open();
    fireEvent.click(previewButton(0));
    const first = lastPrepare();
    fireEvent.click(previewButton(1));
    expect(cancels().map((c) => c.data.requestId)).toEqual([first.requestId]);
    expect(prepares()).toHaveLength(2);
    expect(audios).toHaveLength(2);
    reply(first);
    expect(audios[1].src).toBe('');
    expect(status()).toContain('audioPreviewPreparing');
    expect(videoEl.muted).toBe(true);
    reply(lastPrepare(), {}, ID2);
    expect(audios[1].src).toBe(`${BASE}/.pv/${ID2}.m4a`);
    // the old element is stopped and let go
    expect(audios[0].getAttribute('src')).toBeNull();
  });

  it('turning it off cancels the request, stops the audio and gives back the original sound', () => {
    open();
    expect(videoEl.muted).toBe(false);
    fireEvent.click(previewButton(0));
    const first = lastPrepare();
    fireEvent.click(screen.getByTestId('audio-preview-off'));
    expect(cancels().map((c) => c.data.requestId)).toEqual([first.requestId]);
    expect(videoEl.muted).toBe(false);
    expect(screen.queryByTestId('audio-preview-status')).toBeNull();
    // the same, once playing
    ready();
    fireEvent.click(previewButton(0));
    expect(audioClock[1].pauses).toBeGreaterThan(0);
    expect(audios[1].getAttribute('src')).toBeNull();
    expect(videoEl.muted).toBe(false);
  });

  it('keeps a video the user had muted muted afterwards', () => {
    open();
    videoEl.muted = true;
    fireEvent.click(previewButton(0));
    expect(audios[0].muted).toBe(false);
    fireEvent.click(previewButton(0));
    expect(videoEl.muted).toBe(true);
  });

  it('unmounting cancels the request and stops the audio', () => {
    open();
    fireEvent.click(previewButton(0));
    const first = lastPrepare();
    view.unmount();
    expect(cancels().map((c) => c.data.requestId)).toEqual([first.requestId]);
    reply(first);
    expect(audios[0].getAttribute('src')).toBeNull();
    expect(posted.filter((p) => p.message === 'AudioPreviewPrepare')).toHaveLength(1);
  });

  it('another media: stops the old preview, cancels, gives the sound back and does not carry the choice over', () => {
    open();
    fireEvent.click(previewButton(0));
    const first = lastPrepare();
    reply(first);
    loadAudio();
    act(() => history.push('/player/G/y.mp4/Clips?id=b'));
    expect(cancels().length).toBeLessThanOrEqual(1);
    expect(audios[0].getAttribute('src')).toBeNull();
    expect(videoEl.muted).toBe(false);
    expect(screen.queryByTestId('audio-preview-status')).toBeNull();
    const request = sent('MediaStreams').at(-1)!.data;
    expect(request.mediaId).toBe('b');
    deliver('MediaStreams', { requestId: request.requestId, mediaId: 'b', ok: true, durationSec: 300, hasVideo: true, streams: [stream(0)] });
    expect(screen.queryByTestId('audio-preview-status')).toBeNull();
    // a late answer for the old media changes nothing
    const before = audios.length;
    reply(first, {}, ID2);
    expect(audios.length).toBe(before);
    expect(videoEl.muted).toBe(false);
    // a preview of the new media asks for the new media
    fireEvent.click(previewButton(0));
    expect(lastPrepare().mediaId).toBe('b');
  });

  it('the tools are at the side of the video, which scrolls by itself, and not above or below it (they once left it no height)', () => {
    open();
    const tools = screen.getByTestId('player-tools');
    expect(tools.contains(screen.getByTestId('audio-tracks'))).toBe(true);
    expect(tools.previousElementSibling).toBe(screen.getByTestId('player-video'));
    expect(tools.contains(screen.getByTestId('player-controls'))).toBe(false);
    expect(screen.getByTestId('player-video').contains(videoEl)).toBe(true);
  });

  it('a video opened as a file is previewed from where the host says it serves its media, and not without it', () => {
    const file = video({ id: 'f', mediaUrl: undefined, folder: 'file:///D:/Videos' });
    history = createMemoryHistory({ initialEntries: ['/player/G/x.mp4/Clips?id=f'] });
    view = render(
      <Router history={history}>
        <Route exact path='/player/:game/:video/:videoType'>
          <Player videos={[file]} />
        </Route>
      </Router>,
    );
    videoEl = document.querySelector('video')!;
    clock = drive(videoEl, { paused: false });
    fireEvent.loadedMetadata(videoEl);
    expect(videoEl.getAttribute('src')).toMatch(/^file:/);
    const answer = (over: any) => {
      const request = sent('MediaStreams').at(-1)!.data;
      deliver('MediaStreams', { requestId: request.requestId, mediaId: 'f', ok: true, durationSec: 300, hasVideo: true, streams: [stream(0), stream(1)], ...over });
    };
    answer({ mediaBase: BASE });
    fireEvent.click(previewButton(1));
    reply(lastPrepare());
    expect(audio().getAttribute('src')).toBe(`${BASE}/.pv/${ID1}.m4a`);
    view.unmount();
    view = render(
      <Router history={history}>
        <Route exact path='/player/:game/:video/:videoType'>
          <Player videos={[file]} />
        </Route>
      </Router>,
    );
    answer({ mediaBase: null });
    expect(screen.getByTestId('audio-extract-1')).toBeTruthy();
    expect(screen.queryByTestId('audio-preview-1')).toBeNull();
  });

  it('answers of another request are ignored, and one of this request for another media or track is a failure', () => {
    open();
    fireEvent.click(previewButton(0));
    const request = lastPrepare();
    deliver('AudioPreview', { requestId: 'other', mediaId: 'a', trackIndex: 0, ok: false, code: 'process_failed' });
    expect(status()).toContain('audioPreviewPreparing');
    act(() => listeners.slice().forEach((l) => l({ data: { message: 'AudioPreview', data: '{nope' } } as unknown as Event)));
    expect(status()).toContain('audioPreviewPreparing');
    reply(request, { trackIndex: 1 });
    expect(screen.getByTestId('audio-preview-status').getAttribute('role')).toBe('alert');
    expect(videoEl.muted).toBe(false);
  });

  it('does not accept an address that is not under the base of this media', () => {
    for (const url of [`http://evil.example/media/T/.pv/${ID1}.m4a`, `${BASE}/other/${ID1}.m4a`, `${BASE}/.pv/${ID2}.m4a`, 'javascript:alert(1)', `${BASE}/.pv/${ID1}.m4a?x=1`]) {
      posted.length = 0;
      const mounted = view;
      mounted?.unmount();
      open();
      fireEvent.click(previewButton(0));
      reply(lastPrepare(), { url });
      expect(status()).toContain('audioPreviewError_other');
      expect(audios.every((a) => a.getAttribute('src') == null || a.getAttribute('src') === '')).toBe(true);
      expect(videoEl.muted).toBe(false);
    }
  });

  it('a failure gives the original sound back, says why and does not ask again by itself; retry asks once more', () => {
    open();
    fireEvent.click(previewButton(0));
    reply(lastPrepare(), { ok: false, code: 'process_timed_out', previewId: undefined, url: undefined });
    expect(status()).toContain('audioPreviewError_process_timed_out');
    expect(videoEl.muted).toBe(false);
    for (let i = 0; i < 10; i++) fireEvent.timeUpdate(videoEl);
    act(() => {
      vi.advanceTimersByTime(PREVIEW_TIMEOUT_MS * 2);
    });
    seekVideo(200);
    expect(prepares()).toHaveLength(1);
    // the text of the host is never shown
    reply(lastPrepare());
    expect(videoEl.muted).toBe(false);
    fireEvent.click(screen.getByTestId('audio-preview-retry'));
    expect(prepares()).toHaveLength(2);
    expect(videoEl.muted).toBe(true);
    expect(status()).toContain('audioPreviewPreparing');
    reply(lastPrepare(), {}, ID2);
    loadAudio();
    expect(status()).toContain('audioPreviewPlaying');
  });

  it('gives up when the host does not answer', () => {
    open();
    fireEvent.click(previewButton(0));
    const request = lastPrepare();
    act(() => {
      vi.advanceTimersByTime(PREVIEW_TIMEOUT_MS + 1);
    });
    expect(status()).toContain('audioPreviewError_no_answer');
    expect(cancels().map((c) => c.data.requestId)).toEqual([request.requestId]);
    expect(videoEl.muted).toBe(false);
  });

  it('an error of the audio element is a failure, and so is a refused play', async () => {
    open();
    clock.currentTime = 100;
    ready();
    fireEvent(audio(), new Event('error'));
    expect(status()).toContain('audioPreviewError_playback_error');
    expect(videoEl.muted).toBe(false);
    fireEvent.click(screen.getByTestId('audio-preview-retry'));
    reply(lastPrepare(), {}, ID2);
    audios.at(-1)!.play = vi.fn(() => Promise.reject(Object.assign(new Error('x'), { name: 'NotAllowedError' })));
    loadAudio();
    await act(async () => {
      await Promise.resolve();
    });
    expect(status()).toContain('audioPreviewError_playback_error');
  });

  it('windows that never cover the video do not loop: it gives up after a few', () => {
    open();
    clock.currentTime = 100;
    fireEvent.click(previewButton(0));
    for (let i = 0; i < 8 && screen.getByTestId('audio-preview-status').getAttribute('role') !== 'alert'; i++) {
      reply(lastPrepare(), { startSec: 200 });
      act(() => {
        vi.advanceTimersByTime(PREVIEW_MIN_GAP_MS + 1);
      });
    }
    expect(status()).toContain('audioPreviewError_other');
    expect(prepares().length).toBeLessThanOrEqual(5);
    expect(videoEl.muted).toBe(false);
  });

  it('has no preview for a video that has no address of the host to trust', () => {
    videos.push(video({ id: 'c', fileName: 'z.mp4', folder: 'C:/Videos' }));
    try {
      open(true, 'c');
      expect(screen.queryByTestId('audio-preview-0')).toBeNull();
      expect(screen.getByTestId('audio-extract-0')).toBeTruthy();
    } finally {
      videos.pop();
    }
  });

  it('leaves normal playback alone: the sound of the video is the video\'s until a track is chosen', () => {
    open();
    expect(videoEl.muted).toBe(false);
    clock.currentTime = 50;
    fireEvent.play(videoEl);
    fireEvent.timeUpdate(videoEl);
    expect(audios).toHaveLength(0);
    expect(prepares()).toHaveLength(0);
    expect(cancels()).toHaveLength(0);
  });
});
