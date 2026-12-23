import { useCallback, useEffect, useRef, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';

// what the host (Classes/Library/LibraryQueryEngine.cs) answers to a LibraryQuery
export interface LibraryItem {
  id: string;
  kind: string;
  game: string;
  title?: string | null;
  fileName: string;
  capturedAt: string;
  size: number;
  durationSec?: number | null;
  fps?: number | null;
  favorite: boolean;
  tags: string[];
  state: string;
  rootId: string;
  external: boolean;
  origin: string;
  parentId?: string | null;
  inAlbums: number;
  badges: string[];
  group?: string | null;
  thumbnail?: string | null;
  folder?: string | null;
  metadata?: Video['metadata'] | null;
  // a media that is not in the recordings folder is fetched from these (by its id, never by a path)
  mediaUrl?: string | null;
  thumbUrl?: string | null;
}

export interface LibraryFacets {
  years: Record<string, Record<string, number>>;
  games: Record<string, number>;
  kinds: Record<string, number>;
}

export interface LibraryPage {
  requestId: string;
  items: LibraryItem[];
  total: number;
  revision: number;
  facets: LibraryFacets;
  totals: { count: number; bytes: number };
}

export interface LibraryFilters {
  tab: string; // Sessions | Clips | Screenshots
  game: string; // "All Games" or a game
  sortBy: string; // Latest | Oldest | Smallest | Largest
  text: string;
  favoritesOnly: boolean;
  month: { year: number; month: number } | null;
  // the view of what is not found in its folder: hidden everywhere else
  missingOnly?: boolean;
}

export const PAGE_SIZE = 200;

// the tabs are presets of the kinds
export const TAB_KINDS: Record<string, string[]> = {
  Sessions: ['Session'],
  // what was imported is listed with the clips
  Clips: ['Clip', 'Replay', 'AutoClip', 'Import'],
  Screenshots: ['Screenshot'],
};

export function sortFor(sortBy: string): { by: string; dir: string } {
  switch (sortBy) {
    case 'Oldest':
      return { by: 'capturedAt', dir: 'asc' };
    case 'Smallest':
      return { by: 'size', dir: 'asc' };
    case 'Largest':
      return { by: 'size', dir: 'desc' };
    default:
      return { by: 'capturedAt', dir: 'desc' };
  }
}

// the first instant of a month and of the next one, as UTC, taken in the user's time zone (the timeline counts by the
// local date, so a selected month holds what the timeline counted in it)
export function monthRange(year: number, month: number): { from: string; to: string } {
  return {
    from: new Date(year, month - 1, 1, 0, 0, 0, 0).toISOString(),
    to: new Date(year, month, 1, 0, 0, 0, 0).toISOString(),
  };
}

// has the user asked for anything the old lists cannot answer
export function isFiltering(f: LibraryFilters): boolean {
  return f.text.trim() !== '' || f.favoritesOnly || f.month !== null || f.missingOnly === true;
}

// what a query asks besides the filters of the user
export interface QueryOptions {
  // the states of the items wanted (ok | offline | missing | unreadable); the host's default leaves out the missing
  states?: string[];
  // not only the kinds of the tab
  allKinds?: boolean;
  // keeps the requests of two queries on the page apart (the answers go to everyone who listens)
  idPrefix?: string;
  // a query that is not enabled asks nothing
  enabled?: boolean;
}

export function buildQuery(f: LibraryFilters, requestId: string, offset: number, limit: number, options: QueryOptions = {}) {
  const range = f.month ? monthRange(f.month.year, f.month.month) : null;
  const states = f.missingOnly ? ['missing'] : options.states;
  return {
    requestId,
    text: f.text.trim() === '' ? undefined : f.text.trim(),
    games: f.game === 'All Games' ? undefined : [f.game],
    // what is missing is looked for in every tab: where it was is not where the user will think of looking
    kinds: f.missingOnly || options.allKinds ? undefined : TAB_KINDS[f.tab],
    states,
    favoritesOnly: f.favoritesOnly,
    sort: sortFor(f.sortBy),
    from: range?.from,
    to: range?.to,
    offset,
    limit,
  };
}

// what an item says when it cannot be played now; anything else (ok, or a state this version does not know) is "there"
export function unavailableState(state: string | undefined | null): Video['state'] {
  return state === 'offline' || state === 'missing' || state === 'unreadable' ? state : undefined;
}

// the item as the cards have always taken it
export function itemToVideo(item: LibraryItem): Video {
  return {
    game: item.game,
    fileName: item.fileName,
    size: item.size,
    date: item.capturedAt,
    thumbnail: item.thumbnail ?? '',
    folder: item.folder ?? '',
    id: item.id,
    favorite: item.favorite,
    tags: item.tags,
    imported: item.origin === 'imported' ? true : undefined,
    external: item.external ? true : undefined,
    state: unavailableState(item.state),
    kind: item.kind,
    mediaUrl: item.mediaUrl ?? undefined,
    thumbUrl: item.thumbUrl ?? undefined,
    metadata: item.metadata ?? { duration: item.durationSec ?? 0, fps: item.fps ?? undefined },
  };
}

// the order the user asked for, for the lists that are put together here (the host orders the ones it sends)
export function compareVideos(sortBy: string): (a: Video, b: Video) => number {
  const time = (v: Video) => new Date(v.date).getTime() || 0;
  switch (sortBy) {
    case 'Oldest':
      return (a, b) => time(a) - time(b);
    case 'Smallest':
      return (a, b) => a.size - b.size;
    case 'Largest':
      return (a, b) => b.size - a.size;
    default:
      return (a, b) => time(b) - time(a);
  }
}

// the list the application pushed (what is there) with what the library knows is not available now (offline, unreadable), in
// the order the user chose. The same media in both is shown once, as the library says it is: its answer is the one that
// carries the state. The unavailable come by pages: while there are more to come (`complete` false) the list ends at the last one
// that is here, because what would come after it may have others of them in between; reaching the end asks for the next page
export function withUnavailable(there: Video[], unavailable: Video[], sortBy: string, complete = true): Video[] {
  if (unavailable.length === 0) return there;
  const ids = new Set(unavailable.map(selectionKey));
  const merged = there.filter((v) => !ids.has(selectionKey(v))).concat(unavailable);
  // a stable sort keeps the order the host gave to what it ordered the same
  merged.sort(compareVideos(sortBy));
  if (complete) return merged;
  const lastUnavailable = merged.reduce((at, v, i) => (ids.has(selectionKey(v)) ? i : at), -1);
  return merged.slice(0, lastUnavailable + 1);
}

// the kind of card an item is drawn as. The library says what an item is (the view of what is missing mixes the tabs); a list
// with no kind (the ones the application pushes) is drawn as its tab says
export function isScreenshot(video: { kind?: string }, tab: string): boolean {
  return video.kind ? video.kind === 'Screenshot' : tab === 'Screenshots';
}

// the tab a video card is made for: by what the item is, not by where the user happens to be
export function videoTab(video: { kind?: string }, tab: string): string {
  if (!video.kind) return tab;
  return video.kind === 'Session' ? 'Sessions' : 'Clips';
}

// a notice of a change in the library is news only when it is of a revision not seen yet (the same one can come twice, and an
// old one after a newer)
export function isNewRevision(seen: number, revision: unknown): revision is number {
  return typeof revision === 'number' && Number.isFinite(revision) && revision > seen;
}

// what a selection holds: the identity of the media, which does not change when it is moved or renamed, and which two roots
// with the same game and file name do not share. A video with no id yet (the list of an old build) is known by its path
export function selectionKey(v: { game: string; fileName: string; id?: string }): string {
  return v.id ? `id:${v.id}` : `path:${v.game}/${v.fileName}`;
}

// what the host calls a video in the messages that are still by path (Delete, ShowInFolder)
export function videoKey(v: { game: string; fileName: string }): string {
  return `${v.game}/${v.fileName}`;
}

export function toggleKey(selected: ReadonlySet<string>, key: string, on: boolean): Set<string> {
  const next = new Set(selected);
  if (on) next.add(key);
  else next.delete(key);
  return next;
}

// from the anchor to the target, both included, in the order the list is shown (shift-click)
export function rangeKeys(orderedKeys: string[], anchor: string | null, target: string): string[] {
  const to = orderedKeys.indexOf(target);
  if (to < 0) return [];
  const from = anchor === null ? to : orderedKeys.indexOf(anchor);
  if (from < 0) return [target];
  return orderedKeys.slice(Math.min(from, to), Math.max(from, to) + 1);
}

// the selection after the list changed: what is no longer in it is no longer selected
export function pruneSelection(selected: ReadonlySet<string>, keys: string[]): Set<string> {
  const present = new Set(keys);
  const next = new Set<string>();
  selected.forEach((key) => present.has(key) && next.add(key));
  return next.size === selected.size ? (selected as Set<string>) : next;
}

// pages come back in any order and an old one can arrive after a newer: only the answer to the latest request is kept
export function acceptPage(latestRequestId: string, page: LibraryPage): boolean {
  return page.requestId === latestRequestId;
}

export interface LibraryQueryResult {
  items: LibraryItem[];
  total: number;
  facets: LibraryFacets | null;
  loading: boolean;
  loadMore: () => void;
}

// asks the host for the first page whenever the filters (or `refreshKey`: the library changed) change, and for the next
// ones when the interface reaches the end of what it has
export function useLibraryQuery(filters: LibraryFilters, refreshKey: unknown, limitFirst = PAGE_SIZE, options: QueryOptions = {}): LibraryQueryResult {
  const [items, setItems] = useState<LibraryItem[]>([]);
  const [total, setTotal] = useState(0);
  const [facets, setFacets] = useState<LibraryFacets | null>(null);
  const [loading, setLoading] = useState(true);
  const latest = useRef('');
  const counter = useRef(0);
  const offsetRef = useRef(0);
  const filtersRef = useRef(filters);
  filtersRef.current = filters;
  const lastLimit = useRef(limitFirst);
  const optionsRef = useRef(options);
  optionsRef.current = options;
  const enabled = options.enabled !== false;
  const prefix = options.idPrefix ?? 'q';

  const send = useCallback((offset: number, limit: number) => {
    const requestId = `${prefix}${++counter.current}`;
    latest.current = requestId;
    setLoading(true);
    postMessage('LibraryQuery', buildQuery(filtersRef.current, requestId, offset, limit, optionsRef.current));
  }, [prefix]);

  useEffect(() => {
    const handler = (event: Event) => {
      const data = (event as Webview2Event).data;
      if (data?.message !== 'LibraryPage') return;
      let page: LibraryPage;
      try {
        page = JSON.parse(data.data) as LibraryPage;
      } catch (e) {
        console.error('bad library page', e);
        return;
      }
      if (!acceptPage(latest.current, page)) return;
      // decided now: the updater runs later, when the offset has already moved
      const first = offsetRef.current === 0;
      setItems((previous) => (first ? page.items : previous.concat(page.items)));
      offsetRef.current += page.items.length;
      setTotal(page.total);
      setFacets(page.facets);
      setLoading(false);
    };
    addEventListener('message', handler);
    return () => removeEventListener('message', handler);
  }, []);

  const key = JSON.stringify([filters.tab, filters.game, filters.sortBy, filters.text, filters.favoritesOnly, filters.month, filters.missingOnly === true, options.states]);
  useEffect(() => {
    if (!enabled) {
      // what was asked and not answered yet is no longer wanted
      latest.current = '';
      return;
    }
    offsetRef.current = 0;
    // going from the one item that is asked for the timeline to a real page: what is there is not the answer
    if (lastLimit.current !== limitFirst) setItems([]);
    lastLimit.current = limitFirst;
    send(0, limitFirst);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, refreshKey, limitFirst, enabled]);

  const loadMore = useCallback(() => {
    if (offsetRef.current === 0 && items.length === 0) return;
    if (items.length >= total) return;
    send(offsetRef.current, PAGE_SIZE);
  }, [items.length, total, send]);

  return { items, total, facets, loading, loadMore };
}
