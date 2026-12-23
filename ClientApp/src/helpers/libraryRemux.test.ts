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
import { BATCH_PAUSE_MS, BUSY_RETRY_MS, KNOWN_CODES, MAX_ASKED, SUGGEST_TIMEOUT_MS, parseSuggestion, remuxErrorKey, useLibraryRemux } from './libraryRemux';

const deliver = (message: string, body: any) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });

const sent = (message?: string) => posted.filter((p) => message === undefined || p.message === message);
const candidate = (over: any = {}) => ({ path: 'C:\\v\\a.mp4', fileName: 'a.mp4', size: 5, durationSec: 90.4, originalDurationSec: 90, deltaSec: 0.4, stamp: '5:1', newMediaId: null, ...over });
const suggestion = (mediaId: string, over: any = {}) => ({ requestId: sent('LibraryRemuxSuggest').at(-1)!.data.requestId, mediaId, ok: true, candidate: candidate(), ...over });

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  vi.useFakeTimers();
});
afterEach(() => vi.useRealTimers());

describe('the questions to the host', () => {
  it('are not asked while the view is not the one of what is missing', () => {
    renderHook(() => useLibraryRemux(['m1'], 1, false));
    expect(sent()).toHaveLength(0);
  });

  it('are asked one at a time, in order, and read only: the host is asked what looks like it, nothing else', () => {
    const { result } = renderHook(() => useLibraryRemux(['m1', 'm2'], 1, true));
    expect(sent()).toHaveLength(1);
    expect(sent()[0].message).toBe('LibraryRemuxSuggest');
    expect(sent()[0].data).toEqual({ requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/), mediaId: 'm1' });
    // the second waits for the first
    deliver('LibraryRemuxSuggestion', suggestion('m1', { ok: false, code: 'NoCandidate', candidate: undefined }));
    expect(sent()).toHaveLength(2);
    expect(sent()[1].data.mediaId).toBe('m2');
    deliver('LibraryRemuxSuggestion', suggestion('m2'));
    expect(Object.keys(result.current.suggestions)).toEqual(['m2']);
    // no yes was sent by asking
    expect(sent('LibraryRemuxAccept')).toHaveLength(0);
  });

  it('are in batches of the cap, one at a time, and the ones past the cap are asked too (the 21st is not left out)', () => {
    const ids = Array.from({ length: MAX_ASKED + 5 }, (_, i) => `m${i}`);
    const { result } = renderHook(() => useLibraryRemux(ids, 1, true));
    const none = (id: string) => suggestion(id, { ok: false, code: 'NoCandidate', candidate: undefined });
    for (let i = 0; i < MAX_ASKED; i++) {
      expect(sent('LibraryRemuxSuggest')).toHaveLength(i + 1);
      deliver('LibraryRemuxSuggestion', none(ids[i]));
    }
    // the batch is over: a pause, not a flood
    expect(sent('LibraryRemuxSuggest')).toHaveLength(MAX_ASKED);
    act(() => {
      vi.advanceTimersByTime(BATCH_PAUSE_MS + 1);
    });
    expect(sent('LibraryRemuxSuggest')).toHaveLength(MAX_ASKED + 1);
    expect(sent('LibraryRemuxSuggest')[MAX_ASKED].data.mediaId).toBe(ids[MAX_ASKED]);
    // the 21st has an offer and it is shown
    deliver('LibraryRemuxSuggestion', suggestion(ids[MAX_ASKED]));
    expect(Object.keys(result.current.suggestions)).toEqual([ids[MAX_ASKED]]);
    for (let i = MAX_ASKED + 1; i < ids.length; i++) deliver('LibraryRemuxSuggestion', none(ids[i]));
    expect(sent('LibraryRemuxSuggest').map((p) => p.data.mediaId)).toEqual(ids);
    // the offer stays; nothing is asked again without a new revision
    expect(Object.keys(result.current.suggestions)).toEqual([ids[MAX_ASKED]]);
  });

  it('are not restarted from the first by a dismissal or by the list changing: what was answered is not asked again', () => {
    const ids = ['m1', 'm2', 'm3'];
    const { result, rerender } = renderHook(({ ids }) => useLibraryRemux(ids, 1, true), { initialProps: { ids } });
    deliver('LibraryRemuxSuggestion', suggestion('m1'));
    expect(sent('LibraryRemuxSuggest').map((p) => p.data.mediaId)).toEqual(['m1', 'm2']);
    act(() => result.current.dismiss('m1'));
    rerender({ ids: ['m2', 'm3'] });
    deliver('LibraryRemuxSuggestion', { ...suggestion('m2'), requestId: sent('LibraryRemuxSuggest').at(-1)!.data.requestId });
    deliver('LibraryRemuxSuggestion', suggestion('m3', { ok: false, code: 'NoCandidate', candidate: undefined }));
    const asks = sent('LibraryRemuxSuggest').map((p) => p.data.mediaId);
    expect(asks.filter((id) => id === 'm1')).toHaveLength(1);
    expect(asks).toContain('m3');
    expect(Object.keys(result.current.suggestions)).toEqual(['m2']);
  });

  it('are asked again when the library changes, because the file may come after the video is marked missing', () => {
    const { rerender } = renderHook(({ revision }) => useLibraryRemux(['m1'], revision, true), { initialProps: { revision: 1 } });
    deliver('LibraryRemuxSuggestion', suggestion('m1', { ok: false, code: 'NoCandidate', candidate: undefined }));
    rerender({ revision: 2 });
    expect(sent('LibraryRemuxSuggest')).toHaveLength(2);
  });

  it('go on after a request that is never answered', () => {
    renderHook(() => useLibraryRemux(['m1', 'm2'], 1, true));
    act(() => {
      vi.advanceTimersByTime(SUGGEST_TIMEOUT_MS + 1);
    });
    expect(sent('LibraryRemuxSuggest').map((p) => p.data.mediaId)).toEqual(['m1', 'm2']);
  });

  it('are asked again after a pause when the host was busy', () => {
    renderHook(() => useLibraryRemux(['m1'], 1, true));
    deliver('LibraryRemuxSuggestion', suggestion('m1', { ok: false, code: 'Busy', candidate: undefined }));
    expect(sent('LibraryRemuxSuggest')).toHaveLength(1);
    act(() => {
      vi.advanceTimersByTime(BUSY_RETRY_MS + 1);
    });
    expect(sent('LibraryRemuxSuggest')).toHaveLength(2);
  });

  it('are not answered by a message for another request or that cannot be read', () => {
    const { result } = renderHook(() => useLibraryRemux(['m1'], 1, true));
    deliver('LibraryRemuxSuggestion', { ...suggestion('m1'), requestId: 'outro' });
    act(() => {
      listeners.slice().forEach((l) => l({ data: { message: 'LibraryRemuxSuggestion', data: '{not json' } } as unknown as Event));
    });
    expect(result.current.suggestions).toEqual({});
  });
});

