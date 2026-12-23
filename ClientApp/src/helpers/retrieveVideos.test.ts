import { beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
vi.mock('./messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data }),
  addEventListener: () => {},
  removeEventListener: () => {},
}));

import { acceptVideos, requestVideos, resetRequestedVideos } from './retrieveVideos';

const answer = (requestId: unknown) => acceptVideos({ requestId });
const push = (game: string, sortBy: string, revision?: number) => acceptVideos({ game, sortBy, revision });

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
    expect(answer(a)).toBe(false);
    expect(answer(b)).toBe(true);
    const c = requestVideos({ game: 'G', sortBy: 'Largest' });
    expect(answer(b)).toBe(false);
    expect(answer(c)).toBe(true);
  });

  it('takes what the host pushed by itself (no id) for the game and order asked for, and refuses an id nobody asked for', () => {
    requestVideos({ game: 'G', sortBy: 'Latest' });
    expect(push('G', 'Latest')).toBe(true);
    expect(push('G', 'Latest', 5)).toBe(true);
    expect(acceptVideos({ requestId: null, game: 'G', sortBy: 'Latest' })).toBe(true);
    expect(answer('rv999')).toBe(false);
    expect(answer(7)).toBe(false);
  });

  it('takes anything before the first request was made', () => {
    expect(push('Whatever', 'Oldest')).toBe(true);
    expect(acceptVideos({})).toBe(true);
  });

  it('refuses a push read before the list shown, even for the same game and order', () => {
    const a = requestVideos({ game: 'G', sortBy: 'Latest' });
    expect(acceptVideos({ requestId: a, game: 'G', sortBy: 'Latest', revision: 10 })).toBe(true);
    expect(push('G', 'Latest', 9)).toBe(false);
    expect(push('G', 'Latest', 10)).toBe(true);
    expect(push('G', 'Latest', 11)).toBe(true);
    // what the push showed counts: an older one after it is refused
    expect(push('G', 'Latest', 10)).toBe(false);
  });

  it('refuses the answer to the latest request when a newer push was already shown', () => {
    const a = requestVideos({ game: 'G', sortBy: 'Latest' });
    expect(push('G', 'Latest', 10)).toBe(true);
    expect(acceptVideos({ requestId: a, game: 'G', sortBy: 'Latest', revision: 9 })).toBe(false);
    expect(acceptVideos({ requestId: a, game: 'G', sortBy: 'Latest', revision: 10 })).toBe(true);
    // an answer with no revision is still taken
    expect(acceptVideos({ requestId: a, game: 'G', sortBy: 'Latest' })).toBe(true);
  });

  it('refuses a push for a game or an order that is not the one asked for last', () => {
    const a = requestVideos({ game: 'G', sortBy: 'Latest' });
    expect(acceptVideos({ requestId: a, game: 'G', sortBy: 'Latest', revision: 3 })).toBe(true);
    const b = requestVideos({ game: 'H', sortBy: 'Latest' });
    // read for G before the host got the request for H, with a higher number than what is shown
    expect(push('G', 'Latest', 4)).toBe(false);
    expect(push('G', 'Latest')).toBe(false);
    expect(acceptVideos({ requestId: b, game: 'H', sortBy: 'Latest', revision: 5 })).toBe(true);
    const c = requestVideos({ game: 'H', sortBy: 'Largest' });
    expect(push('H', 'Latest', 6)).toBe(false);
    expect(acceptVideos({ requestId: c, game: 'H', sortBy: 'Largest', revision: 7 })).toBe(true);
  });

  it('keeps taking a push without a revision when it is for the game and order asked for (a host that does not number)', () => {
    requestVideos({ game: 'G', sortBy: 'Latest' });
    expect(push('G', 'Latest')).toBe(true);
    expect(push('G', 'Latest')).toBe(true);
  });
});
