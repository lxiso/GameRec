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
vi.mock('../components/Button', () => ({
  default: ({ text, onClick }: any) => (
    <button type='button' onClick={onClick}>
      {text}
    </button>
  ),
}));
// the virtual grid shows nothing without a layout: here it shows every item
vi.mock('react-virtuoso', () => ({
  Virtuoso: ({ totalCount, itemContent }: any) => (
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
      {p.external && (
        <button type='button' onClick={p.onRemoveReference}>
          {`remove ${p.video}`}
        </button>
      )}
    </label>
  ),
}));
vi.mock('../components/ScreenshotCard', () => ({ default: () => null }));
vi.mock('../integrations/league', () => ({ fetchAndUpdateLatestLeagueVersionIfNeeded: () => {} }));

import VideosPage, { gamePictures } from './VideosPage';

const video = (game: string, name: string): Video =>
  ({ game, fileName: name, size: 1, date: '2026-01-01T00:00:00', thumbnail: 't.jpg', folder: 'http://x', metadata: { duration: 1 } }) as Video;

const A = { ...video('G', 'a-ses.mp4'), id: 'ida' };
const B = { ...video('G', 'b-ses.mp4'), id: 'idb' };
const C = { ...video('G', 'c-ses.mp4'), id: 'idc' };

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

// the list the user looks at (the page asks the library other things too: what is unavailable, how many are missing)
const lastQuery = () => posted.filter((p) => p.message === 'LibraryQuery' && /^q/.test(p.data.requestId)).at(-1)!.data;

