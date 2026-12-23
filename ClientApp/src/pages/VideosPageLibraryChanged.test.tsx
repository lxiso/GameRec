import { useState } from 'react';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { beforeEach, afterEach, describe, expect, it, vi } from 'vitest';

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
  useTranslation: () => ({ t: (key: string, opts?: any) => (opts ? `${key} ${JSON.stringify(opts)}` : key), i18n: { language: 'en' } }),
}));
vi.mock('../components/Button', () => ({
  default: ({ text, onClick }: any) => (
    <button type='button' onClick={onClick}>
      {text}
    </button>
  ),
}));
vi.mock('react-virtuoso', () => ({
  VirtuosoGrid: ({ totalCount, itemContent, endReached }: any) => (
    <div>
      <button type='button' onClick={() => endReached?.()}>
        endReached
      </button>
      {Array.from({ length: totalCount }, (_, i) => (
        <div key={i}>{itemContent(i)}</div>
      ))}
    </div>
  ),
}));
vi.mock('../components/Card', () => ({
  default: (p: any) => (
    <label>
      <input type='checkbox' aria-label={`select ${p.video}`} checked={!!p.checked} onChange={p.onChange} />
      {p.video}
      <span>{`card:${p.videoType}`}</span>
      {p.state && <span>{`state:${p.state}`}</span>}
      {p.external && (
        <button type='button' onClick={p.onRemoveReference}>
          {`remove ${p.video}`}
        </button>
      )}
    </label>
  ),
}));
vi.mock('../components/ScreenshotCard', () => ({
  default: (p: any) => (
    <label>
      <input type='checkbox' aria-label={`select ${p.fileName}`} checked={!!p.checked} onChange={p.onChange} />
      {p.fileName}
      <span>shot</span>
      {p.state && <span>{`state:${p.state}`}</span>}
    </label>
  ),
}));
vi.mock('../components/VideoSortControls', () => ({ default: () => null }));
vi.mock('../integrations/league', () => ({ fetchAndUpdateLatestLeagueVersionIfNeeded: () => {} }));

import VideosPage from './VideosPage';
import { useLibraryChanged } from '../helpers/libraryChanged';

const video = (name: string, over: any = {}): Video =>
  ({ game: 'G', fileName: name, size: 1, date: '2026-01-02T00:00:00', thumbnail: 't.jpg', folder: 'http://x', metadata: { duration: 1 }, id: `id-${name}`, ...over }) as Video;

const item = (name: string, over: any = {}) => ({
  id: `id-${name}`, kind: 'Clip', game: 'G', fileName: name, capturedAt: '2026-01-01T00:00:00Z', size: 1, favorite: false, tags: [],
  state: 'ok', rootId: 'main', external: false, origin: 'recorded', inAlbums: 0, badges: [], thumbnail: 't.jpg', folder: 'http://x', ...over,
});

const send = (message: string, body: unknown) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });

const answer = (requestId: string, items: any[], total = items.length) =>
  send('LibraryPage', { requestId, items, total, revision: 1, facets: { years: {}, games: {}, kinds: {} }, totals: { count: total, bytes: 0 } });

const queries = (prefix?: string) =>
  posted.filter((p) => p.message === 'LibraryQuery' && (prefix === undefined || p.data.requestId.startsWith(prefix))).map((p) => p.data);
const last = (prefix: string) => queries(prefix).at(-1)!;

const page = (videos: Video[], props: any = {}) => (
  <VideosPage videoType='Clips' gameList={['G']} game='All Games' sortBy='Latest' videos={videos} size={0} scrollPos={0} setScrollPos={() => {}} {...props} />
);

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  vi.useFakeTimers({ shouldAdvanceTime: true });
});
afterEach(() => vi.useRealTimers());

