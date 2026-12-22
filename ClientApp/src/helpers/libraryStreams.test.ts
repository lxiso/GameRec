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

import en from '../internationalization/locales/en.json';
import pt from '../internationalization/locales/pt.json';
import {
  KNOWN_STREAM_CODES,
  STREAMS_TIMEOUT_MS,
  audioTracksForExport,
  parseStreams, trackName,
  streamsErrorKey,
  useAudioSelection,
  useMediaStreams,
} from './libraryStreams';

const deliver = (body: any, message = 'MediaStreams') =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: typeof body === 'string' ? body : JSON.stringify(body) } } as unknown as Event));
  });
const lastRequest = () => posted.filter((p) => p.message === 'MediaStreams').pop()!.data;
const stream = (index: number, over: any = {}) => ({ index, codec: 'aac', channels: 2, title: null, durationSec: 60, ...over });
const answer = (over: any = {}) => ({
  requestId: lastRequest().requestId, mediaId: lastRequest().mediaId, ok: true, durationSec: 60, hasVideo: true, streams: [stream(0), stream(1)], ...over,
});

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  vi.useFakeTimers();
});
afterEach(() => vi.useRealTimers());

describe('parseStreams', () => {
  it('reads the streams the host listed, sorted by index, with a clean title', () => {
    const out = parseStreams([stream(1, { title: '  Mic\u0000\u0007  ' }), stream(0, { title: 'x'.repeat(200) })])!;
    expect(out.map((s) => s.index)).toEqual([0, 1]);
    expect(out[0].title).toHaveLength(80);
    expect(out[1].title).toBe('Mic');
  });

  it('refuses a list that cannot be trusted: repeated, fractional, negative, out of range or non-numeric indexes', () => {
    expect(parseStreams([stream(0), stream(0)])).toBeNull();
    expect(parseStreams([stream(0.5)])).toBeNull();
    expect(parseStreams([stream(-1)])).toBeNull();
    expect(parseStreams([stream(0), stream(5)])).toBeNull();
    expect(parseStreams([stream('0' as any)])).toBeNull();
    expect(parseStreams([stream(null as any)])).toBeNull();
    expect(parseStreams([null])).toBeNull();
    expect(parseStreams('x')).toBeNull();
    expect(parseStreams({ length: 1 })).toBeNull();
    expect(parseStreams(Array.from({ length: 65 }, (_, i) => stream(i)))).toBeNull();
  });

  it('turns what is not a usable codec, channel count, title or duration into unknown instead of failing', () => {
    const [s] = parseStreams([{ index: 0, codec: 7, channels: -2, title: '   ', durationSec: -1 }])!;
    expect(s).toEqual({ index: 0, codec: null, channels: null, title: null, durationSec: null });
    expect(parseStreams([stream(0, { durationSec: NaN })])![0].durationSec).toBeNull();
    expect(parseStreams([stream(0, { durationSec: 1e300 })])![0].durationSec).toBeNull();
    expect(parseStreams([stream(0, { channels: 1.5 })])![0].channels).toBeNull();
  });

  it('names a track by what the recorder wrote, then by its title, then by its number', () => {
    const t = ((key: string, o?: any) => (o ? `${key}:${o.name ?? o.n}` : key)) as any;
    const out = parseStreams([
      stream(0, { title: 'x', kind: 'combined', label: null }),
      stream(1, { title: 'x', kind: 'input', label: ' Mic\u0007 ' }),
      stream(2, { title: 'In the file', kind: 'application', label: 7 }),
      stream(3, { title: 'In the file', kind: 'other', label: 'not trusted' }),
      stream(4, { title: null }),
      stream(5, { kind: 'output', label: 'Default Device' }),
      stream(6, { kind: 'input', label: 'Default Device' }),
      stream(7, { title: 'In the file', kind: 'input', label: null }),
    ])!;
    expect(out.map((s) => trackName(s, t))).toEqual(['audioTrackCombined', 'audioTrackInput:Mic', 'In the file', 'In the file', 'audioTrackN:5', 'audioTrackOutput:Default Device', 'audioTrackInput:Default Device', 'In the file']);
  });

  it('accepts an empty list (a source with no audio)', () => {
    expect(parseStreams([])).toEqual([]);
  });
});

describe('audioTracksForExport', () => {
  const streams = parseStreams([stream(0), stream(1), stream(2)])!;
  it('is undefined for all (the host default), the kept indexes for some, [] for none', () => {
    expect(audioTracksForExport(streams, [])).toBeUndefined();
    expect(audioTracksForExport(streams, [1])).toEqual([0, 2]);
    expect(audioTracksForExport(streams, [0, 1, 2])).toEqual([]);
  });
  it('does not count an index that is not a stream of the media', () => {
    expect(audioTracksForExport(streams, [9])).toBeUndefined();
  });
  it('is undefined for a media with no audio', () => {
    expect(audioTracksForExport([], [])).toBeUndefined();
  });
});