const page = (videos: Video[]) => (
  <VideosPage videoType='Sessions' gameList={['G']} game='All Games' sortBy='Latest' videos={videos} size={0} scrollPos={0} setScrollPos={() => {}} />
);

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  gamePictures.clear();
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

  it('does not purge the old browser drafts of videos the list it holds does not have (another game, a filter, a page)', () => {
    const old = { '/a-ses.mp4': { clips: [{ id: 1, start: 1, duration: 1 }] }, '/elsewhere.mp4': { clips: [{ id: 2, start: 2, duration: 2 }] } };
    localStorage.setItem('videoMetadata', JSON.stringify(old));
    const view = render(page([A]));
    view.rerender(page([B]));
    view.rerender(page([]));
    expect(JSON.parse(localStorage.getItem('videoMetadata')!)).toEqual(old);
    localStorage.clear();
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

  it('sends to the trash by id what is selected, wherever it is in the list now', () => {
    const { rerender } = render(page([A, B, C]));
    fireEvent.click(screen.getByLabelText('select G/c-ses.mp4'));
    rerender(page([C, A]));
    fireEvent.click(screen.getByText('componentVideoDeleteControlsItem04'));
    const sent = posted.find((p) => p.message === 'LibraryMutate')!;
    expect(sent.data).toMatchObject({ op: 'trash', target: { ids: ['idc'] } });
    expect(posted.find((p) => p.message === 'Delete')).toBeUndefined();
  });

  it('drops from the selection what is gone from the list and does not delete it', () => {
    const { rerender } = render(page([A, B]));
    fireEvent.click(screen.getByLabelText('select G/a-ses.mp4'));
    fireEvent.click(screen.getByLabelText('select G/b-ses.mp4'));
    rerender(page([B]));
    fireEvent.click(screen.getByText('componentVideoDeleteControlsItem04'));
    expect(posted.find((p) => p.message === 'LibraryMutate')!.data).toMatchObject({ op: 'trash', target: { ids: ['idb'] } });
  });

  it('tells two videos with the same game and name apart by their id', () => {
    // the same path in two roots: what is selected is the media, not the name
    const external = { ...video('G', 'a-ses.mp4'), id: 'ext-a' };
    render(page([A, external]));
    const boxes = screen.getAllByLabelText('select G/a-ses.mp4');
    expect(boxes).toHaveLength(2);
    fireEvent.click(boxes[1]);
    expect(boxes[0]).not.toBeChecked();
    expect(boxes[1]).toBeChecked();
    fireEvent.click(screen.getByText('componentVideoDeleteControlsItem04'));
    expect(posted.find((p) => p.message === 'LibraryMutate')!.data).toMatchObject({ op: 'trash', target: { ids: ['ext-a'] } });
  });

  it('keeps the selection of a video that was renamed or moved, because it is the same media', () => {
    const { rerender } = render(page([A, B]));
    fireEvent.click(screen.getByLabelText('select G/a-ses.mp4'));
    rerender(page([{ ...A, game: 'Other', fileName: 'renamed-ses.mp4' }, B]));
    expect(screen.getByLabelText('select Other/renamed-ses.mp4')).toBeChecked();
  });

  it('still deletes by name a video that has no id yet', () => {
    const fresh = video('G', 'new-ses.mp4');
    render(page([fresh, A]));
    fireEvent.click(screen.getByLabelText('select G/new-ses.mp4'));
    fireEvent.click(screen.getByText('componentVideoDeleteControlsItem04'));
    expect(posted.find((p) => p.message === 'Delete')!.data).toEqual({ filePaths: ['G/new-ses.mp4'] });
    expect(posted.find((p) => p.message === 'LibraryMutate')).toBeUndefined();
  });

  describe('what stays where the user keeps it', () => {
    const ref = { ...video('G', 'ref.mp4'), id: 'idr', external: true, imported: true, mediaUrl: 'http://s/m/idr/ref.mp4' } as Video;

    it('is taken out of the library by id, never sent to the trash or deleted by name', () => {
      render(page([A, ref]));
      fireEvent.click(screen.getByLabelText('select G/ref.mp4'));
      expect(screen.queryByText('componentVideoDeleteControlsItem04')).toBeNull(); // nothing here to delete
      fireEvent.click(screen.getByText('libraryRemoveFromLibrary (1)'));
      expect(posted.find((p) => p.message === 'LibraryMutate')!.data).toMatchObject({ op: 'removeFromLibrary', target: { ids: ['idr'] } });
      expect(posted.find((p) => p.message === 'Delete')).toBeUndefined();
      expect(screen.getByLabelText('select G/ref.mp4')).not.toBeChecked();
    });

    it('is left out of the delete when it is selected with a file of the library, and stays selected', () => {
      render(page([A, ref]));
      fireEvent.click(screen.getByLabelText('select G/a-ses.mp4'));
      fireEvent.click(screen.getByLabelText('select G/ref.mp4'));
      fireEvent.click(screen.getByText('componentVideoDeleteControlsItem04'));
      const mutations = posted.filter((p) => p.message === 'LibraryMutate');
      expect(mutations).toHaveLength(1);
      expect(mutations[0].data).toMatchObject({ op: 'trash', target: { ids: ['ida'] } });
      expect(screen.getByLabelText('select G/ref.mp4')).toBeChecked();
      expect(screen.getByLabelText('select G/a-ses.mp4')).not.toBeChecked();
    });

    it('is taken out of the library from its own card, by its id', () => {
      render(page([A, ref]));
      fireEvent.click(screen.getByText('remove ref.mp4'));
      expect(posted.find((p) => p.message === 'LibraryMutate')!.data).toMatchObject({ op: 'removeFromLibrary', target: { ids: ['idr'] } });
      expect(posted.find((p) => p.message === 'Delete')).toBeUndefined();
    });

    it('comes from the library when the user searches, with its address and picture', () => {
      render(page([A, ref]));
      fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'ref' } });
      act(() => {
        vi.advanceTimersByTime(250);
      });
      answer(lastQuery().requestId, [item('ref.mp4', { id: 'idr', kind: 'Import', external: true, origin: 'imported', mediaUrl: 'http://s/m/idr/ref.mp4', thumbUrl: 'http://s/t/idr.jpg', thumbnail: null, folder: null })]);
      fireEvent.click(screen.getByLabelText('select G/ref.mp4'));
      fireEvent.click(screen.getByText('libraryRemoveFromLibrary (1)'));
      expect(posted.find((p) => p.message === 'LibraryMutate')!.data).toMatchObject({ op: 'removeFromLibrary', target: { ids: ['idr'] } });
    });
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

  it('favorites what is selected by its id and shows what came of it, then tries again only what failed', () => {
    render(page([A, B, C]));
    fireEvent.click(screen.getByLabelText('select G/a-ses.mp4'));
    fireEvent.click(screen.getByLabelText('select G/c-ses.mp4'));
    fireEvent.click(screen.getByText('libraryFavorite'));
    const sent = posted.find((p) => p.message === 'LibraryMutate')!.data;
    expect(sent).toMatchObject({ op: 'favorite', target: { ids: ['ida', 'idc'] } });

    act(() => {
      listeners.slice().forEach((l) =>
        l({ data: { message: 'LibraryMutateResult', data: JSON.stringify({ requestId: sent.requestId, op: 'favorite', ok: 1, skipped: [], failed: [{ id: 'idc', code: 'IoError' }], undoAvailable: true }) } } as unknown as Event),
      );
    });
    expect(screen.getByRole('status')).toHaveTextContent('libraryResult');
    expect(screen.getByRole('status')).toHaveTextContent('"failed":1');
    fireEvent.click(screen.getByText('libraryRetryFailed'));
    const again = posted.filter((p) => p.message === 'LibraryMutate').at(-1)!.data;
    expect(again).toMatchObject({ op: 'favorite', target: { ids: ['idc'] } });
    // the answer to the retry brings the undo back
    act(() => {
      listeners.slice().forEach((l) => l({ data: { message: 'LibraryMutateResult', data: JSON.stringify({ requestId: again.requestId, op: 'favorite', ok: 1, skipped: [], failed: [], undoAvailable: true }) } } as unknown as Event));
    });
    fireEvent.click(screen.getByText('libraryUndo'));
    expect(posted.filter((p) => p.message === 'LibraryMutate').at(-1)!.data.op).toBe('undo');
  });

  it('sends a tag for the selected and clears the box', () => {
    render(page([A, B]));
    fireEvent.click(screen.getByLabelText('select G/b-ses.mp4'));
    const box = screen.getByLabelText('libraryTagLabel') as HTMLInputElement;
    fireEvent.change(box, { target: { value: 'Clutch' } });
    fireEvent.submit(box.closest('form')!);
    expect(posted.find((p) => p.message === 'LibraryMutate')!.data).toMatchObject({ op: 'tagAdd', target: { ids: ['idb'] }, args: { tag: 'Clutch' } });
    expect(box.value).toBe('');
  });

  it('does not send an empty tag', () => {
    render(page([A]));
    fireEvent.click(screen.getByLabelText('select G/a-ses.mp4'));
    const box = screen.getByLabelText('libraryTagLabel') as HTMLInputElement;
    fireEvent.change(box, { target: { value: '   ' } });
    fireEvent.submit(box.closest('form')!);
    expect(posted.filter((p) => p.message === 'LibraryMutate')).toHaveLength(0);
  });

  it('says so when the request was turned down', () => {
    render(page([A]));
    fireEvent.click(screen.getByLabelText('select G/a-ses.mp4'));
    fireEvent.click(screen.getByText('libraryFavorite'));
    const sent = posted.find((p) => p.message === 'LibraryMutate')!.data;
    act(() => {
      listeners.slice().forEach((l) => l({ data: { message: 'LibraryMutateResult', data: JSON.stringify({ requestId: sent.requestId, op: 'favorite', ok: 0, skipped: [], failed: [], refused: 'CountMismatch' }) } } as unknown as Event));
    });
    expect(screen.getByRole('status')).toHaveTextContent('libraryRefused');
    expect(screen.getByRole('status')).toHaveTextContent('CountMismatch');
  });

  describe('the low-disk warning', () => {
    const lowDisk = () =>
      act(() => {
        const body = {
          overview: {
            roots: [], trash: { items: 2, bytes: 500 }, protected: { items: 0, bytes: 0 }, offline: { items: 0, bytes: 0 }, missing: { items: 0, bytes: 0 },
            lowDisk: true, freeAfterEmptyingTrash: 900,
          },
          trash: { items: [], bytes: 500, spaceNotFreed: true },
        };
        listeners.slice().forEach((l) => l({ data: { message: 'LibraryStorageInfo', data: JSON.stringify(body) } } as unknown as Event));
      });

    it('shows the preview of the cleanup, and runs it only when asked', () => {
      render(page([A]));
      lowDisk();
      fireEvent.click(within(screen.getByRole('alert')).getByText('storageLowDiskPreview'));
      expect(posted.some((p) => p.message === 'LibraryRetentionPreview')).toBe(true);
      act(() => {
        const preview = { items: [], trashPurges: 1, bytesToMove: 0, bytesFreedNow: 500, shortfallBytes: 0, pressure: false, protected: {} };
        listeners.slice().forEach((l) => l({ data: { message: 'LibraryRetentionPreviewResult', data: JSON.stringify(preview) } } as unknown as Event));
      });
      expect(posted.some((p) => p.message === 'LibraryRetentionRun')).toBe(false);
      fireEvent.click(screen.getByText('storageRunNow'));
      expect(posted.some((p) => p.message === 'LibraryRetentionRun')).toBe(true);
    });

    it('empties the trash after the question and not before', () => {
      render(page([A]));
      lowDisk();
      const alert = screen.getByRole('alert');
      fireEvent.click(within(alert).getByText(/storageLowDiskEmpty/));
      expect(posted.some((p) => p.message === 'LibraryMutate')).toBe(false);
      fireEvent.click(within(alert).getByText('storageEmptyYes'));
      expect(posted.filter((p) => p.message === 'LibraryMutate').at(-1)!.data).toMatchObject({ op: 'emptyTrash' });
    });

    it('opens the storage settings', () => {
      window.location.hash = '#/';
      render(page([A]));
      lowDisk();
      fireEvent.click(within(screen.getByRole('alert')).getByText('storageLowDiskSettings'));
      expect(window.location.hash).toBe('#/settings/storage');
    });
  });
});

