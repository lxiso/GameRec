import { act, fireEvent, render, screen, within } from '@testing-library/react';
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
// the virtual grid shows nothing without a layout: here it shows every item
vi.mock('react-virtuoso', () => ({
  VirtuosoGrid: ({ totalCount, itemContent }: any) => (
    <div>
      {Array.from({ length: totalCount }, (_, i) => (
        <div key={i}>{itemContent(i)}</div>
      ))}
    </div>
  ),
}));
vi.mock('../components/Card', () => ({
  default: (p: any) => (
    <label>
      <input type='checkbox' aria-label={`select ${p.game}/${p.video}`} checked={!!p.checked} onChange={p.onChange} />
      {p.game}/{p.video}
    </label>
  ),
}));
vi.mock('../components/ScreenshotCard', () => ({ default: () => null }));
vi.mock('../components/VideoSortControls', () => ({ default: () => null }));
vi.mock('../integrations/league', () => ({ fetchAndUpdateLatestLeagueVersionIfNeeded: () => {} }));

import VideosPage from './VideosPage';

const video = (game: string, name: string): Video =>
  ({ game, fileName: name, size: 1, date: '2026-01-01T00:00:00', thumbnail: 't.jpg', folder: 'http://x', metadata: { duration: 1 } }) as Video;

const A = video('G', 'a-ses.mp4');
const B = video('G', 'b-ses.mp4');
const C = video('G', 'c-ses.mp4');

const item = (name: string, over: any = {}) => ({
  id: name, kind: 'Session', game: 'G', fileName: name, capturedAt: '2026-01-01T00:00:00Z', size: 1, favorite: false, tags: [],
  state: 'ok', rootId: 'main', external: false, origin: 'recorded', inAlbums: 0, badges: [], thumbnail: 't.jpg', folder: 'http://x', ...over,
});

const answer = (requestId: string, items: any[], years: any = {}) => {
  const page = { requestId, items, total: items.length, revision: 1, facets: { years, games: {}, kinds: {} }, totals: { count: items.length, bytes: 0 } };
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message: 'LibraryPage', data: JSON.stringify(page) } } as unknown as Event));
  });
};

const lastQuery = () => posted.filter((p) => p.message === 'LibraryQuery').at(-1)!.data;

const page = (videos: Video[]) => (
  <VideosPage videoType='Sessions' gameList={['G']} game='All Games' sortBy='Latest' videos={videos} size={0} scrollPos={0} setScrollPos={() => {}} />
);

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  vi.useFakeTimers({ shouldAdvanceTime: true });
});
afterEach(() => vi.useRealTimers());