describe('the list after the library changed', () => {
  it('shows what the watched folder brought in, in the view where nobody searches, without reloading the page', () => {
    const old = video('old.mp4');
    const fresh = video('new.mp4');
    // what the application does: it hears LibraryChanged, asks for the lists again, and pushes them
    const Harness = () => {
      const [videos, setVideos] = useState<Video[]>([old]);
      const revision = useLibraryChanged({ game: 'All Games', sortBy: 'Latest' });
      return (
        <>
          <button type='button' onClick={() => setVideos([fresh, old])}>
            push
          </button>
          {page(videos, { revision })}
        </>
      );
    };
    render(<Harness />);
    expect(screen.queryByLabelText('select new.mp4')).toBeNull();
    const before = queries().length;

    send('LibraryChanged', { revision: 7 });
    expect(posted.filter((p) => p.message === 'RetrieveVideos')).toHaveLength(0);
    act(() => {
      vi.advanceTimersByTime(300);
    });
    expect(posted.filter((p) => p.message === 'RetrieveVideos')).toEqual([{ message: 'RetrieveVideos', data: { game: 'All Games', sortBy: 'Latest', requestId: expect.stringMatching(/^rv\d+$/) } }]);
    // the library is asked again too, for what the pushed lists do not hold
    expect(queries().length).toBeGreaterThan(before);
    fireEvent.click(screen.getByText('push'));
    expect(screen.getByLabelText('select new.mp4')).toBeInTheDocument();
    expect(screen.getByLabelText('select old.mp4')).toBeInTheDocument();
  });

  it('asks the library again for the filtered list and ignores the answer to the question before it', () => {
    const { rerender } = render(page([video('a.mp4')], { revision: 0 }));
    fireEvent.click(screen.getByLabelText('libraryFavoritesOnly'));
    const first = last('q');
    answer(first.requestId, [item('fav-old.mp4')]);
    expect(screen.getByLabelText('select fav-old.mp4')).toBeInTheDocument();

    rerender(page([video('a.mp4')], { revision: 1 }));
    const second = last('q');
    expect(second.requestId).not.toBe(first.requestId);
    expect(second.favoritesOnly).toBe(true);
    // the old answer comes late: it is not the latest
    answer(first.requestId, [item('stale.mp4')]);
    expect(screen.queryByLabelText('select stale.mp4')).toBeNull();
    // what was shown stays until the new answer, and then it is replaced
    expect(screen.getByLabelText('select fav-old.mp4')).toBeInTheDocument();
    answer(second.requestId, [item('fav-old.mp4'), item('fav-new.mp4')]);
    expect(screen.getByLabelText('select fav-new.mp4')).toBeInTheDocument();
  });

  it('keeps what is selected, the tab and the sort across a refresh', () => {
    const a = video('a.mp4');
    const b = video('b.mp4');
    const { rerender } = render(page([a, b], { revision: 0 }));
    fireEvent.click(screen.getByLabelText('select b.mp4'));
    rerender(page([video('c.mp4'), a, b], { revision: 1 }));
    expect(screen.getByLabelText('select b.mp4')).toBeChecked();
    expect(screen.getByLabelText('select c.mp4')).not.toBeChecked();
    expect(last('q').kinds).toEqual(['Clip', 'Replay', 'AutoClip', 'Import']);
    expect(last('q').sort).toEqual({ by: 'capturedAt', dir: 'desc' });
  });
});

describe('the hook that hears of the changes', () => {
  const Probe = ({ listing = { game: 'All Games', sortBy: 'Latest' } }: any) => {
    const revision = useLibraryChanged(listing);
    return <span data-testid='rev'>{revision}</span>;
  };
  const retrieves = () => posted.filter((p) => p.message === 'RetrieveVideos');

  it('turns a burst of notices into one request, in the game and order the user chose', () => {
    render(<Probe listing={{ game: 'Rocket League', sortBy: 'Largest' }} />);
    send('LibraryChanged', { revision: 3 });
    send('LibraryChanged', { revision: 4 });
    send('LibraryChanged', { revision: 5 });
    act(() => {
      vi.advanceTimersByTime(1000);
    });
    expect(retrieves()).toEqual([{ message: 'RetrieveVideos', data: { game: 'Rocket League', sortBy: 'Largest', requestId: expect.stringMatching(/^rv\d+$/) } }]);
    expect(screen.getByTestId('rev')).toHaveTextContent('5');
  });

  it('does nothing for a revision it has seen, for an old one that comes late, or for what is not a notice', () => {
    render(<Probe />);
    send('LibraryChanged', { revision: 5 });
    act(() => {
      vi.advanceTimersByTime(500);
    });
    expect(retrieves()).toHaveLength(1);
    send('LibraryChanged', { revision: 5 });
    send('LibraryChanged', { revision: 4 });
    send('LibraryChanged', { revision: 'x' });
    send('LibraryChanged', {});
    send('RootsState', { revision: 99 });
    act(() => {
      vi.advanceTimersByTime(500);
    });
    expect(retrieves()).toHaveLength(1);
    expect(screen.getByTestId('rev')).toHaveTextContent('5');
    send('LibraryChanged', { revision: 6 });
    act(() => {
      vi.advanceTimersByTime(500);
    });
    expect(retrieves()).toHaveLength(2);
  });

  it('does not ask after it was closed, and leaves no listener', () => {
    const { unmount } = render(<Probe />);
    send('LibraryChanged', { revision: 2 });
    unmount();
    act(() => {
      vi.advanceTimersByTime(1000);
    });
    expect(retrieves()).toHaveLength(0);
    expect(listeners).toHaveLength(0);
  });
});