describe("the background work of the library", () => {
  const withProbe = (probe?: { pending: number; paused: boolean }, videos: Video[] = [A]) => (
    <VideosPage videoType="Sessions" gameList={["G"]} game="All Games" sortBy="Latest" videos={videos} size={0} scrollPos={0} setScrollPos={() => {}} probe={probe} />
  );

  it("says how much is left while the list is already shown, and that it waits for a recording", () => {
    const { rerender } = render(withProbe({ pending: 7, paused: false }));
    expect(screen.getByLabelText("select G/a-ses.mp4")).toBeInTheDocument();
    expect(screen.getByText(/libraryProbeWorking/)).toHaveTextContent("\"count\":7");
    rerender(withProbe({ pending: 7, paused: true }));
    expect(screen.getByText(/libraryProbePaused/)).toBeInTheDocument();
    rerender(withProbe({ pending: 0, paused: false }));
    expect(screen.queryByText(/libraryProbe/)).toBeNull();
  });

  it("lists a video that has no picture yet without a broken image", () => {
    const pending = { ...A, thumbnail: "", thumbnailPending: true } as Video;
    const { container } = render(withProbe(undefined, [pending]));
    expect(screen.getByLabelText("select G/a-ses.mp4")).toBeInTheDocument();
    expect(Array.from(container.querySelectorAll("img")).every((img) => !(img.getAttribute("src") ?? "").includes(".thumbs/"))).toBe(true);
  });
});

