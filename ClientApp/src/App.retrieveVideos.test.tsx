import { act, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
const listeners: ((e: Event) => void)[] = [];
vi.mock('./helpers/messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data: JSON.parse(JSON.stringify(data ?? null)) }),
  addEventListener: (_: string, handler: (e: Event) => void) => listeners.push(handler),
  removeEventListener: (_: string, handler: (e: Event) => void) => {
    const i = listeners.indexOf(handler);
    if (i >= 0) listeners.splice(i, 1);
  },
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string) => key, i18n: { language: 'en' } }),
}));
vi.mock('./internationalization/i18n', () => ({ default: { changeLanguage: () => {} } }));
vi.mock('./logo.svg?react', () => ({ default: () => null }));
vi.mock('./pages/Player', () => ({ default: () => null }));
vi.mock('./pages/Settings', () => ({ default: () => null }));
vi.mock('./components/Modal', () => ({ default: () => null }));
vi.mock('./components/Toast', () => ({ default: () => null }));
vi.mock('./components/ContextMenu', () => ({ default: () => null }));
// the page only shows what the application holds
vi.mock('./pages/VideosPage', () => ({
  default: ({ videoType, game, sortBy, videos }: any) =>
    videoType === 'Sessions' ? (
      <div data-testid='list'>
        {`${game}|${sortBy}|${(videos ?? []).map((v: any) => v.fileName).join(',')}`}
      </div>
    ) : null,
}));

import App from './App';
import { LIBRARY_CHANGED_DEBOUNCE_MS } from './helpers/libraryChanged';
import { resetRequestedVideos } from './helpers/retrieveVideos';

const send = (message: string, body: unknown) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });

const reply = (game: string, sortBy: string, names: string[], requestId?: string, revision?: number) =>
  send('RetrieveVideos', {
    game,
    sortBy,
    games: [game],
    clips: [],
    sessions: names.map((fileName) => ({ game, fileName, size: 1, date: '2026-01-01T00:00:00', metadata: { duration: 1 }, folder: '' })),
    screenshots: [],
    clipsSize: 0,
    sessionsSize: 0,
    corrupted: [],
    ...(requestId === undefined ? {} : { requestId }),
    ...(revision === undefined ? {} : { revision }),
  });

const requests = () => posted.filter((p) => p.message === 'RetrieveVideos').map((p) => p.data);
const shown = () => screen.getByTestId('list').textContent;

async function start() {
  render(<App />);
  // the first request of the application goes out when it initializes
  await act(async () => {
    vi.advanceTimersByTime(1100);
  });
  send('UserSettings', { generalSettings: { language: 'en', theme: 'Light' }, captureSettings: { rateControlCache: [], fileFormatsCache: [] } });
}

beforeEach(() => {
  window.matchMedia = ((query: string) => ({ matches: false, media: query, addEventListener() {}, removeEventListener() {} })) as any;
  posted.length = 0;
  listeners.length = 0;
  resetRequestedVideos();
  document.querySelectorAll('initialized').forEach((e) => e.remove());
  vi.useFakeTimers({ shouldAdvanceTime: true });
});
afterEach(() => vi.useRealTimers());

