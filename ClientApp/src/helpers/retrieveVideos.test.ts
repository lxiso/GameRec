import { beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
vi.mock('./messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data }),
  addEventListener: () => {},
  removeEventListener: () => {},
}));

import { acceptVideos, requestVideos, resetRequestedVideos } from './retrieveVideos';

beforeEach(() => {
  posted.length = 0;
  resetRequestedVideos();
});

describe('the requests for the lists', () => {
  it('numbers each request and sends the game and the order with it', () => {
    const a = requestVideos({ game: 'G', sortBy: 'Latest' });
    const b = requestVideos({ game: 'H', sortBy: 'Oldest' });
    expect(a).not.toBe(b);
    expect(posted).toEqual([
      { message: 'RetrieveVideos', data: { game: 'G', sortBy: 'Latest', requestId: a } },
      { message: 'RetrieveVideos', data: { game: 'H', sortBy: 'Oldest', requestId: b } },
    ]);
  });

  it('takes only the answer to the latest request, whatever the order they come in', () => {
    const a = requestVideos({ game: 'G', sortBy: 'Latest' });
    const b = requestVideos({ game: 'G', sortBy: 'Latest' });
    expect(acceptVideos(a)).toBe(false);
    expect(acceptVideos(b)).toBe(true);
    const c = requestVideos({ game: 'G', sortBy: 'Largest' });
    expect(acceptVideos(b)).toBe(false);
    expect(acceptVideos(c)).toBe(true);
  });

  it('always takes what the host pushed by itself (no id), and refuses an id nobody asked for', () => {
    requestVideos({ game: 'G', sortBy: 'Latest' });
    expect(acceptVideos(undefined)).toBe(true);
    expect(acceptVideos(null)).toBe(true);
    expect(acceptVideos('rv999')).toBe(false);
    expect(acceptVideos(7)).toBe(false);
  });

  it('takes anything before the first request was made', () => {
    expect(acceptVideos(undefined)).toBe(true);
  });
});