describe('what is not there in the list', () => {
  it('shows what is offline with its state in the view where nobody searches, among what is there, in the order chosen', () => {
    render(page([video('b.mp4', { date: '2026-01-03T00:00:00' }), video('d.mp4', { date: '2026-01-01T00:00:00' })]));
    const asked = last('u');
    expect(asked.states).toEqual(['offline', 'unreadable']);
    expect(asked.kinds).toEqual(['Clip', 'Replay', 'AutoClip', 'Import']);
    answer(asked.requestId, [item('c.mp4', { state: 'offline', external: true, origin: 'imported', capturedAt: '2026-01-02T00:00:00' })]);
    const names = screen.getAllByRole('checkbox').map((x) => x.getAttribute('aria-label')).filter((x) => x?.startsWith('select '));
    expect(names).toEqual(['select b.mp4', 'select c.mp4', 'select d.mp4']);
    expect(screen.getByLabelText('select c.mp4').closest('label')).toHaveTextContent('state:offline');
    expect(screen.getByLabelText('select b.mp4').closest('label')).not.toHaveTextContent('state:');
  });

  it('shows the pushed list at once and does not wait for the question about what is offline', () => {
    render(page([video('a.mp4')]));
    expect(screen.getByLabelText('select a.mp4')).toBeInTheDocument();
  });

  it('shows what is unreadable, and shows the same media only once', () => {
    render(page([video('a.mp4')]));
    answer(last('u').requestId, [item('a.mp4', { state: 'unreadable' })]);
    expect(screen.getAllByLabelText('select a.mp4')).toHaveLength(1);
    expect(screen.getByLabelText('select a.mp4').closest('label')).toHaveTextContent('state:unreadable');
  });

  it('keeps the offline in the filtered list too, with its state, and not the missing', () => {
    render(page([video('a.mp4')]));
    fireEvent.click(screen.getByLabelText('libraryFavoritesOnly'));
    const q = last('q');
    // the default states of the library: everything but the missing
    expect(q.states).toBeUndefined();
    answer(q.requestId, [item('x.mp4', { state: 'offline', external: true })]);
    expect(screen.getByLabelText('select x.mp4').closest('label')).toHaveTextContent('state:offline');
  });

  it('does not ask for them while filtering, nor in the screenshots', () => {
    const { unmount } = render(page([video('a.mp4')]));
    const before = queries('u').length;
    fireEvent.click(screen.getByLabelText('libraryFavoritesOnly'));
    expect(queries('u')).toHaveLength(before);
    unmount();
    posted.length = 0;
    render(page([video('s.png')], { videoType: 'Screenshots' }));
    expect(queries('u')).toHaveLength(0);
  });

  it('never sends what is not there to the trash, whatever else is selected with it', () => {
    render(page([video('a.mp4')]));
    answer(last('u').requestId, [item('off.mp4', { state: 'offline', external: false })]);
    fireEvent.click(screen.getByLabelText('select a.mp4'));
    fireEvent.click(screen.getByLabelText('select off.mp4'));
    fireEvent.click(screen.getByText('componentVideoDeleteControlsItem04'));
    const sent = posted.filter((p) => p.message === 'LibraryMutate');
    expect(sent).toHaveLength(1);
    expect(sent[0].data).toMatchObject({ op: 'trash', target: { ids: ['id-a.mp4'] } });
    expect(posted.some((p) => p.message === 'Delete')).toBe(false);
    // the one that was left is still selected, and cannot be sent to the trash by itself
    expect(screen.getByLabelText('select off.mp4')).toBeChecked();
    expect(screen.queryByText('componentVideoDeleteControlsItem04')).toBeNull();
  });

  it('offers only to take a linked offline video out of the library, by its id, and still lets it be favorited', () => {
    render(page([video('a.mp4')]));
    answer(last('u').requestId, [item('ref.mp4', { state: 'offline', external: true, origin: 'imported' })]);
    fireEvent.click(screen.getByLabelText('select ref.mp4'));
    expect(screen.queryByText('componentVideoDeleteControlsItem04')).toBeNull();
    fireEvent.click(screen.getByText(/libraryRemoveFromLibrary/));
    expect(posted.filter((p) => p.message === 'LibraryMutate').at(-1)!.data).toMatchObject({ op: 'removeFromLibrary', target: { ids: ['id-ref.mp4'] } });
    expect(posted.some((p) => p.message === 'Delete')).toBe(false);
  });
});

