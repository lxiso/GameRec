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
    <div>
      {p.video}
      {p.state && <span>{`state:${p.state}`}</span>}
      {p.onLocate && (
        <button type='button' onClick={p.onLocate} disabled={p.locating}>
          {`locate ${p.video}`}
        </button>
      )}
    </div>
  ),
}));
vi.mock('../components/ScreenshotCard', () => ({ default: () => null }));
vi.mock('../components/VideoSortControls', () => ({ default: () => null }));
vi.mock('../integrations/league', () => ({ fetchAndUpdateLatestLeagueVersionIfNeeded: () => {} }));

import VideosPage from './VideosPage';

const video = (name: string): Video =>
  ({ game: 'G', fileName: name, size: 1, date: '2026-01-02T00:00:00', thumbnail: 't.jpg', folder: 'http://x', metadata: { duration: 1 }, id: `id-${name}` }) as Video;

const item = (name: string, over: any = {}) => ({
  id: `id-${name}`, kind: 'Clip', game: 'G', fileName: name, capturedAt: '2026-01-01T00:00:00Z', size: 1, favorite: false, tags: [],
  state: 'missing', rootId: 'ext_1', external: true, origin: 'imported', inAlbums: 0, badges: [], thumbnail: 't.jpg', folder: 'http://x', ...over,
});

const send = (message: string, body: unknown) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });

const capabilities = (library: any) => send('Capabilities', { game: null, library });
const answer = (requestId: string, items: any[]) =>
  send('LibraryPage', { requestId, items, total: items.length, revision: 1, facets: { years: {}, games: {}, kinds: {} }, totals: { count: items.length, bytes: 0 } });
const lastQuery = () => posted.filter((p) => p.message === 'LibraryQuery' && p.data.requestId.startsWith('q')).at(-1)!.data;
const sent = (message: string) => posted.filter((p) => p.message === message);

// the view of what is missing, with one missing reference in it
const openMissing = (library: any) => {
  render(<VideosPage videoType='Clips' gameList={['G']} game='All Games' sortBy='Latest' videos={[video('a.mp4')]} size={0} scrollPos={0} setScrollPos={() => {}} />);
  capabilities(library);
  fireEvent.click(screen.getByLabelText(/libraryMissingOnly/));
  answer(lastQuery().requestId, [item('gone.mp4')]);
};

const candidate = (over: any = {}) => ({ path: 'C:\v\gone.mp4', fileName: 'gone.mkv', size: 5, durationSec: 90.4, originalDurationSec: 90, deltaSec: 0.4, stamp: '5:1', newMediaId: null, ...over });
const offer = (body: any = {}) => send('LibraryRemuxSuggestion', { requestId: sent('LibraryRemuxSuggest').at(-1)!.data.requestId, mediaId: 'id-gone.mp4', ok: true, candidate: candidate(), ...body });

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  vi.useFakeTimers({ shouldAdvanceTime: true });
});
afterEach(() => vi.useRealTimers());

const library = { picker: true, pathField: true, dragPaths: false, watcher: true, relink: true, remux: true };

