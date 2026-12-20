import { postMessage } from './messenger';

// The lists of the application come from RetrieveVideos, asked from several places (the filters, the probes, a change in the
// library) and answered in any order. Each request carries a number and the host repeats it in its answer: only the answer to
// the latest request is taken. An answer with no number is a list the host pushed by itself and is always taken.
// One number is kept (the last), so nothing grows.
const PREFIX = 'rv';
let counter = 0;
let latest = '';

export function requestVideos(listing: { game: string; sortBy: string }): string {
  const requestId = `${PREFIX}${++counter}`;
  latest = requestId;
  postMessage('RetrieveVideos', { game: listing.game, sortBy: listing.sortBy, requestId });
  return requestId;
}

export function acceptVideos(requestId: unknown): boolean {
  if (requestId === undefined || requestId === null) return true;
  return requestId === latest;
}

// for the tests: the next request starts over
export function resetRequestedVideos() {
  counter = 0;
  latest = '';
}
