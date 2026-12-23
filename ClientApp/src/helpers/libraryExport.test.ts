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
  AUDIO_ERROR_CODES, AUDIO_FORMATS, AUDIO_STAGES, KNOWN_CODES, KNOWN_STAGES, MAX_EARLY, RESYNC_AFTER_MS, START_TIMEOUT_MS, exportErrorKey, exportStageKey,
  resetExportsForTests, shownFileName, toSegments, useExport,
} from './libraryExport';

const deliverRaw = (message: string, data: unknown) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data } } as unknown as Event));
  });
const deliver = (message: string, body: any) => deliverRaw(message, JSON.stringify(body));

const sent = (message?: string) => posted.filter((p) => message === undefined || p.message === message);
const requestId = () => sent('ExportStart').at(-1)!.data.requestId as string;
const SEGMENTS = [{ start: 1, end: 3 }, { start: 5.5, end: 9 }];

const started = (jobId = 'j1', over: any = {}) => deliver('ExportStarted', { requestId: requestId(), ok: true, jobId, ...over });
const progress = (fraction: number, over: any = {}) => deliver('ExportProgress', { jobId: 'j1', mediaId: 'm1', state: 'running', stage: 'running', fraction, ...over });
const result = (over: any = {}) => deliver('ExportResult', { jobId: 'j1', mediaId: 'm1', ok: true, state: 'done', kind: 'video', ...over });

const open = (mediaId: string | undefined = 'm1') => renderHook(({ id }) => useExport(id), { initialProps: { id: mediaId } });

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  resetExportsForTests();
  vi.useFakeTimers();
});
afterEach(() => {
  vi.useRealTimers();
  resetExportsForTests();
});

describe('the audio tracks of an export', () => {
  const tracks = (t?: number[]) => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS, t));
    return { hook, request: sent('ExportStart').at(-1)?.data.request };
  };

  it('leaves audioTracks out when none is given (the host keeps all), and sends the ones given, in order', () => {
    expect(tracks().request).toEqual({ kind: 'video', segments: SEGMENTS });
    expect(Object.keys(tracks(undefined).request)).not.toContain('audioTracks');
    posted.length = 0;
    resetExportsForTests();
    expect(tracks([2, 0]).request).toEqual({ kind: 'video', segments: SEGMENTS, audioTracks: [2, 0] });
  });

  it('sends an empty list as no audio, which is not the same as leaving it out', () => {
    expect(tracks([]).request).toEqual({ kind: 'video', segments: SEGMENTS, audioTracks: [] });
  });

  it.each([[[0, 0]], [[-1]], [[1.5]], [[Number.NaN]], [['0' as any]], [Array.from({ length: 65 }, (_, i) => i)]])('does not send %j', (bad) => {
    const { hook } = tracks(bad as number[]);
    expect(sent('ExportStart')).toEqual([]);
    expect(hook.current.state).toMatchObject({ phase: 'failed', code: 'invalid_request' });
  });
});

describe('starting an export', () => {
  it('sends the id of the media and the segments in seconds, and nothing that names a file', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    const starts = sent('ExportStart');
    expect(starts).toHaveLength(1);
    expect(starts[0].data).toEqual({ requestId: expect.any(String), mediaId: 'm1', request: { kind: 'video', segments: SEGMENTS } });
    expect(JSON.stringify(starts[0].data)).not.toMatch(/path|destination|file/i);
    expect(hook.current.state?.phase).toBe('starting');
  });

  it('does not send a second one while the first is in hand, in any phase', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    act(() => void hook.current.start(SEGMENTS));
    started();
    act(() => void hook.current.start(SEGMENTS));
    progress(0.4);
    act(() => void hook.current.start(SEGMENTS));
    act(() => hook.current.cancel());
    act(() => void hook.current.start(SEGMENTS));
    expect(sent('ExportStart')).toHaveLength(1);
  });

  it('does not send when there are no segments or no media, and says why by a code', () => {
    const { result: hook } = open();
    act(() => void hook.current.start([]));
    expect(sent('ExportStart')).toHaveLength(0);
    expect(hook.current.state).toMatchObject({ phase: 'failed', code: 'invalid_request' });
    const none = open('');
    act(() => void none.result.current.start(SEGMENTS));
    expect(sent()).toHaveLength(0);
  });

  it('can export again once the first ended', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    started();
    result();
    expect(hook.current.state?.phase).toBe('done');
    act(() => void hook.current.start(SEGMENTS));
    expect(sent('ExportStart')).toHaveLength(2);
    expect(hook.current.state).toMatchObject({ phase: 'starting', jobId: null, fraction: 0 });
  });
});

