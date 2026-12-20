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

import {
  acceptPage,
  buildQuery,
  isFiltering,
  itemToVideo,
  LibraryFilters,
  LibraryItem,
  LibraryPage,
  monthRange,
  pruneSelection,
  rangeKeys,
  sortFor,
  toggleKey,
  useLibraryQuery,
  videoKey,
} from './library';

const filters = (over: Partial<LibraryFilters> = {}): LibraryFilters => ({
  tab: 'Sessions',
  game: 'All Games',
  sortBy: 'Latest',
  text: '',
  favoritesOnly: false,
  month: null,
  ...over,
});

const item = (id: string, over: Partial<LibraryItem> = {}): LibraryItem => ({
  id,
  kind: 'Session',
  game: 'G',
  fileName: `${id}-ses.mp4`,
  capturedAt: '2026-01-01T00:00:00Z',
  size: 1,
  favorite: false,
  tags: [],
  state: 'ok',
  rootId: 'main',
  external: false,
  origin: 'recorded',
  inAlbums: 0,
  badges: [],
  ...over,
});

const answer = (requestId: string, items: LibraryItem[], total = items.length) => {
  const page: LibraryPage = { requestId, items, total, revision: 1, facets: { years: {}, games: {}, kinds: {} }, totals: { count: total, bytes: 0 } };
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message: 'LibraryPage', data: JSON.stringify(page) } } as unknown as Event));
  });
};

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
});

describe('the query', () => {
  it('maps the sort the page has always had to the sort of the library', () => {
    expect(sortFor('Latest')).toEqual({ by: 'capturedAt', dir: 'desc' });
    expect(sortFor('Oldest')).toEqual({ by: 'capturedAt', dir: 'asc' });
    expect(sortFor('Smallest')).toEqual({ by: 'size', dir: 'asc' });
    expect(sortFor('Largest')).toEqual({ by: 'size', dir: 'desc' });
  });

  it('turns each tab into its kinds and leaves "All Games" out', () => {
    expect(buildQuery(filters({ tab: 'Clips' }), 'r', 0, 10).kinds).toEqual(['Clip', 'Replay', 'AutoClip', 'Import']);
    expect(buildQuery(filters({ tab: 'Screenshots' }), 'r', 0, 10).kinds).toEqual(['Screenshot']);
    expect(buildQuery(filters(), 'r', 0, 10).games).toBeUndefined();
    expect(buildQuery(filters({ game: 'CS2' }), 'r', 0, 10).games).toEqual(['CS2']);
  });

  it('trims the text and sends nothing when it is empty', () => {
    expect(buildQuery(filters({ text: '  clutch  ' }), 'r', 0, 10).text).toBe('clutch');
    expect(buildQuery(filters({ text: '   ' }), 'r', 0, 10).text).toBeUndefined();
  });

  it('knows when the user is filtering', () => {
    expect(isFiltering(filters())).toBe(false);
    expect(isFiltering(filters({ text: ' ' }))).toBe(false);
    expect(isFiltering(filters({ text: 'a' }))).toBe(true);
    expect(isFiltering(filters({ favoritesOnly: true }))).toBe(true);
    expect(isFiltering(filters({ month: { year: 2026, month: 1 } }))).toBe(true);
  });

  it('takes a month in the local time zone and ends it at the first instant of the next', () => {
    const { from, to } = monthRange(2026, 12);
    expect(new Date(from).getTime()).toBe(new Date(2026, 11, 1).getTime());
    expect(new Date(to).getTime()).toBe(new Date(2027, 0, 1).getTime());
    expect(monthRange(2026, 2).to).toBe(new Date(2026, 2, 1).toISOString());
  });
});

describe('what is selected', () => {
  it('is kept by key, so a list that changes does not move it to another video', () => {
    let selected = toggleKey(new Set(), 'G/b-ses.mp4', true);
    selected = toggleKey(selected, 'G/c-ses.mp4', true);
    // a new video arrives at the top: the keys are the same
    const keys = ['G/new-ses.mp4', 'G/a-ses.mp4', 'G/b-ses.mp4', 'G/c-ses.mp4'];
    expect(Array.from(pruneSelection(selected, keys)).sort()).toEqual(['G/b-ses.mp4', 'G/c-ses.mp4']);
  });

  it('drops what is no longer in the list and keeps the same set when nothing was dropped', () => {
    const selected = new Set(['G/a-ses.mp4', 'G/gone-ses.mp4']);
    expect(Array.from(pruneSelection(selected, ['G/a-ses.mp4']))).toEqual(['G/a-ses.mp4']);
    expect(pruneSelection(selected, ['G/a-ses.mp4', 'G/gone-ses.mp4'])).toBe(selected);
  });

  it('selects from the anchor to the target in either direction, ends included', () => {
    const keys = ['a', 'b', 'c', 'd', 'e'];
    expect(rangeKeys(keys, 'b', 'd')).toEqual(['b', 'c', 'd']);
    expect(rangeKeys(keys, 'd', 'b')).toEqual(['b', 'c', 'd']);
    expect(rangeKeys(keys, null, 'c')).toEqual(['c']);
    expect(rangeKeys(keys, 'gone', 'c')).toEqual(['c']);
    expect(rangeKeys(keys, 'a', 'gone')).toEqual([]);
  });

  it('is not changed by changing what toggle returned', () => {
    const base = new Set(['x']);
    const next = toggleKey(base, 'y', true);
    expect(base.has('y')).toBe(false);
    expect(next.has('y')).toBe(true);
    expect(toggleKey(next, 'y', false).has('y')).toBe(false);
  });

  it('names a video as the host does in Delete and ShowInFolder', () => {
    expect(videoKey({ game: 'Valorant', fileName: 'x-ses.mp4' })).toBe('Valorant/x-ses.mp4');
  });
});