describe('what the host offers', () => {
  it('is kept, and gone when the host stops offering it', () => {
    const { result, rerender } = renderHook(({ revision }) => useLibraryRemux(['m1'], revision, true), { initialProps: { revision: 1 } });
    deliver('LibraryRemuxSuggestion', suggestion('m1'));
    expect(result.current.suggestions.m1.candidate.fileName).toBe('a.mp4');
    rerender({ revision: 2 });
    deliver('LibraryRemuxSuggestion', suggestion('m1', { ok: false, code: 'DurationMismatch', candidate: undefined }));
    expect(result.current.suggestions).toEqual({});
  });

  it('is not shown for a video that is not missing any more', () => {
    const { result, rerender } = renderHook(({ ids }) => useLibraryRemux(ids, 1, true), { initialProps: { ids: ['m1'] } });
    deliver('LibraryRemuxSuggestion', suggestion('m1'));
    rerender({ ids: [] });
    expect(result.current.suggestions).toEqual({});
  });

  it('is only the answers that a user can do something with: a block with a file is shown, another refusal is not', () => {
    expect(parseSuggestion({ ok: false, code: 'NewItemHasUserData', candidate: candidate({ newMediaId: 'n1' }) }, 'm1')).toMatchObject({ ok: false, code: 'NewItemHasUserData', candidate: { newMediaId: 'n1' } });
    expect(parseSuggestion({ ok: false, code: 'DurationMismatch', candidate: candidate() }, 'm1')).toBeNull();
    expect(parseSuggestion({ ok: true, candidate: { path: 1 } }, 'm1')).toBeNull();
    expect(parseSuggestion({ ok: true }, 'm1')).toBeNull();
    expect(parseSuggestion({ ok: true, candidate: candidate({ size: 'x', durationSec: NaN }) }, 'm1')!.candidate).toMatchObject({ size: 0, durationSec: 0 });
  });

  it('is turned down by the user for as long as the page is open, without asking the host again for it', () => {
    const { result } = renderHook(() => useLibraryRemux(['m1', 'm2'], 1, true));
    deliver('LibraryRemuxSuggestion', suggestion('m1'));
    deliver('LibraryRemuxSuggestion', suggestion('m2'));
    act(() => result.current.dismiss('m1'));
    expect(Object.keys(result.current.suggestions)).toEqual(['m2']);
    expect(sent('LibraryRemuxAccept')).toHaveLength(0);
    expect(sent('LibraryRemuxSuggest').filter((p) => p.data.mediaId === 'm1')).toHaveLength(1);
  });
});