describe('the events of a job', () => {
  it('go from started to progress to the result, and the progress only moves forward', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    started();
    expect(hook.current.state).toMatchObject({ phase: 'running', jobId: 'j1' });
    progress(0.3, { stage: 'running' });
    progress(0.2);
    expect(hook.current.state?.fraction).toBe(0.3);
    progress(5, { stage: 'verifying' });
    expect(hook.current.state).toMatchObject({ fraction: 1, stage: 'verifying' });
    result();
    expect(hook.current.state).toMatchObject({ phase: 'done', fraction: 1, code: null });
  });

  it('do not bring a finished job back: a progress after the result is not shown', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    started();
    result({ ok: false, state: 'failed', code: 'process_failed' });
    progress(0.5);
    result();
    expect(hook.current.state).toMatchObject({ phase: 'failed', code: 'process_failed' });
  });

  it('keep what came before the answer that names the job, and apply it in order', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    progress(0.6);
    result();
    expect(hook.current.state?.phase).toBe('starting');
    started();
    expect(hook.current.state).toMatchObject({ phase: 'done', jobId: 'j1' });
  });

  it('keep only a few of what is not known yet', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    for (let i = 0; i < MAX_EARLY + 5; i++) deliver('ExportProgress', { jobId: `x${i}`, mediaId: 'm1', stage: 'running', fraction: 0.1 });
    started('x0');
    expect(hook.current.state).toMatchObject({ phase: 'running', fraction: 0 });
  });

  it('are ignored when they are of another media or another job', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    started();
    progress(0.5, { mediaId: 'other' });
    result({ mediaId: 'other' });
    deliver('ExportProgress', { jobId: 'j2', mediaId: 'm1', fraction: 0.9 });
    deliver('ExportResult', { jobId: 'j2', mediaId: 'm1', ok: true });
    expect(hook.current.state).toMatchObject({ phase: 'running', fraction: 0 });
  });

  it('of a job of another video do not show on this one', () => {
    const a = open('m1');
    const b = open('m2');
    act(() => void a.result.current.start(SEGMENTS));
    started('j1');
    expect(b.result.current.state).toBeUndefined();
    progress(0.5);
    expect(a.result.current.state?.fraction).toBe(0.5);
    expect(b.result.current.state).toBeUndefined();
  });

  it('give an answer for another request no effect, and a repeated answer no second job', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    deliver('ExportStarted', { requestId: 'someone-else', ok: true, jobId: 'jx' });
    expect(hook.current.state?.phase).toBe('starting');
    started('j1');
    deliver('ExportStarted', { requestId: requestId(), ok: true, jobId: 'j9' });
    expect(hook.current.state?.jobId).toBe('j1');
    expect(sent('ExportCancel')).toHaveLength(0);
  });

  it('survive malformed messages', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    started();
    for (const raw of ['{not json', 'null', '"text"', 42, undefined]) {
      deliverRaw('ExportProgress', raw);
      deliverRaw('ExportResult', raw);
      deliverRaw('ExportStarted', raw);
    }
    deliver('ExportProgress', { jobId: 'j1', mediaId: 'm1', fraction: 'lots', stage: { x: 1 } });
    deliver('ExportProgress', { jobId: { x: 1 } });
    expect(hook.current.state).toMatchObject({ phase: 'running', fraction: 0, stage: 'queued' });
    deliver('ExportResult', { jobId: 'j1', mediaId: 'm1', ok: 'yes' });
    expect(hook.current.state?.phase).toBe('failed');
  });
});