describe('the suggestion of a remux in the view of what is missing', () => {
  it('asks the host about the missing reference, and shows nothing until it offers a file', () => {
    openMissing(library);
    expect(sent('LibraryRemuxSuggest')[0].data).toMatchObject({ mediaId: 'id-gone.mp4' });
    expect(screen.queryByTestId('remux-panel')).toBeNull();
  });

  it('shows the offer with the two lengths, and sends nothing to link on its own', () => {
    openMissing(library);
    offer();
    expect(screen.getByTestId('remux-id-gone.mp4')).toHaveTextContent('libraryRemuxOffer');
    expect(screen.getByTestId('remux-id-gone.mp4')).toHaveTextContent('"original":"gone.mp4"');
    expect(screen.getByTestId('remux-id-gone.mp4')).toHaveTextContent('"file":"gone.mkv"');
    expect(screen.getByTestId('remux-id-gone.mp4')).toHaveTextContent('libraryRemuxLengths');
    expect(sent('LibraryRemuxAccept')).toHaveLength(0);
    expect(sent('LibraryRelink')).toHaveLength(0);
    expect(sent('LibraryRelinkPick')).toHaveLength(0);
  });

  it('needs a second step: "Use this file" only explains, and only "Confirm" sends the yes', () => {
    openMissing(library);
    offer();
    fireEvent.click(screen.getByText('libraryRemuxUse'));
    expect(sent('LibraryRemuxAccept')).toHaveLength(0);
    expect(screen.getByTestId('remux-explain')).toHaveTextContent('libraryRemuxConfirm');
    expect(screen.getByTestId('remux-explain')).not.toHaveTextContent('libraryRemuxConfirmMerge');
    // closing the question sends nothing
    fireEvent.click(screen.getByText('libraryRelinkCancel'));
    expect(screen.queryByTestId('remux-explain')).toBeNull();
    expect(sent('LibraryRemuxAccept')).toHaveLength(0);
    fireEvent.click(screen.getByText('libraryRemuxUse'));
    fireEvent.click(screen.getByText('libraryRemuxConfirmButton'));
    const [yes] = sent('LibraryRemuxAccept');
    expect(yes.data).toMatchObject({ mediaId: 'id-gone.mp4', path: 'C:\v\gone.mp4', stamp: '5:1' });
  });

  it('says that another video will be taken out of the library when the watcher already brought the file in', () => {
    openMissing(library);
    offer({ candidate: candidate({ newMediaId: 'n1' }) });
    fireEvent.click(screen.getByText('libraryRemuxUse'));
    expect(screen.getByTestId('remux-explain')).toHaveTextContent('libraryRemuxConfirmMerge');
  });

  it('tells when it is done and says why when it was refused, in a way that can be closed', () => {
    openMissing(library);
    offer();
    fireEvent.click(screen.getByText('libraryRemuxUse'));
    fireEvent.click(screen.getByText('libraryRemuxConfirmButton'));
    send('LibraryRemuxResult', { requestId: sent('LibraryRemuxAccept')[0].data.requestId, mediaId: 'id-gone.mp4', ok: false, code: 'SuggestionStale' });
    expect(screen.getByTestId('remux-outcome')).toHaveTextContent('libraryRemuxError_SuggestionStale');
    expect(screen.getByRole('alert')).toBeInTheDocument();
    fireEvent.click(screen.getByText('libraryRelinkDismiss'));
    expect(screen.queryByTestId('remux-outcome')).toBeNull();
  });

  it('shows a file that cannot be accepted as it is, without a way to accept it', () => {
    openMissing(library);
    offer({ ok: false, code: 'NewItemHasUserData', candidate: candidate({ newMediaId: 'n1' }) });
    expect(screen.getByTestId('remux-id-gone.mp4')).toHaveTextContent('libraryRemuxError_NewItemHasUserData');
    expect(screen.queryByText('libraryRemuxUse')).toBeNull();
    expect(sent('LibraryRemuxAccept')).toHaveLength(0);
  });

  it('can be turned down for now, and the host is not asked to link', () => {
    openMissing(library);
    offer();
    fireEvent.click(screen.getByText('libraryRemuxIgnore'));
    expect(screen.queryByTestId('remux-panel')).toBeNull();
    expect(sent('LibraryRemuxAccept')).toHaveLength(0);
  });

  it('is not asked when the host does not say it can, and not outside the view of what is missing', () => {
    openMissing({ ...library, remux: undefined });
    expect(sent('LibraryRemuxSuggest')).toHaveLength(0);
    expect(screen.queryByTestId('remux-panel')).toBeNull();
  });

  it('is not asked in the normal view', () => {
    render(<VideosPage videoType='Clips' gameList={['G']} game='All Games' sortBy='Latest' videos={[video('a.mp4')]} size={0} scrollPos={0} setScrollPos={() => {}} />);
    capabilities(library);
    expect(sent('LibraryRemuxSuggest')).toHaveLength(0);
  });
});