describe('streamsErrorKey', () => {
  it('maps a known code and shows the general text for any other', () => {
    expect(streamsErrorKey('unreadable_source')).toBe('audioTracksError_unreadable_source');
    expect(streamsErrorKey('what')).toBe('audioTracksError_other');
    expect(streamsErrorKey('cancelled')).toBe('audioTracksError_other');
    expect(streamsErrorKey('unexpected')).toBe('audioTracksError_other');
    expect(streamsErrorKey(null)).toBe('audioTracksError_other');
  });
});

describe('the texts', () => {
  const keys = [
    'audioTracksTitle', 'audioTracksLoading', 'audioTracksNone', 'audioTracksRetry', 'audioTracksAll', 'audioTracksMute', 'audioTrackN',
    'audioChannelsMono', 'audioChannelsStereo', 'audioChannelsN', 'audioTracksExportNote', 'audioTracksMutedNote', 'audioTracksError_other',
    ...KNOWN_STREAM_CODES.map((c) => `audioTracksError_${c}`),
  ];
  it.each([['en', en], ['pt', pt]])('has every key in %s', (_, locale) => {
    for (const key of keys) expect(typeof (locale as any).translation[key], key).toBe('string');
  });
  it('has the same interpolation names in en and pt', () => {
    const names = (s: string) => (s.match(/{{w+}}/g) ?? []).sort().join();
    for (const key of keys) expect(names((pt as any).translation[key]), key).toBe(names((en as any).translation[key]));
  });
});

describe('useMediaStreams', () => {
  it('asks by the media id only, and reads a correlated answer', () => {
    const { result } = renderHook(() => useMediaStreams('m1'));
    expect(result.current.status).toBe('loading');
    expect(posted).toHaveLength(1);
    expect(posted[0].data).toEqual({ requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/), mediaId: 'm1' });
    deliver(answer());
    expect(result.current.status).toBe('ready');
    expect(result.current.streams.map((s) => s.index)).toEqual([0, 1]);
    expect(result.current.durationSec).toBe(60);
    expect(result.current.hasVideo).toBe(true);
  });

  it('does nothing and shows nothing without a media id', () => {
    const { result } = renderHook(() => useMediaStreams(undefined));
    expect(result.current.status).toBe('idle');
    expect(posted).toEqual([]);
    expect(listeners).toEqual([]);
  });

  it('ignores malformed messages, answers of another request or media, other messages, and keeps waiting', () => {
    const { result } = renderHook(() => useMediaStreams('m1'));
    deliver('not json');
    deliver('[1,2]');
    deliver('null');
    deliver(answer({ requestId: 'other' }));
    deliver(answer({ requestId: undefined }));
    deliver(answer({ mediaId: 'm2' }));
    deliver(answer({ mediaId: undefined }));
    deliver(answer(), 'ExportResult');
    act(() => {
      listeners.slice().forEach((l) => l({ data: { message: 'MediaStreams' } } as unknown as Event));
      listeners.slice().forEach((l) => l({} as unknown as Event));
    });
    expect(result.current.status).toBe('loading');
    deliver(answer());
    expect(result.current.status).toBe('ready');
  });

  it('fails by code, and by invalid_response when the streams are malformed or have duplicate indexes', () => {
    const a = renderHook(() => useMediaStreams('m1'));
    deliver(answer({ ok: false, code: 'unreadable_source', streams: [] }));
    expect(a.result.current).toMatchObject({ status: 'failed', code: 'unreadable_source', streams: [] });
    a.unmount();

    const b = renderHook(() => useMediaStreams('m1'));
    deliver(answer({ streams: [stream(0), stream(0)] }));
    expect(b.result.current).toMatchObject({ status: 'failed', code: 'invalid_response', streams: [] });
    b.unmount();

    const c = renderHook(() => useMediaStreams('m1'));
    deliver(answer({ streams: 'x' }));
    expect(c.result.current.code).toBe('invalid_response');
    c.unmount();

    const d = renderHook(() => useMediaStreams('m1'));
    deliver(answer({ ok: 'yes' }));
    expect(d.result.current).toMatchObject({ status: 'failed', code: 'unexpected' });
  });

  it('gives up after the timeout, and a late answer to the abandoned request is not applied', () => {
    const { result } = renderHook(() => useMediaStreams('m1'));
    const late = answer();
    act(() => void vi.advanceTimersByTime(STREAMS_TIMEOUT_MS + 1));
    expect(result.current).toMatchObject({ status: 'failed', code: 'no_answer' });
    deliver(late);
    expect(result.current.status).toBe('failed');
  });

  it('retries with a new request, and the answer to the first request is ignored', () => {
    const { result } = renderHook(() => useMediaStreams('m1'));
    const first = answer();
    act(() => void vi.advanceTimersByTime(STREAMS_TIMEOUT_MS + 1));
    act(() => result.current.retry());
    expect(result.current.status).toBe('loading');
    const requests = posted.filter((p) => p.message === 'MediaStreams');
    expect(requests).toHaveLength(2);
    expect(requests[1].data.requestId).not.toBe(requests[0].data.requestId);
    deliver(first);
    expect(result.current.status).toBe('loading');
    deliver(answer({ streams: [stream(0)] }));
    expect(result.current.status).toBe('ready');
    expect(result.current.streams).toHaveLength(1);
  });

  it('starts over for another media: the streams of the first are not the second\'s, and its late answer is ignored', () => {
    const { result, rerender } = renderHook(({ id }) => useMediaStreams(id), { initialProps: { id: 'm1' } });
    const first = answer();
    rerender({ id: 'm2' });
    expect(result.current).toMatchObject({ status: 'loading', streams: [] });
    deliver(first);
    expect(result.current.status).toBe('loading');
    deliver(answer({ streams: [stream(0)] }));
    expect(result.current.streams).toHaveLength(1);
    expect(posted.map((p) => p.data.mediaId)).toEqual(['m1', 'm2']);
  });

  it('shows no stale streams for one render when the media changes, and stops listening on unmount and after the answer', () => {
    const { result, rerender, unmount } = renderHook(({ id }) => useMediaStreams(id), { initialProps: { id: 'm1' as string | undefined } });
    deliver(answer());
    expect(result.current.status).toBe('ready');
    rerender({ id: undefined });
    expect(result.current.status).toBe('idle');
    expect(result.current.streams).toEqual([]);
    rerender({ id: 'm1' });
    unmount();
    expect(listeners).toEqual([]);
  });

  it('uses the first answer only', () => {
    const { result } = renderHook(() => useMediaStreams('m1'));
    const ok = answer();
    deliver(ok);
    deliver({ ...ok, streams: [stream(0)] });
    deliver({ ...ok, ok: false, code: 'unexpected' });
    expect(result.current.status).toBe('ready');
    expect(result.current.streams).toHaveLength(2);
  });

  it('supports a source with no audio', () => {
    const { result } = renderHook(() => useMediaStreams('m1'));
    deliver(answer({ streams: [] }));
    expect(result.current).toMatchObject({ status: 'ready', streams: [] });
  });
});