describe('a failure', () => {
  it('of the start is shown by its code', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    deliver('ExportStarted', { requestId: requestId(), ok: false, code: 'too_many_exports' });
    expect(hook.current.state).toMatchObject({ phase: 'failed', code: 'too_many_exports', jobId: null });
    expect(exportErrorKey(hook.current.state?.code)).toBe('exportError_too_many_exports');
  });

  it('of the job is shown by its code, and a start with no job id is a failure too', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    deliver('ExportStarted', { requestId: requestId(), ok: true });
    expect(hook.current.state).toMatchObject({ phase: 'failed', code: 'unexpected' });
    act(() => hook.current.dismiss());
    act(() => void hook.current.start(SEGMENTS));
    started();
    result({ ok: false, state: 'failed', code: 'verification_rejected', reason: 'C:\\secret\\ffmpeg said no', detail: 'stderr' });
    expect(hook.current.state).toMatchObject({ phase: 'failed', code: 'verification_rejected' });
    expect(JSON.stringify(hook.current.state)).not.toMatch(/secret|stderr|ffmpeg/);
  });

  it('with a code the interface does not know is the general one, and text from the host is never a key', () => {
    expect(exportErrorKey('some_new_code')).toBe('exportError_other');
    expect(exportErrorKey('C:\\Users\\x\\ffmpeg.exe: error')).toBe('exportError_other');
    expect(exportErrorKey(null)).toBe('exportError_other');
    expect(exportStageKey('whatever')).toBe('exportStage_running');
  });

  it('every code and stage has a text in English and in Portuguese', () => {
    for (const code of KNOWN_CODES) {
      expect((en.translation as any)[`exportError_${code}`], code).toBeTruthy();
      expect((pt.translation as any)[`exportError_${code}`], code).toBeTruthy();
    }
    for (const stage of KNOWN_STAGES) {
      expect((en.translation as any)[`exportStage_${stage}`], stage).toBeTruthy();
      expect((pt.translation as any)[`exportStage_${stage}`], stage).toBeTruthy();
    }
    for (const key of ['exportCancel', 'exportDismiss', 'exportDone', 'exportCancelled', 'exportError_other']) {
      expect((en.translation as any)[key]).toBeTruthy();
      expect((pt.translation as any)[key]).toBeTruthy();
    }
  });

  it('is the one of no answer when the host says nothing, and a late job is cancelled', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    const id = requestId();
    act(() => void vi.advanceTimersByTime(START_TIMEOUT_MS + 1));
    expect(hook.current.state).toMatchObject({ phase: 'failed', code: 'no_answer' });
    deliver('ExportStarted', { requestId: id, ok: true, jobId: 'late' });
    expect(sent('ExportCancel')).toEqual([{ message: 'ExportCancel', data: { jobId: 'late' } }]);
    expect(hook.current.state?.phase).toBe('failed');
  });
});

describe('cancelling', () => {
  it('tells the host once, and the result says it ended cancelled', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    started();
    act(() => hook.current.cancel());
    act(() => hook.current.cancel());
    expect(sent('ExportCancel')).toEqual([{ message: 'ExportCancel', data: { jobId: 'j1' } }]);
    expect(hook.current.state?.phase).toBe('cancelling');
    deliver('ExportCancelAck', { jobId: 'j1', ok: true });
    progress(0.4, { stage: 'cancelling' });
    expect(hook.current.state?.phase).toBe('cancelling');
    result({ ok: false, state: 'cancelled', code: 'cancelled' });
    expect(hook.current.state).toMatchObject({ phase: 'cancelled', code: null });
  });

  it('before the job has an id waits for the id and then tells the host', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    act(() => hook.current.cancel());
    expect(sent('ExportCancel')).toHaveLength(0);
    expect(hook.current.state?.phase).toBe('cancelling');
    started();
    expect(sent('ExportCancel')).toEqual([{ message: 'ExportCancel', data: { jobId: 'j1' } }]);
    result({ ok: false, state: 'cancelled', code: 'cancelled' });
    expect(hook.current.state?.phase).toBe('cancelled');
  });

  it('that came too late (the job ended) shows how the job ended', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    started();
    act(() => hook.current.cancel());
    deliver('ExportCancelAck', { jobId: 'j1', ok: false, code: 'not_running' });
    expect(sent('ExportResult')).toEqual([{ message: 'ExportResult', data: { jobId: 'j1' } }]);
    result();
    expect(hook.current.state?.phase).toBe('done');
  });

  it('that the host could not take leaves the job running and the button usable', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    started();
    act(() => hook.current.cancel());
    deliver('ExportCancelAck', { jobId: 'j1', ok: false, code: 'unexpected' });
    expect(hook.current.state?.phase).toBe('running');
    act(() => hook.current.cancel());
    expect(sent('ExportCancel')).toHaveLength(2);
  });

  it('does nothing for a job that ended', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    started();
    result();
    act(() => hook.current.cancel());
    expect(sent('ExportCancel')).toHaveLength(0);
  });
});

