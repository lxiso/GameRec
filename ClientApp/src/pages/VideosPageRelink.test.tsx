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

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  vi.useFakeTimers({ shouldAdvanceTime: true });
});
afterEach(() => vi.useRealTimers());

describe('"Locate..." in the view of what is missing, with the dialog of the host', () => {
  const library = { picker: true, pathField: true, dragPaths: false, watcher: true, relink: true };

  it('asks the host to open its dialog for that video, and tells when it is done', () => {
    openMissing(library);
    fireEvent.click(screen.getByText('locate gone.mp4'));
    const [pick] = sent('LibraryRelinkPick');
    expect(pick.data).toMatchObject({ mediaId: 'id-gone.mp4' });
    expect(screen.queryByTestId('locate-dialog')).toBeNull();
    expect(screen.getByTestId('relink-waiting')).toBeInTheDocument();
    expect(screen.getByText('locate gone.mp4')).toBeDisabled();

    send('LibraryRelinkResult', { requestId: pick.data.requestId, mediaId: 'id-gone.mp4', ok: true });
    expect(screen.getByTestId('relink-notice')).toHaveTextContent('libraryRelinkDone');
    expect(screen.getByText('locate gone.mp4')).not.toBeDisabled();
    fireEvent.click(screen.getByText('libraryRelinkDismiss'));
    expect(screen.queryByTestId('relink-notice')).toBeNull();
  });

  it('says why a different file was not linked, in a way the user can act on', () => {
    openMissing(library);
    fireEvent.click(screen.getByText('locate gone.mp4'));
    send('LibraryRelinkResult', { requestId: sent('LibraryRelinkPick')[0].data.requestId, mediaId: 'id-gone.mp4', ok: false, code: 'DifferentContent' });
    expect(screen.getByRole('alert')).toHaveTextContent('libraryRelinkError_DifferentContent');
    // and it can be tried again with another file
    fireEvent.click(screen.getByText('locate gone.mp4'));
    expect(sent('LibraryRelinkPick')).toHaveLength(2);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('says nothing when the user closes the dialog', () => {
    openMissing(library);
    fireEvent.click(screen.getByText('locate gone.mp4'));
    send('LibraryRelinkResult', { requestId: sent('LibraryRelinkPick')[0].data.requestId, mediaId: 'id-gone.mp4', ok: false, code: 'PickCancelled' });
    expect(screen.queryByTestId('relink-notice')).toBeNull();
    expect(screen.queryByTestId('relink-waiting')).toBeNull();
    expect(screen.getByText('locate gone.mp4')).not.toBeDisabled();
  });
});

describe('"Locate..." with a typed path', () => {
  const library = { picker: false, pathField: true, dragPaths: false, watcher: true, relink: true };
  const open = () => {
    openMissing(library);
    fireEvent.click(screen.getByText('locate gone.mp4'));
  };
  const type = (text: string) => fireEvent.change(screen.getByLabelText('libraryRelinkPathLabel'), { target: { value: text } });

  it('opens a field, sends nothing until a path is typed and sent, and sends it for that video', () => {
    open();
    expect(screen.getByTestId('locate-dialog')).toBeInTheDocument();
    expect(sent('LibraryRelink')).toHaveLength(0);
    expect(sent('LibraryRelinkPick')).toHaveLength(0);
    expect(screen.getByText('libraryRelinkSubmit')).toBeDisabled();
    type('  /home/me/clips/gone.mp4 ');
    fireEvent.click(screen.getByText('libraryRelinkSubmit'));
    const [message] = sent('LibraryRelink');
    expect(message.data).toMatchObject({ mediaId: 'id-gone.mp4', path: '/home/me/clips/gone.mp4' });
    expect(screen.getByText('libraryRelinkWorking')).toBeInTheDocument();
    expect(screen.getByText('libraryRelinkSubmit')).toBeDisabled();
  });

  it('keeps the field and what was typed when the file is turned down, and shows the reason', () => {
    open();
    type('/other/file.mp4');
    fireEvent.click(screen.getByText('libraryRelinkSubmit'));
    send('LibraryRelinkResult', { requestId: sent('LibraryRelink')[0].data.requestId, mediaId: 'id-gone.mp4', ok: false, code: 'DifferentContent' });
    expect(screen.getByRole('alert')).toHaveTextContent('libraryRelinkError_DifferentContent');
    expect(screen.getByLabelText('libraryRelinkPathLabel')).toHaveValue('/other/file.mp4');

    type('/right/file.mp4');
    fireEvent.click(screen.getByText('libraryRelinkSubmit'));
    expect(sent('LibraryRelink')).toHaveLength(2);
    send('LibraryRelinkResult', { requestId: sent('LibraryRelink')[1].data.requestId, mediaId: 'id-gone.mp4', ok: true });
    expect(screen.queryByTestId('locate-dialog')).toBeNull();
    expect(screen.getByTestId('relink-notice')).toHaveTextContent('libraryRelinkDone');
  });

  it.each(['AlreadyInLibrary', 'RootOffline', 'NotAbsolute', 'Link', 'InsideLibrary', 'NotFound', 'Busy', 'SourceChanged', 'SomethingNew'])('says %s in its own words', (code) => {
    open();
    type('/x/y.mp4');
    fireEvent.click(screen.getByText('libraryRelinkSubmit'));
    send('LibraryRelinkResult', { requestId: sent('LibraryRelink')[0].data.requestId, mediaId: 'id-gone.mp4', ok: false, code });
    const key = code === 'SomethingNew' ? 'libraryRelinkError_other' : `libraryRelinkError_${code}`;
    expect(screen.getByRole('alert')).toHaveTextContent(key);
  });

  it('is closed with Cancel (nothing was sent) but not while the host is checking the file', () => {
    open();
    fireEvent.click(screen.getByText('libraryRelinkCancel'));
    expect(screen.queryByTestId('locate-dialog')).toBeNull();
    expect(posted.filter((p) => p.message.startsWith('LibraryRelink'))).toHaveLength(0);

    fireEvent.click(screen.getByText('locate gone.mp4'));
    type('/x/y.mp4');
    fireEvent.submit(screen.getByTestId('locate-dialog'));
    expect(screen.getByText('libraryRelinkCancel')).toBeDisabled();
    expect(sent('LibraryRelink')).toHaveLength(1);
  });

  it('starts empty for the next video', () => {
    open();
    type('/x/y.mp4');
    fireEvent.click(screen.getByText('libraryRelinkSubmit'));
    send('LibraryRelinkResult', { requestId: sent('LibraryRelink')[0].data.requestId, mediaId: 'id-gone.mp4', ok: true });
    fireEvent.click(screen.getByText('locate gone.mp4'));
    expect(screen.getByLabelText('libraryRelinkPathLabel')).toHaveValue('');
  });
});

describe('"Locate..." is offered only where the host says it answers it', () => {
  it('is not offered before the host has said what it can do, or when it does not say relink', () => {
    render(<VideosPage videoType='Clips' gameList={['G']} game='All Games' sortBy='Latest' videos={[video('a.mp4')]} size={0} scrollPos={0} setScrollPos={() => {}} />);
    fireEvent.click(screen.getByLabelText(/libraryMissingOnly/));
    answer(lastQuery().requestId, [item('gone.mp4')]);
    expect(screen.queryByText('locate gone.mp4')).toBeNull();
    capabilities({ picker: true, pathField: true, dragPaths: false, watcher: true });
    expect(screen.queryByText('locate gone.mp4')).toBeNull();
    capabilities({ picker: true, pathField: true, dragPaths: false, watcher: true, relink: true });
    expect(screen.getByText('locate gone.mp4')).toBeInTheDocument();
  });
});
