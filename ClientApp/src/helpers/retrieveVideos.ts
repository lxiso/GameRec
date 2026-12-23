import { postMessage } from './messenger';

// The lists of the application come from RetrieveVideos, asked from several places (the filters, the probes, a change in the
// library) and answered in any order. Each request carries a number and the host repeats it in its answer: only the answer to
// the latest request is taken. An answer with no number is a list the host pushed by itself; it is taken unless it was made for another
// game or order than the latest one asked for. Any list with a revision lower than what is shown is refused, answer or push.
// Only the last request, the last listing and the highest revision are kept, so nothing grows.
const PREFIX = 'rv';
let counter = 0;
let latest = '';
let latestListing: { game: string; sortBy: string } | null = null;
let shownRevision = 0;

export function requestVideos(listing: { game: string; sortBy: string }): string {
  const requestId = `${PREFIX}${++counter}`;
  latest = requestId;
  latestListing = { game: listing.game, sortBy: listing.sortBy };
  postMessage('RetrieveVideos', { game: listing.game, sortBy: listing.sortBy, requestId });
  return requestId;
}

// `list` is what the host sent. True when it is to be shown (and then it counts as what is shown)
export function acceptVideos(list: { requestId?: unknown; revision?: unknown; game?: unknown; sortBy?: unknown }): boolean {
  const revision = typeof list.revision === 'number' ? list.revision : 0;
  if (list.requestId === undefined || list.requestId === null) {
    // a push: for a game or order that is no longer the one asked for
    if (latestListing && (list.game !== latestListing.game || list.sortBy !== latestListing.sortBy)) return false;
  } else if (list.requestId !== latest) {
    return false;
  }
  // any numbered list (an answer too) read before what is shown is refused; no revision (0) is a host that does not number
  if (revision > 0 && revision < shownRevision) return false;
  if (revision > shownRevision) shownRevision = revision;
  return true;
}

// for the tests: the next request starts over
export function resetRequestedVideos() {
  counter = 0;
  latest = '';
  latestListing = null;
  shownRevision = 0;
}