describe("the import from the page", () => {
  it("opens the import dialog from the toolbar with the games of the library, and closes it", () => {
    render(page([A]));
    expect(screen.queryByRole("dialog")).toBeNull();
    fireEvent.click(screen.getByText("importButton"));
    expect(screen.getByRole("dialog")).toBeInTheDocument();
    expect(posted.some((p) => p.message === "GetCapabilities")).toBe(true);
    fireEvent.click(screen.getByLabelText("importClose"));
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(posted.some((p) => p.message === "ImportCancel")).toBe(true);
  });
});

describe('the games at the side', () => {
  const answerGames = (games: Record<string, number>, total: number) => {
    const asked = posted.filter((p) => p.message === 'LibraryQuery' && /^g/.test(p.data.requestId)).at(-1)!.data;
    const body = { requestId: asked.requestId, items: [], total, revision: 1, facets: { years: {}, games, kinds: {} }, totals: { count: total, bytes: 0 } };
    act(() => {
      listeners.slice().forEach((l) => l({ data: { message: 'LibraryPage', data: JSON.stringify(body) } } as unknown as Event));
    });
    return asked;
  };
  const side = () => within(screen.getByRole('complementary'));
  const names = () => side().getAllByRole('button').map((b) => b.getAttribute('title'));

  it('lists the ones this tab has, the one with most first, counted whatever is being looked at', () => {
    render(<VideosPage videoType='Sessions' gameList={['A', 'B', 'Only clips']} game='B' sortBy='Oldest' videos={[]} size={0} scrollPos={0} setScrollPos={() => {}} />);
    const asked = answerGames({ A: 2, B: 5 }, 7);
    expect(asked.games).toBeUndefined();
    expect(asked.kinds).toEqual(['Session']);
    expect(names()).toEqual(['libraryAllGames', 'B', 'A']);
    expect(side().getByTitle('B')).toHaveAttribute('aria-pressed', 'true');
    expect(side().getByTitle('libraryAllGames')).toHaveTextContent('7');
  });

  it('asks for the lists of a game with one click, in the order chosen', () => {
    render(<VideosPage videoType='Sessions' gameList={['A', 'B']} game='All Games' sortBy='Oldest' videos={[]} size={0} scrollPos={0} setScrollPos={() => {}} />);
    fireEvent.click(side().getByTitle('A'));
    expect(posted.filter((p) => p.message === 'RetrieveVideos').at(-1)!.data).toMatchObject({ game: 'A', sortBy: 'Oldest' });
    fireEvent.change(screen.getByLabelText('librarySort'), { target: { value: 'Largest' } });
    expect(posted.filter((p) => p.message === 'RetrieveVideos').at(-1)!.data).toMatchObject({ game: 'All Games', sortBy: 'Largest' });
  });
});
