import { act, renderHook } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';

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

import { idsOf, pathsOf, MutateResult, summarize, useLibraryMutations } from './libraryMutate';

const deliver = (message: string, body: any) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });

const result = (requestId: string, over: Partial<MutateResult> = {}): MutateResult => ({ requestId, op: 'favorite', ok: 0, skipped: [], failed: [], ...over });

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
});

describe('the ids of a selection', () => {
  const videos = [
    { game: 'G', fileName: 'a-ses.mp4', id: 'ida' },
    { game: 'G', fileName: 'b-ses.mp4' },
    { game: 'H', fileName: 'a-ses.mp4', id: 'idh' },
  ];

  it('are the ids of the selected videos in the order of the list, and the ones with no id are counted', () => {
    const picked = idsOf(new Set(['path:H/a-ses.mp4', 'path:G/b-ses.mp4', 'id:ida', 'id:idh']), videos);
    expect(picked.ids).toEqual(['ida', 'idh']);
    expect(picked.unknown).toBe(1);
  });

  it('tell two videos of the same name in different games apart', () => {
    expect(idsOf(new Set(['id:idh']), videos).ids).toEqual(['idh']);
  });

  it('are empty when nothing is selected', () => {
    expect(idsOf(new Set(), videos)).toEqual({ ids: [], unknown: 0 });
  });
});

describe('the paths of a selection', () => {
  const videos = [
    { game: 'G', fileName: 'a-ses.mp4', id: 'ida' },
    { game: 'G', fileName: 'b-ses.mp4' },
  ];
  it('are only those of the videos that have no id', () => {
    expect(pathsOf(new Set(['id:ida', 'path:G/b-ses.mp4']), videos)).toEqual(['G/b-ses.mp4']);
  });
});

describe('the summary of a batch', () => {
  it('counts what was done, left out and failed, and keeps the ids that can be tried again', () => {
    const s = summarize(result('r', { ok: 3, skipped: [{ id: 'a', reason: 'InUse' }], failed: [{ id: 'b', code: 'IoError' }, { id: 'c', code: 'IoError' }] }));
    expect(s).toEqual({ ok: 3, skipped: 1, failed: 2, refused: null, retryIds: ['b', 'c'] });
  });

  it('says when the whole request was turned down', () => {
    expect(summarize(result('r', { refused: 'CountMismatch' })).refused).toBe('CountMismatch');
  });
});

describe('the mutations', () => {
  it('sends the batch with an id and keeps the answer to the latest one only', () => {
    const { result: hook } = renderHook(() => useLibraryMutations());
    act(() => hook.current.mutate('favorite', ['a', 'b']));
    expect(posted[0]).toEqual({ message: 'LibraryMutate', data: expect.objectContaining({ op: 'favorite', target: { ids: ['a', 'b'] } }) });
    const first = posted[0].data.requestId;
    expect(hook.current.busy).toBe(true);

    act(() => hook.current.mutate('unfavorite', ['a']));
    const second = posted[1].data.requestId;
    deliver('LibraryMutateResult', result(first, { ok: 99 })); // an old answer
    expect(hook.current.result).toBeNull();
    expect(hook.current.busy).toBe(true);

    deliver('LibraryMutateResult', result(second, { ok: 1 }));
    expect(hook.current.result?.ok).toBe(1);
    expect(hook.current.busy).toBe(false);
  });

  it('shows the progress of the batch it is waiting for', () => {
    const { result: hook } = renderHook(() => useLibraryMutations());
    act(() => hook.current.mutate('setGame', ['a'], { game: 'X' }));
    const id = posted[0].data.requestId;
    deliver('LibraryProgress', { requestId: id, done: 3, total: 10 });
    expect(hook.current.progress).toEqual({ done: 3, total: 10 });
    deliver('LibraryProgress', { requestId: 'old', done: 9, total: 10 });
    expect(hook.current.progress).toEqual({ done: 3, total: 10 });
    deliver('LibraryMutateResult', result(id, { op: 'setGame', ok: 10 }));
    expect(hook.current.progress).toBeNull();
  });

  it('tries again only what failed, with the same operation and arguments', () => {
    const { result: hook } = renderHook(() => useLibraryMutations());
    act(() => hook.current.mutate('tagAdd', ['a', 'b', 'c'], { tag: 'clutch' }));
    deliver('LibraryMutateResult', result(posted[0].data.requestId, { op: 'tagAdd', ok: 1, failed: [{ id: 'b', code: 'TooManyTags' }, { id: 'c', code: 'TooManyTags' }] }));
    act(() => hook.current.retryFailed());
    expect(posted[1].data).toMatchObject({ op: 'tagAdd', target: { ids: ['b', 'c'] }, args: { tag: 'clutch' } });
  });

  it('retries nothing when nothing failed', () => {
    const { result: hook } = renderHook(() => useLibraryMutations());
    act(() => hook.current.mutate('favorite', ['a']));
    deliver('LibraryMutateResult', result(posted[0].data.requestId, { ok: 1 }));
    act(() => hook.current.retryFailed());
    expect(posted).toHaveLength(1);
  });

  it('asks for an undo with the op of the same name', () => {
    const { result: hook } = renderHook(() => useLibraryMutations());
    act(() => hook.current.undo());
    expect(posted[0].data).toMatchObject({ op: 'undo', target: { ids: [] } });
  });

  it('removes its listener when it goes away and ignores what is not for it', () => {
    const { unmount, result: hook } = renderHook(() => useLibraryMutations());
    act(() => {
      listeners.forEach((l) => l({ data: { message: 'RetrieveVideos', data: '{}' } } as unknown as Event));
      listeners.forEach((l) => l({ data: { message: 'LibraryMutateResult', data: 'not json' } } as unknown as Event));
    });
    expect(hook.current.result).toBeNull();
    unmount();
    expect(listeners).toHaveLength(0);
  });
});