describe('closing the page and coming back', () => {
  it('keeps the events of the time away and asks the host where the job is', () => {
    const first = open();
    act(() => void first.result.current.start(SEGMENTS));
    started();
    first.unmount();
    progress(0.5);
    const again = open();
    expect(again.result.current.state).toMatchObject({ phase: 'running', fraction: 0.5, jobId: 'j1' });
    expect(sent('ExportProgress')).toEqual([{ message: 'ExportProgress', data: { jobId: 'j1' } }]);
    result();
    expect(again.result.current.state?.phase).toBe('done');
  });

  it('shows the result that was sent while the page was closed, and a job the host forgot as lost', () => {
    const first = open();
    act(() => void first.result.current.start(SEGMENTS));
    started();
    first.unmount();
    result();
    expect(open().result.current.state?.phase).toBe('done');

    const second = open('m2');
    act(() => void second.result.current.start(SEGMENTS));
    started('j2');
    second.unmount();
    const back = open('m2');
    deliver('ExportResult', { jobId: 'j2', mediaId: null, ok: false, state: 'unknown', code: 'unknown_job' });
    expect(back.result.current.state).toMatchObject({ phase: 'failed', code: 'unknown_job' });
  });

  it('keeps a job whose answer came while the page was closed', () => {
    const first = open();
    act(() => void first.result.current.start(SEGMENTS));
    first.unmount();
    started('j1');
    progress(0.2);
    expect(open().result.current.state).toMatchObject({ phase: 'running', fraction: 0.2 });
  });

  it('asks again when the host says nothing for a while (a connection that came back), and not when it does', () => {
    const { result: hook } = open();
    act(() => void hook.current.start(SEGMENTS));
    started();
    act(() => void vi.advanceTimersByTime(RESYNC_AFTER_MS / 2));
    progress(0.1);
    act(() => void vi.advanceTimersByTime(RESYNC_AFTER_MS - 1));
    expect(sent('ExportProgress')).toHaveLength(0);
    act(() => void vi.advanceTimersByTime(RESYNC_AFTER_MS));
    expect(sent('ExportProgress').length).toBeGreaterThan(0);
    expect(sent('ExportProgress')[0].data).toEqual({ jobId: 'j1' });
    result();
    posted.length = 0;
    act(() => void vi.advanceTimersByTime(RESYNC_AFTER_MS * 3));
    expect(sent()).toHaveLength(0);
  });
});