describe('the yes', () => {
  const offered = () => {
    const hook = renderHook(() => useLibraryRemux(['m1'], 1, true));
    deliver('LibraryRemuxSuggestion', suggestion('m1', { candidate: candidate({ newMediaId: 'n1' }) }));
    return hook;
  };

  it('is sent only when accept is called, with the path and the stamp the host gave, for that video', () => {
    const { result } = offered();
    expect(sent('LibraryRemuxAccept')).toHaveLength(0);
    act(() => result.current.accept('m1'));
    const [yes] = sent('LibraryRemuxAccept');
    expect(yes.data).toEqual({ requestId: expect.any(String), mediaId: 'm1', path: 'C:\\v\\a.mp4', stamp: '5:1' });
    expect(result.current.accepting).toBe('m1');
  });

  it('is not sent for a video that has no suggestion, or one that cannot be accepted', () => {
    const { result } = renderHook(() => useLibraryRemux(['m1'], 1, true));
    act(() => result.current.accept('m1'));
    deliver('LibraryRemuxSuggestion', suggestion('m1', { ok: false, code: 'NewItemHasUserData', candidate: candidate({ newMediaId: 'n1' }) }));
    expect(result.current.suggestions.m1.ok).toBe(false);
    act(() => result.current.accept('m1'));
    act(() => result.current.accept('outro'));
    expect(sent('LibraryRemuxAccept')).toHaveLength(0);
  });

  it('is sent once while the host works', () => {
    const { result } = offered();
    act(() => result.current.accept('m1'));
    act(() => result.current.accept('m1'));
    expect(sent('LibraryRemuxAccept')).toHaveLength(1);
  });

  it('is done when the host says so, and the suggestion goes away', () => {
    const { result } = offered();
    act(() => result.current.accept('m1'));
    deliver('LibraryRemuxResult', { requestId: sent('LibraryRemuxAccept')[0].data.requestId, mediaId: 'm1', ok: true, removedMediaId: 'n1' });
    expect(result.current.outcome).toEqual({ mediaId: 'm1', ok: true });
    expect(result.current.accepting).toBeNull();
    expect(result.current.suggestions).toEqual({});
  });

  it('says why when it was refused and keeps the suggestion, and ignores an answer to another request', () => {
    const { result } = offered();
    act(() => result.current.accept('m1'));
    deliver('LibraryRemuxResult', { requestId: 'outro', mediaId: 'm1', ok: true });
    expect(result.current.accepting).toBe('m1');
    deliver('LibraryRemuxResult', { requestId: sent('LibraryRemuxAccept')[0].data.requestId, mediaId: 'm1', ok: false, code: 'SuggestionStale' });
    expect(result.current.outcome).toEqual({ mediaId: 'm1', ok: false, code: 'SuggestionStale' });
    expect(result.current.suggestions.m1).toBeDefined();
    act(() => result.current.dismissOutcome());
    expect(result.current.outcome).toBeNull();
  });

  it('is not left waiting for ever when the host does not answer', () => {
    const { result } = offered();
    act(() => result.current.accept('m1'));
    act(() => {
      vi.advanceTimersByTime(61_000);
    });
    expect(result.current.accepting).toBeNull();
    expect(result.current.outcome).toEqual({ mediaId: 'm1', ok: false, code: 'NoAnswer' });
  });

  it('holds the questions while it is sent', () => {
    const { result } = renderHook(() => useLibraryRemux(['m1', 'm2'], 1, true));
    deliver('LibraryRemuxSuggestion', suggestion('m1'));
    act(() => result.current.accept('m1'));
    const asked = sent('LibraryRemuxSuggest').length;
    act(() => {
      vi.advanceTimersByTime(BUSY_RETRY_MS * 3);
    });
    expect(sent('LibraryRemuxSuggest')).toHaveLength(asked);
  });
});

describe('the sentences', () => {
  it('exist in both languages for every code the page can show, and the others have one too', () => {
    for (const locale of [en, pt] as any[]) {
      const t = locale.translation;
      for (const code of KNOWN_CODES) expect(t[remuxErrorKey(code)], code).toBeTruthy();
      expect(t.libraryRemuxError_other).toBeTruthy();
      for (const key of ['libraryRemuxOffer', 'libraryRemuxLengths', 'libraryRemuxUse', 'libraryRemuxIgnore', 'libraryRemuxConfirm', 'libraryRemuxConfirmMerge', 'libraryRemuxConfirmButton', 'libraryRemuxDone'])
        expect(t[key], key).toBeTruthy();
    }
    expect(remuxErrorKey('SomethingNew')).toBe('libraryRemuxError_other');
    expect(remuxErrorKey(null)).toBe('libraryRemuxError_other');
  });
});