describe('useAudioSelection', () => {
  const streams = parseStreams([stream(0), stream(1), stream(2)])!;

  it('keeps all by default and sends nothing for it', () => {
    const { result } = renderHook(() => useAudioSelection(streams, 'ready'));
    expect(result.current.selected).toEqual([0, 1, 2]);
    expect(result.current.exportTracks).toBeUndefined();
    expect(result.current.muted).toBe(false);
  });

  it('toggles tracks, selects none (mute) and all again', () => {
    const { result } = renderHook(() => useAudioSelection(streams, 'ready'));
    act(() => result.current.toggle(1));
    expect(result.current.exportTracks).toEqual([0, 2]);
    act(() => result.current.toggle(1));
    expect(result.current.exportTracks).toBeUndefined();
    act(() => result.current.selectNone());
    expect(result.current.exportTracks).toEqual([]);
    expect(result.current.muted).toBe(true);
    act(() => result.current.selectAll());
    expect(result.current.exportTracks).toBeUndefined();
  });

  it('starts again with all when the streams are a new load', () => {
    const { result, rerender } = renderHook(({ s }) => useAudioSelection(s, 'ready'), { initialProps: { s: streams } });
    act(() => result.current.selectNone());
    const reloaded = parseStreams([stream(0), stream(1), stream(2)])!;
    rerender({ s: reloaded });
    expect(result.current.exportTracks).toBeUndefined();
    expect(result.current.selected).toEqual([0, 1, 2]);
  });

  it('is not muted and sends nothing for a media with no audio or while the streams are not known', () => {
    const none = renderHook(() => useAudioSelection([], 'ready'));
    expect(none.result.current.exportTracks).toBeUndefined();
    expect(none.result.current.muted).toBe(false);
    const loading = renderHook(() => useAudioSelection(streams, 'loading'));
    act(() => loading.result.current.selectNone());
    expect(loading.result.current.exportTracks).toBeUndefined();
    expect(loading.result.current.muted).toBe(false);
  });
});