describe('an item as a card takes it', () => {
  it('keeps the legacy fields and falls back to what the index knows when there is no sidecar', () => {
    const v = itemToVideo(item('a', { durationSec: 12, fps: 30, thumbnail: 't.jpg', folder: 'http://x' }));
    expect(v).toMatchObject({ game: 'G', fileName: 'a-ses.mp4', thumbnail: 't.jpg', folder: 'http://x', date: '2026-01-01T00:00:00Z' });
    expect(v.metadata.duration).toBe(12);
    expect(v.metadata.fps).toBe(30);
    expect(itemToVideo(item('b', { metadata: { duration: 99, kills: 3 } })).metadata.kills).toBe(3);
    // a recording has none of what a reference has
    expect(v.external).toBeUndefined();
    expect(v.mediaUrl).toBeUndefined();
    expect(v.thumbUrl).toBeUndefined();
  });
});

describe('what was imported', () => {
  it('takes the address and the picture the host gave and says it is a reference', () => {
    const v = itemToVideo(item('r', { kind: 'Import', external: true, origin: 'imported', mediaUrl: 'http://s/media/T/.ext/m/r/x.mp4', thumbUrl: 'http://s/media/T/.ext/t/r.jpg', thumbnail: null, folder: null, durationSec: 90 }));
    expect(v).toMatchObject({ external: true, imported: true, mediaUrl: 'http://s/media/T/.ext/m/r/x.mp4', thumbUrl: 'http://s/media/T/.ext/t/r.jpg', thumbnail: '', folder: '' });
    expect(v.metadata.duration).toBe(90);
  });

  it('is a copy, not a reference, when it is imported but in the recordings folder', () => {
    const v = itemToVideo(item('c', { kind: 'Import', external: false, origin: 'imported', thumbnail: 't.jpg', folder: 'http://x' }));
    expect(v.imported).toBe(true);
    expect(v.external).toBeUndefined();
    expect(v.mediaUrl).toBeUndefined();
  });
});

describe('asking the host', () => {
  it('asks for the first page, keeps what answers the latest request and drops an old answer', () => {
    const { result, rerender } = renderHook(({ f }) => useLibraryQuery(f, 0), { initialProps: { f: filters({ text: 'a' }) } });
    expect(posted[0].message).toBe('LibraryQuery');
    const first = posted[0].data.requestId;
    rerender({ f: filters({ text: 'ab' }) });
    const second = posted[1].data.requestId;
    expect(second).not.toBe(first);

    answer(first, [item('old')]); // arrives late
    expect(result.current.items).toEqual([]);
    answer(second, [item('new1'), item('new2')], 2);
    expect(result.current.items.map((i) => i.id)).toEqual(['new1', 'new2']);
    expect(result.current.total).toBe(2);
    expect(result.current.loading).toBe(false);
  });

  it('is told which request an answer is for', () => {
    expect(acceptPage('q2', { requestId: 'q2' } as LibraryPage)).toBe(true);
    expect(acceptPage('q2', { requestId: 'q1' } as LibraryPage)).toBe(false);
  });

  it('asks for the next page at the end and adds it, and starts again when the filters change', () => {
    const { result, rerender } = renderHook(({ f }) => useLibraryQuery(f, 0), { initialProps: { f: filters({ text: 'a' }) } });
    answer(posted[0].data.requestId, [item('1'), item('2')], 5);
    act(() => result.current.loadMore());
    expect(posted[1].data.offset).toBe(2);
    answer(posted[1].data.requestId, [item('3'), item('4')], 5);
    expect(result.current.items.map((i) => i.id)).toEqual(['1', '2', '3', '4']);
    act(() => result.current.loadMore());
    answer(posted[2].data.requestId, [item('5')], 5);
    act(() => result.current.loadMore()); // everything is there: nothing is asked
    expect(posted).toHaveLength(3);

    rerender({ f: filters({ text: 'b' }) });
    expect(posted[3].data.offset).toBe(0);
    answer(posted[3].data.requestId, [item('x')], 1);
    expect(result.current.items.map((i) => i.id)).toEqual(['x']);
  });

  it('asks again when the library changed (the key it is given)', () => {
    const { rerender } = renderHook(({ k }) => useLibraryQuery(filters(), k), { initialProps: { k: 1 } });
    rerender({ k: 2 });
    expect(posted.filter((p) => p.message === 'LibraryQuery')).toHaveLength(2);
  });

  it('removes its listener when it goes away', () => {
    const { unmount } = renderHook(() => useLibraryQuery(filters(), 0));
    expect(listeners).toHaveLength(1);
    unmount();
    expect(listeners).toHaveLength(0);
  });

  it('ignores a message that is not a library page or is not json', () => {
    const { result } = renderHook(() => useLibraryQuery(filters(), 0));
    act(() => {
      listeners.forEach((l) => l({ data: { message: 'RetrieveVideos', data: '{}' } } as unknown as Event));
      listeners.forEach((l) => l({ data: { message: 'LibraryPage', data: 'not json' } } as unknown as Event));
    });
    expect(result.current.items).toEqual([]);
  });
});