describe('the lists of the application against answers that arrive late', () => {
  it('numbers every request for the lists, the first one included', async () => {
    await start();
    expect(requests()).toEqual([{ game: 'All Games', sortBy: 'Latest', requestId: expect.stringMatching(/^rv\d+$/) }]);
  });

  it('takes the answer of the first request, and what the host pushes by itself, which has no id', async () => {
    await start();
    reply('All Games', 'Latest', ['first.mkv'], requests()[0].requestId);
    expect(shown()).toBe('All Games|Latest|first.mkv');
    // a clip was recorded: the host pushes the lists
    reply('All Games', 'Latest', ['first.mkv', 'pushed.mkv']);
    expect(shown()).toBe('All Games|Latest|first.mkv,pushed.mkv');
  });

  it('discards the answer to a library change that arrives after the answer to a newer one', async () => {
    await start();
    reply('All Games', 'Latest', ['base.mkv'], requests()[0].requestId);
    send('LibraryChanged', { revision: 1 });
    act(() => {
      vi.advanceTimersByTime(LIBRARY_CHANGED_DEBOUNCE_MS + 10);
    });
    send('LibraryChanged', { revision: 2 });
    act(() => {
      vi.advanceTimersByTime(LIBRARY_CHANGED_DEBOUNCE_MS + 10);
    });
    const [, older, newer] = requests();
    expect(older.requestId).not.toBe(newer.requestId);
    // out of order: the newer first, then the old one
    reply('All Games', 'Latest', ['base.mkv', 'one.mkv', 'two.mkv'], newer.requestId);
    reply('All Games', 'Latest', ['base.mkv', 'one.mkv'], older.requestId);
    expect(shown()).toBe('All Games|Latest|base.mkv,one.mkv,two.mkv');
  });

  it('does not take the old answer while the newer one has not come, either', async () => {
    await start();
    send('LibraryChanged', { revision: 1 });
    act(() => {
      vi.advanceTimersByTime(LIBRARY_CHANGED_DEBOUNCE_MS + 10);
    });
    const [first, second] = requests();
    reply('All Games', 'Latest', ['stale.mkv'], first.requestId);
    expect(shown()).toBe('All Games|Latest|');
    reply('All Games', 'Latest', ['fresh.mkv'], second.requestId);
    expect(shown()).toBe('All Games|Latest|fresh.mkv');
  });

  it('keeps the game and the order the user chose last when the answer for the ones before arrives late', async () => {
    await start();
    // a library change asks in the game and order of now...
    send('LibraryChanged', { revision: 1 });
    act(() => {
      vi.advanceTimersByTime(LIBRARY_CHANGED_DEBOUNCE_MS + 10);
    });
    const changed = requests().at(-1)!;
    // ...then the user chooses another game: the answer for it is the one that counts
    reply('All Games', 'Latest', ['all.mkv'], requests()[0].requestId);
    // what the sort controls do
    const { requestVideos } = await import('./helpers/retrieveVideos');
    requestVideos({ game: 'CS2', sortBy: 'Largest' });
    const chosen = requests().at(-1)!;
    reply('CS2', 'Largest', ['cs2.mkv'], chosen.requestId);
    reply('All Games', 'Latest', ['late.mkv'], changed.requestId);
    expect(shown()).toBe('CS2|Largest|cs2.mkv');
  });

  it('keeps taking an answer without id or revision (a host that does not send them) in the old flows', async () => {
    await start();
    reply('All Games', 'Latest', ['a.mkv']);
    expect(shown()).toBe('All Games|Latest|a.mkv');
    const { requestVideos } = await import('./helpers/retrieveVideos');
    requestVideos({ game: 'All Games', sortBy: 'Oldest' });
    reply('All Games', 'Oldest', ['b.mkv']);
    expect(shown()).toBe('All Games|Oldest|b.mkv');
  });

  it('drops a push read before the answer shown, for the same game and order', async () => {
    await start();
    send('LibraryChanged', { revision: 1 });
    act(() => {
      vi.advanceTimersByTime(LIBRARY_CHANGED_DEBOUNCE_MS + 10);
    });
    const [, changed] = requests();
    // the newer (asked for) answer is shown first, then the push the host read before it
    reply('All Games', 'Latest', ['base.mkv', 'new.mkv'], changed.requestId, 8);
    reply('All Games', 'Latest', ['base.mkv'], undefined, 7);
    expect(shown()).toBe('All Games|Latest|base.mkv,new.mkv');
    // a push read after it is still taken
    reply('All Games', 'Latest', ['base.mkv', 'new.mkv', 'later.mkv'], undefined, 9);
    expect(shown()).toBe('All Games|Latest|base.mkv,new.mkv,later.mkv');
  });

  it('drops the answer to the latest request when a newer push was already shown', async () => {
    await start();
    send('LibraryChanged', { revision: 1 });
    act(() => {
      vi.advanceTimersByTime(LIBRARY_CHANGED_DEBOUNCE_MS + 10);
    });
    const [, latest] = requests();
    // the request built revision 9, but the push of revision 10 arrives first
    reply('All Games', 'Latest', ['base.mkv', 'new.mkv'], undefined, 10);
    reply('All Games', 'Latest', ['base.mkv'], latest.requestId, 9);
    expect(shown()).toBe('All Games|Latest|base.mkv,new.mkv');
  });

  it('drops a push made for the game and order before the ones asked for last', async () => {
    await start();
    reply('All Games', 'Latest', ['all.mkv'], requests()[0].requestId, 1);
    const { requestVideos } = await import('./helpers/retrieveVideos');
    requestVideos({ game: 'CS2', sortBy: 'Largest' });
    const chosen = requests().at(-1)!;
    reply('CS2', 'Largest', ['cs2.mkv'], chosen.requestId, 3);
    // read for the old game, with a number the interface has not seen yet or one without number
    reply('All Games', 'Latest', ['late.mkv'], undefined, 4);
    reply('All Games', 'Latest', ['late.mkv']);
    expect(shown()).toBe('CS2|Largest|cs2.mkv');
    // and while the answer to the new choice has not come, the push for the old one is refused as well
    requestVideos({ game: 'CS2', sortBy: 'Oldest' });
    reply('CS2', 'Largest', ['pushed.mkv'], undefined, 5);
    expect(shown()).toBe('CS2|Largest|cs2.mkv');
  });
});