describe('the videos page', () => {
  it('shows the lists the application pushes while nobody is filtering, and asks the library only for the timeline', () => {
    render(page([A, B]));
    expect(screen.getByLabelText('select G/a-ses.mp4')).toBeInTheDocument();
    expect(screen.getByLabelText('select G/b-ses.mp4')).toBeInTheDocument();
    expect(lastQuery().limit).toBe(1);
    expect(lastQuery().kinds).toEqual(['Session']);
  });

  it('keeps the same videos selected when the list changes under it', () => {
    const { rerender } = render(page([A, B, C]));
    fireEvent.click(screen.getByLabelText('select G/b-ses.mp4'));
    fireEvent.click(screen.getByLabelText('select G/c-ses.mp4'));
    // a new video comes first: by position, b and c would now be a and b
    const fresh = video('G', 'new-ses.mp4');
    rerender(page([fresh, A, B, C]));
    expect(screen.getByLabelText('select G/b-ses.mp4')).toBeChecked();
    expect(screen.getByLabelText('select G/c-ses.mp4')).toBeChecked();
    expect(screen.getByLabelText('select G/a-ses.mp4')).not.toBeChecked();
    expect(screen.getByLabelText('select G/new-ses.mp4')).not.toBeChecked();
  });

  it('deletes by name what is selected, wherever it is in the list now', () => {
    const { rerender } = render(page([A, B, C]));
    fireEvent.click(screen.getByLabelText('select G/c-ses.mp4'));
    rerender(page([C, A]));
    fireEvent.click(screen.getByText('componentVideoDeleteControlsItem04'));
    const sent = posted.find((p) => p.message === 'Delete')!;
    expect(sent.data).toEqual({ filePaths: ['G/c-ses.mp4'] });
  });

  it('drops from the selection what is gone from the list and does not delete it', () => {
    const { rerender } = render(page([A, B]));
    fireEvent.click(screen.getByLabelText('select G/a-ses.mp4'));
    fireEvent.click(screen.getByLabelText('select G/b-ses.mp4'));
    rerender(page([B]));
    fireEvent.click(screen.getByText('componentVideoDeleteControlsItem04'));
    expect(posted.find((p) => p.message === 'Delete')!.data).toEqual({ filePaths: ['G/b-ses.mp4'] });
  });

  it('selects a range with shift', () => {
    render(page([A, B, C]));
    fireEvent.click(screen.getByLabelText('select G/a-ses.mp4'));
    fireEvent.click(screen.getByLabelText('select G/c-ses.mp4'), { shiftKey: true });
    expect(screen.getByLabelText('select G/b-ses.mp4')).toBeChecked();
    expect(screen.getByLabelText('select G/c-ses.mp4')).toBeChecked();
  });

  it('searches after a pause, shows what the library answers and not the pushed list', () => {
    render(page([A, B]));
    fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'clutch' } });
    expect(posted.filter((p) => p.data?.text === 'clutch')).toHaveLength(0); // not on every key
    act(() => {
      vi.advanceTimersByTime(250);
    });
    expect(lastQuery().text).toBe('clutch');
    answer(lastQuery().requestId, [item('only-ses.mp4')]);
    expect(screen.getByLabelText('select G/only-ses.mp4')).toBeInTheDocument();
    expect(screen.queryByLabelText('select G/a-ses.mp4')).toBeNull();
  });

  it('says so when nothing matches, and the clear button brings the lists back', () => {
    render(page([A, B]));
    fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'zzz' } });
    act(() => {
      vi.advanceTimersByTime(250);
    });
    answer(lastQuery().requestId, []);
    expect(screen.getByRole('status')).toHaveTextContent('libraryNoResults');
    fireEvent.click(within(screen.getByRole('status')).getByText('libraryClearFilters'));
    expect(screen.getByLabelText('select G/a-ses.mp4')).toBeInTheDocument();
    expect((screen.getByRole('searchbox') as HTMLInputElement).value).toBe('');
  });

  it('narrows to a month from the timeline and goes back when it is chosen again', () => {
    render(page([A, B]));
    answer(lastQuery().requestId, [item('a-ses.mp4')], { '2026': { '1': 4, '2': 1 } });
    const january = screen.getByRole('button', { name: /\(4\)/ });
    fireEvent.click(january);
    const asked = lastQuery();
    expect(new Date(asked.from).getTime()).toBe(new Date(2026, 0, 1).getTime());
    expect(new Date(asked.to).getTime()).toBe(new Date(2026, 1, 1).getTime());
    expect(january).toHaveAttribute('aria-pressed', 'true');
    answer(asked.requestId, [item('a-ses.mp4')], { '2026': { '1': 4, '2': 1 } });
    fireEvent.click(screen.getByRole('button', { name: /\(4\)/ }));
    expect(lastQuery().from).toBeUndefined();
  });

  it('drops an old answer that arrives after a newer search', () => {
    render(page([A]));
    fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'one' } });
    act(() => {
      vi.advanceTimersByTime(250);
    });
    const first = lastQuery().requestId;
    fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'two' } });
    act(() => {
      vi.advanceTimersByTime(250);
    });
    answer(lastQuery().requestId, [item('two-ses.mp4')]);
    answer(first, [item('one-ses.mp4')]);
    expect(screen.getByLabelText('select G/two-ses.mp4')).toBeInTheDocument();
    expect(screen.queryByLabelText('select G/one-ses.mp4')).toBeNull();
  });
});