describe('an audio export', () => {
  const audio = (track = 1, format = 'm4a', segments = SEGMENTS) => {
    const { result: hook } = open();
    let ok = false;
    act(() => void (ok = hook.current.startAudio(segments, track, format)));
    return { hook, ok, request: sent('ExportStart').at(-1)?.data.request };
  };

  it('sends kind audio, the segments, exactly one track and the format, and nothing that names a file', () => {
    const { ok, request } = audio(2, 'flac');
    expect(ok).toBe(true);
    expect(request).toEqual({ kind: 'audio', segments: SEGMENTS, audioTracks: [2], format: 'flac' });
    expect(Object.keys(sent('ExportStart')[0].data).sort()).toEqual(['mediaId', 'request', 'requestId']);
  });

  it.each(AUDIO_FORMATS)('takes the format %s', (format) => {
    expect(audio(0, format).request.format).toBe(format);
  });

  it('refuses a format the host does not take, a track that is not an index and empty segments, by a code and without sending', () => {
    for (const [track, format] of [[0, 'mp3'], [0, '../x'], [0, 'M4A'], [-1, 'm4a'], [1.5, 'm4a'], [NaN, 'm4a'], [64, 'm4a']] as [number, string][]) {
      posted.length = 0;
      resetExportsForTests();
      const { hook, ok } = audio(track, format);
      expect(ok, `${track} ${format}`).toBe(false);
      expect(sent('ExportStart')).toHaveLength(0);
      expect(hook.current.state).toMatchObject({ phase: 'failed', code: 'invalid_request', kind: 'audio' });
    }
    posted.length = 0;
    resetExportsForTests();
    expect(audio(0, 'm4a', []).ok).toBe(false);
    expect(sent('ExportStart')).toHaveLength(0);
  });

  it('keeps the one job per media rule across kinds, in both directions', () => {
    const { hook } = audio();
    act(() => void hook.current.start(SEGMENTS));
    expect(sent('ExportStart')).toHaveLength(1);
    expect(hook.current.state?.kind).toBe('audio');
    started();
    result();
    act(() => void hook.current.start(SEGMENTS));
    expect(sent('ExportStart')).toHaveLength(2);
    expect(hook.current.state?.kind).toBe('video');
    act(() => void hook.current.startAudio(SEGMENTS, 0, 'wav'));
    expect(sent('ExportStart')).toHaveLength(2);
  });

  it('is not blocked by a job of another media', () => {
    const { result: other } = open('m2');
    act(() => void other.current.startAudio(SEGMENTS, 0, 'wav'));
    const { result: hook } = open('m1');
    act(() => void hook.current.startAudio(SEGMENTS, 0, 'wav'));
    expect(sent('ExportStart')).toHaveLength(2);
  });

  it('keeps kind, format and track in the state, and the name of the file only as something to show', () => {
    const { hook } = audio(3, 'wav');
    expect(hook.current.state).toMatchObject({ kind: 'audio', format: 'wav', track: 3, fileName: null });
    started();
    result({ path: 'take-audio.wav', kind: 'audio' });
    expect(hook.current.state).toMatchObject({ phase: 'done', kind: 'audio', fileName: 'take-audio.wav' });
    expect(JSON.stringify(sent().map((p) => p.data))).not.toContain('take-audio');
  });

  it('believes the kind of the result only when it is video or audio', () => {
    const { hook } = audio();
    started();
    result({ kind: 'nope', path: 'a.m4a' });
    expect(hook.current.state?.kind).toBe('audio');
  });

  it('records the kind of a failure and of a cancellation too', () => {
    const { hook } = audio();
    started();
    result({ ok: false, state: 'failed', code: 'process_failed', kind: 'audio' });
    expect(hook.current.state).toMatchObject({ phase: 'failed', kind: 'audio' });
    act(() => hook.current.dismiss());
    act(() => void hook.current.start(SEGMENTS));
    started('j2');
    deliver('ExportResult', { jobId: 'j2', mediaId: 'm1', ok: false, state: 'cancelled', code: 'cancelled', kind: 'video' });
    expect(hook.current.state).toMatchObject({ phase: 'cancelled', kind: 'video' });
  });

  it('can be cancelled before the host names the job, and once it did', () => {
    const { hook } = audio();
    act(() => hook.current.cancel());
    expect(sent('ExportCancel')).toHaveLength(0);
    started();
    expect(sent('ExportCancel')).toEqual([{ message: 'ExportCancel', data: { jobId: 'j1' } }]);
    result({ ok: false, state: 'cancelled', code: 'cancelled', kind: 'audio' });
    expect(hook.current.state).toMatchObject({ phase: 'cancelled', kind: 'audio' });
  });

  it('can fail before asking (the length is not known) by its own code, but never over a job in hand', () => {
    const { result: hook } = open();
    act(() => hook.current.fail('audio', 'unknown_duration'));
    expect(hook.current.state).toMatchObject({ phase: 'failed', code: 'unknown_duration', kind: 'audio' });
    expect(sent('ExportStart')).toHaveLength(0);
    act(() => hook.current.dismiss());
    act(() => void hook.current.startAudio(SEGMENTS, 0, 'm4a'));
    act(() => hook.current.fail('audio', 'unknown_duration'));
    expect(hook.current.state?.phase).toBe('starting');
  });

  it('has its own words for the codes and stages that speak of the clip, in English and in Portuguese', () => {
    for (const code of AUDIO_ERROR_CODES) {
      expect(KNOWN_CODES.includes(code) || code === 'other', code).toBe(true);
      expect(exportErrorKey(code, 'audio')).toBe(`exportAudioError_${code}`);
      expect((en.translation as any)[`exportAudioError_${code}`], code).toBeTruthy();
      expect((pt.translation as any)[`exportAudioError_${code}`], code).toBeTruthy();
    }
    for (const stage of AUDIO_STAGES) {
      expect(exportStageKey(stage, 'audio')).toBe(`exportAudioStage_${stage}`);
      expect((en.translation as any)[`exportAudioStage_${stage}`], stage).toBeTruthy();
      expect((pt.translation as any)[`exportAudioStage_${stage}`], stage).toBeTruthy();
    }
    expect(exportErrorKey('unknown_media', 'audio')).toBe('exportError_unknown_media');
    expect(exportErrorKey('rm -rf', 'audio')).toBe('exportAudioError_other');
    expect(exportErrorKey('process_failed')).toBe('exportError_process_failed');
    expect(exportStageKey('cancelling', 'audio')).toBe('exportStage_cancelling');
    expect(exportStageKey('weird', 'video')).toBe('exportStage_running');
    for (const key of ['exportAudioDone', 'exportAudioDoneNamed', 'exportAudioCancelled', 'audioExtract', 'audioExtractTrack', 'audioExtractFormat', 'audioExtractNoteFull', 'audioExtractNoteCuts', ...AUDIO_FORMATS.map((f) => `audioFormat_${f}`)]) {
      expect((en.translation as any)[key], key).toBeTruthy();
      expect((pt.translation as any)[key], key).toBeTruthy();
    }
  });
});