describe('the view of what is missing', () => {
  const open = () => {
    render(page([video('a.mp4')]));
    fireEvent.click(screen.getByLabelText(/libraryMissingOnly/));
  };

  it('is a visible choice that says how many are missing, and the missing are not in the list before it', () => {
    render(page([video('a.mp4')]));
    const count = last('x');
    expect(count.states).toEqual(['missing']);
    expect(count.kinds).toBeUndefined();
    expect(count.limit).toBe(1);
    answer(count.requestId, [], 3);
    expect(screen.getByText(/libraryMissingOnlyCount/)).toHaveTextContent('"count":3');
    // nothing of the default view asks for them
    expect(queries('q').every((q) => q.states === undefined)).toBe(true);
    expect(queries('u').every((q) => !q.states.includes('missing'))).toBe(true);
  });

  it('asks only for the missing, from every tab, and shows them with their state', () => {
    open();
    const q = last('q');
    expect(q.states).toEqual(['missing']);
    expect(q.kinds).toBeUndefined();
    expect(q.limit).toBe(200);
    answer(q.requestId, [item('gone.mp4', { state: 'missing', external: true, origin: 'imported' })]);
    expect(screen.getByLabelText('select gone.mp4').closest('label')).toHaveTextContent('state:missing');
    // the pushed list is not what is shown
    expect(screen.queryByLabelText('select a.mp4')).toBeNull();
    expect(screen.getByText('libraryMissingView')).toBeInTheDocument();
  });

  it('takes a reference out of the library by id, and never sends anything to the trash or by path', () => {
    open();
    answer(last('q').requestId, [
      item('gone.mp4', { state: 'missing', external: true, origin: 'imported' }),
      item('lost.mp4', { state: 'missing', external: false }),
    ]);
    fireEvent.click(screen.getByLabelText('select gone.mp4'));
    fireEvent.click(screen.getByLabelText('select lost.mp4'));
    // the file of the library that is gone cannot be deleted: only the reference can be removed
    expect(screen.queryByText('componentVideoDeleteControlsItem04')).toBeNull();
    fireEvent.click(screen.getByText(/libraryRemoveFromLibrary/));
    const sent = posted.filter((p) => p.message === 'LibraryMutate');
    expect(sent).toHaveLength(1);
    expect(sent[0].data).toMatchObject({ op: 'removeFromLibrary', target: { ids: ['id-gone.mp4'] } });
    expect(posted.some((p) => p.message === 'Delete')).toBe(false);
  });

  it('removes a single reference from its card by id', () => {
    open();
    answer(last('q').requestId, [item('gone.mp4', { state: 'missing', external: true, origin: 'imported' })]);
    fireEvent.click(screen.getByText('remove gone.mp4'));
    expect(posted.filter((p) => p.message === 'LibraryMutate').at(-1)!.data).toMatchObject({ op: 'removeFromLibrary', target: { ids: ['id-gone.mp4'] } });
  });

  it('says that none is missing, and goes back to the library by clearing the filters', () => {
    open();
    answer(last('q').requestId, []);
    expect(screen.getByText('libraryMissingNone')).toBeInTheDocument();
    fireEvent.click(screen.getAllByText('libraryClearFilters')[0]);
    expect(screen.getByLabelText('select a.mp4')).toBeInTheDocument();
    expect(screen.queryByText('libraryMissingView')).toBeNull();
  });

  it('is refreshed when the library changes: an item that came back leaves the view', () => {
    const { rerender } = render(page([video('a.mp4')], { revision: 0 }));
    fireEvent.click(screen.getByLabelText(/libraryMissingOnly/));
    const first = last('q');
    answer(first.requestId, [item('gone.mp4', { state: 'missing', external: true })]);
    rerender(page([video('a.mp4')], { revision: 1 }));
    const second = last('q');
    expect(second.requestId).not.toBe(first.requestId);
    expect(second.states).toEqual(['missing']);
    answer(second.requestId, []);
    expect(screen.queryByLabelText('select gone.mp4')).toBeNull();
  });

  it('does not select what disappeared from the view', () => {
    open();
    const first = last('q');
    answer(first.requestId, [item('gone.mp4', { state: 'missing', external: true })]);
    fireEvent.click(screen.getByLabelText('select gone.mp4'));
    expect(screen.getByLabelText('select gone.mp4')).toBeChecked();
    fireEvent.click(screen.getByLabelText(/libraryMissingOnly/));
    expect(screen.queryByText(/libraryRemoveFromLibrary/)).toBeNull();
  });
});

