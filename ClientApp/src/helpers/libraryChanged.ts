import { useEffect, useRef, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';
import { isNewRevision } from './library';

// the host says the items of the library changed (a folder it watches brought something in, a file went missing, a folder went
// away or came back): the lists the interface holds are out of date
export const LIBRARY_CHANGED_DEBOUNCE_MS = 250;

export function parseLibraryChanged(event: Event): number | null {
  const data = (event as Webview2Event).data;
  if (data?.message !== 'LibraryChanged') return null;
  try {
    const body = JSON.parse(data.data);
    return typeof body?.revision === 'number' ? body.revision : null;
  } catch (e) {
    console.error('bad library change', e);
    return null;
  }
}

// Listens for LibraryChanged wherever the user is (the lists live in the application, not in a page) and asks for the lists again,
// in the game and order the user has chosen. A burst of notices is one request, sent after it calms down, and a notice of a
// revision already seen (a repeated one, or an old one that arrived late) asks for nothing. Returns the last revision heard, which
// the open list uses to ask the library again (the query is not the lists the application pushes)
export function useLibraryChanged(listing: { game: string; sortBy: string }): number {
  const [revision, setRevision] = useState(0);
  const listingRef = useRef(listing);
  listingRef.current = listing;
  const seen = useRef(0);

  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | null = null;
    const handler = (event: Event) => {
      const next = parseLibraryChanged(event);
      if (next === null || !isNewRevision(seen.current, next)) return;
      seen.current = next;
      // trailing: the last notice of a burst is the one that counts
      if (timer) clearTimeout(timer);
      timer = setTimeout(() => {
        timer = null;
        setRevision(seen.current);
        postMessage('RetrieveVideos', { game: listingRef.current.game, sortBy: listingRef.current.sortBy });
      }, LIBRARY_CHANGED_DEBOUNCE_MS);
    };
    addEventListener('message', handler);
    return () => {
      removeEventListener('message', handler);
      if (timer) clearTimeout(timer);
    };
  }, []);

  return revision;
}