describe('the name of a published file', () => {
  it('is shown only when it is a plain name', () => {
    expect(shownFileName('a.m4a')).toBe('a.m4a');
    expect(shownFileName('  2026_01_01-audio (2).flac ')).toBe('2026_01_01-audio (2).flac');
    for (const bad of ['', '  ', '.', '..', 'a/b.m4a', 'a\\b.m4a', 'C:\\x.wav', 'a\u0000.m4a', 'a\n.m4a', 'x'.repeat(201), null, undefined, 5, {}]) {
      expect(shownFileName(bad), String(bad)).toBeNull();
    }
  });
});

describe('the segments', () => {
  it('are in seconds inside the video, and what is empty or not a number is left out', () => {
    expect(toSegments([{ start: 10, duration: 20 }], 100)).toEqual([{ start: 10, end: 30 }]);
    expect(toSegments([{ start: 90, duration: 50 }], 100)).toEqual([{ start: 90, end: 100 }]);
    expect(toSegments([{ start: -5, duration: 10 }], 100)).toEqual([{ start: 0, end: 5 }]);
    expect(toSegments([{ start: 120, duration: 5 }, { start: NaN, duration: 5 }, { start: 5, duration: 0 }, { start: 5, duration: Infinity }, { start: 5, duration: -3 }], 100)).toEqual([]);
    expect(toSegments([{ start: 1, duration: 2 }], NaN)).toEqual([]);
    expect(toSegments([{ start: 1, duration: 2 }], 0)).toEqual([]);
  });
});