describe('the toast of the videos that came in by themselves', () => {
  const roots = (imported: number, relinked = 0) => send('RootsState', { running: true, functional: true, imported, relinked, roots: [] });
  const withNotify = (notify: any, props: any = {}) => page([video('a.mp4')], { notify, ...props });

  it('asks where the count stands when the page opens, and says nothing of what was there before', () => {
    const notify = vi.fn();
    render(withNotify(notify));
    expect(posted.some((p) => p.message === 'RootsList')).toBe(true);
    roots(12, 3);
    roots(12, 3);
    expect(notify).not.toHaveBeenCalled();
  });

  it('tells each new import once, as one toast that is replaced by the total', () => {
    const notify = vi.fn();
    render(withNotify(notify));
    roots(5);
    roots(7);
    expect(notify).toHaveBeenCalledTimes(1);
    expect(notify.mock.calls[0][0]).toMatchObject({ id: 'LibraryAutoImport', progress: 0, progressMax: 0 });
    expect(notify.mock.calls[0][0].title).toContain('rootsArrivedImported {"count":2}');
    // the same state again (the host sends it for any change): nothing new
    roots(7);
    expect(notify).toHaveBeenCalledTimes(1);
    roots(8, 1);
    expect(notify).toHaveBeenCalledTimes(2);
    expect(notify.mock.calls[1][0].title).toContain('rootsArrivedImported {"count":3}');
    expect(notify.mock.calls[1][0].title).toContain('rootsArrivedRelinked {"count":1}');
  });

  it('does not tell again when the page is opened again, nor after the host restarted', () => {
    const notify = vi.fn();
    const first = render(withNotify(notify));
    roots(5);
    roots(6);
    expect(notify).toHaveBeenCalledTimes(1);
    first.unmount();
    // opened again: where the count stands now is where it starts
    render(withNotify(notify));
    roots(6);
    expect(notify).toHaveBeenCalledTimes(1);
    // the host restarted: its counters begin again, which is not news
    roots(0);
    expect(notify).toHaveBeenCalledTimes(1);
    roots(2);
    expect(notify).toHaveBeenCalledTimes(2);
    expect(notify.mock.calls[1][0].title).toContain('"count":2');
  });

  it('ignores what is not a state of the folders, and listens to nothing without a place to show it', () => {
    const notify = vi.fn();
    const { unmount } = render(withNotify(notify));
    send('RootsState', { imported: 5, roots: 'x' });
    send('RootsNotice', { code: 'BadRequest' });
    roots(1);
    roots(1);
    expect(notify).not.toHaveBeenCalled();
    unmount();
    expect(listeners).toHaveLength(0);
    posted.length = 0;
    render(withNotify(undefined));
    expect(posted.some((p) => p.message === 'RootsList')).toBe(false);
  });
});