describe('what is not there, in the lists', () => {
  const v = (name: string, over: Partial<Video> = {}) =>
    ({ game: 'G', fileName: name, size: 1, date: '2026-01-01T00:00:00', thumbnail: '', folder: '', id: name, metadata: { duration: 1 }, ...over }) as Video;

  it('asks only for the missing, from every tab, when the view of them is on', async () => {
    const { buildQuery: build, isFiltering: filtering } = await import('./library');
    const f = { tab: 'Sessions', game: 'All Games', sortBy: 'Latest', text: '', favoritesOnly: false, month: null, missingOnly: true };
    expect(filtering(f)).toBe(true);
    expect(filtering({ ...f, missingOnly: false })).toBe(false);
    const q = build(f, 'q1', 0, 200);
    expect(q.states).toEqual(['missing']);
    expect(q.kinds).toBeUndefined();
    // otherwise the tab is the kinds and the host's default says which states
    const plain = build({ ...f, missingOnly: false }, 'q2', 0, 1);
    expect(plain.states).toBeUndefined();
    expect(plain.kinds).toEqual(['Session']);
    expect(build({ ...f, missingOnly: false }, 'q3', 0, 1, { states: ['offline'] }).states).toEqual(['offline']);
  });

  it('carries only the states that mean "not there now"', () => {
    const base = { id: 'a', kind: 'Clip', game: 'G', fileName: 'a.mp4', capturedAt: '2026-01-01T00:00:00Z', size: 1, favorite: false, tags: [], rootId: 'r', external: true, origin: 'imported', inAlbums: 0, badges: [] };
    expect(itemToVideo({ ...base, state: 'ok' }).state).toBeUndefined();
    expect(itemToVideo({ ...base, state: 'incoming' }).state).toBeUndefined();
    expect(itemToVideo({ ...base, state: 'offline' }).state).toBe('offline');
    expect(itemToVideo({ ...base, state: 'missing' }).state).toBe('missing');
    expect(itemToVideo({ ...base, state: 'unreadable' }).state).toBe('unreadable');
  });

  it('puts what is offline among what is there in the order chosen, without repeating a media, and changes nothing without it', async () => {
    const { withUnavailable } = await import('./library');
    const there = [v('a', { date: '2026-01-03T00:00:00', size: 5 }), v('b', { date: '2026-01-01T00:00:00', size: 1 })];
    expect(withUnavailable(there, [], 'Latest')).toBe(there);
    const off = [v('c', { date: '2026-01-02T00:00:00', size: 3, state: 'offline' }), v('b', { date: '2026-01-01T00:00:00', size: 1, state: 'unreadable' })];
    expect(withUnavailable(there, off, 'Latest').map((x) => x.id)).toEqual(['a', 'c', 'b']);
    expect(withUnavailable(there, off, 'Oldest').map((x) => x.id)).toEqual(['b', 'c', 'a']);
    expect(withUnavailable(there, off, 'Largest').map((x) => x.id)).toEqual(['a', 'c', 'b']);
    expect(withUnavailable(there, off, 'Smallest').map((x) => x.id)).toEqual(['b', 'c', 'a']);
    expect(withUnavailable(there, off, 'Latest').find((x) => x.id === 'b')!.state).toBe('unreadable');
    // the list that was given is not changed
    expect(there.map((x) => x.id)).toEqual(['a', 'b']);
  });

  it('takes a revision as news only when it is higher than the last seen', async () => {
    const { isNewRevision } = await import('./library');
    expect(isNewRevision(0, 1)).toBe(true);
    expect(isNewRevision(5, 5)).toBe(false);
    expect(isNewRevision(5, 4)).toBe(false);
    expect(isNewRevision(5, '6')).toBe(false);
    expect(isNewRevision(5, NaN)).toBe(false);
    expect(isNewRevision(5, undefined)).toBe(false);
  });
});