describe('the missing view draws each item by what it is', () => {
  const openIn = (tab: string) => {
    render(page([video('a.mp4')], { videoType: tab }));
    fireEvent.click(screen.getByLabelText(/libraryMissingOnly/));
  };
  const gone = [
    item('gone-shot.png', { kind: 'Screenshot', state: 'missing', external: true, origin: 'imported' }),
    item('gone-clip.mp4', { kind: 'Clip', state: 'missing' }),
    item('gone-session.mkv', { kind: 'Session', state: 'missing' }),
  ];

  it.each(['Sessions', 'Clips', 'Screenshots'])('draws a missing screenshot as a screenshot, and a missing video as a video, from the %s tab', (tab) => {
    openIn(tab);
    const q = last('q');
    expect(q.kinds).toBeUndefined();
    answer(q.requestId, gone);
    const shot = screen.getByLabelText('select gone-shot.png').closest('label')!;
    expect(shot).toHaveTextContent('shot');
    expect(shot).not.toHaveTextContent('card:');
    expect(shot).toHaveTextContent('state:missing');
    const clip = screen.getByLabelText('select gone-clip.mp4').closest('label')!;
    expect(clip).toHaveTextContent('card:Clips');
    expect(clip).toHaveTextContent('state:missing');
    expect(clip).not.toHaveTextContent('shot');
    const session = screen.getByLabelText('select gone-session.mkv').closest('label')!;
    expect(session).toHaveTextContent('card:Sessions');
    expect(session).toHaveTextContent('state:missing');
  });

  it('keeps drawing a normal screenshot of the screenshots tab, and a normal video of the other tabs, by their tab', () => {
    const { unmount } = render(page([video('s.png')], { videoType: 'Screenshots' }));
    expect(screen.getByLabelText('select s.png').closest('label')).toHaveTextContent('shot');
    unmount();
    render(page([video('c.mp4')], { videoType: 'Sessions' }));
    expect(screen.getByLabelText('select c.mp4').closest('label')).toHaveTextContent('card:Sessions');
  });
});

describe('the unavailable that are more than a page', () => {
  const many = (n: number, from = 0) =>
    Array.from({ length: n }, (_, i) => item(`off-${String(from + i).padStart(4, '0')}.mp4`, { state: 'offline', external: true, origin: 'imported', capturedAt: new Date(Date.UTC(2025, 0, 1) + (from + i) * 1000).toISOString() }));
  const names = () => screen.getAllByRole('checkbox').map((x) => x.getAttribute('aria-label') ?? '').filter((x) => x.startsWith('select ')).map((x) => x.replace('select ', ''));

  it('asks for a page of them on opening, not for all, and for the next one only when the user reaches the end', () => {
    // the pushed list is older than every unavailable item, so it is the tail of the list
    render(page([video('ok.mp4', { date: '2024-01-01T00:00:00' })]));
    const first = last('u');
    expect(first.offset).toBe(0);
    expect(first.limit).toBe(200);
    // the host orders by newest first
    answer(first.requestId, many(201).reverse().slice(0, 200), 201);
    expect(queries('u')).toHaveLength(1);
    // the pushed video is after the 200 loaded and could be followed by others of them: not shown yet
    expect(names()).toHaveLength(200);
    expect(screen.queryByLabelText('select ok.mp4')).toBeNull();

    fireEvent.click(screen.getByText('endReached'));
    const next = last('u');
    expect(next.offset).toBe(200);
    expect(next.limit).toBe(200);
    answer(next.requestId, many(1).reverse(), 201);
    const all = names();
    expect(all).toHaveLength(202);
    expect(all.at(-1)).toBe('ok.mp4');
    expect(all).toContain('off-0000.mp4');
    // all of them were loaded: reaching the end asks nothing more
    fireEvent.click(screen.getByText('endReached'));
    expect(queries('u')).toHaveLength(2);
  });

  it('puts the ones of the next page where the order says, with the others, and keeps the actions of the unavailable', () => {
    render(page([video('mid.mp4', { date: new Date(Date.UTC(2025, 0, 1, 0, 0, 5)).toISOString() })]));
    answer(last('u').requestId, many(10, 10).reverse().slice(0, 3), 4);
    // newest first: off-0019, 0018, 0017 and nothing beyond them
    expect(names()).toEqual(['off-0019.mp4', 'off-0018.mp4', 'off-0017.mp4']);
    fireEvent.click(screen.getByText('endReached'));
    answer(last('u').requestId, [many(1, 16)[0]], 4);
    expect(names().slice(0, 4)).toEqual(['off-0019.mp4', 'off-0018.mp4', 'off-0017.mp4', 'off-0016.mp4']);
    expect(names().at(-1)).toBe('mid.mp4');
    fireEvent.click(screen.getByLabelText('select off-0016.mp4'));
    expect(screen.getByLabelText('select off-0016.mp4')).toBeChecked();
    expect(screen.getByLabelText('select off-0016.mp4').closest('label')).toHaveTextContent('state:offline');
    expect(screen.getByText('remove off-0016.mp4')).toBeInTheDocument();
  });

  it('asks for no more when all of them are already here', () => {
    render(page([video('a.mp4')]));
    answer(last('u').requestId, many(2), 2);
    const before = queries('u').length;
    fireEvent.click(screen.getByText('endReached'));
    expect(queries('u')).toHaveLength(before);
  });
});
