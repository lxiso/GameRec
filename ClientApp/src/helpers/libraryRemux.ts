import { useCallback, useEffect, useRef, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';
import { newRequestId } from './libraryRelink';

// The remux of a video that is missing (the host: Classes/Library/ImportService.Remux.cs). The host looks in the folder of the
// video for a file with the same name and another extension and the same length, and OFFERS it. Nothing is linked until the user
// confirms, and the host checks it all again at that point: what is shown here is a suggestion, not a promise

export interface RemuxCandidate {
  fileName: string;
  size: number;
  durationSec: number;
  originalDurationSec: number;
  deltaSec: number;
  // what the host agreed to: the file as it was seen. It is sent back with the yes, and the host refuses a file that changed
  stamp: string;
  path: string;
  // the watcher already brought this file in as a video of its own: confirming takes that one out of the library (no file is touched)
  newMediaId?: string | null;
}

export interface RemuxSuggestion {
  mediaId: string;
  // true: it can be accepted. false with a candidate: the file was found but cannot be accepted as it is (see code)
  ok: boolean;
  code?: string | null;
  candidate: RemuxCandidate;
}

export interface RemuxOutcome {
  mediaId: string;
  ok: boolean;
  code?: string | null;
}

// the host is asked about one video at a time. After this many, the hook rests for BATCH_PAUSE_MS and goes on with the next ones,
// so every video the page shows is asked about in the end without a long run of probes in a row
export const MAX_ASKED = 20;
export const BATCH_PAUSE_MS = 5_000;
export const SUGGEST_TIMEOUT_MS = 60_000;
export const ACCEPT_TIMEOUT_MS = 60_000;
export const BUSY_RETRY_MS = 2_000;

export const KNOWN_CODES = [
  'NewItemHasUserData', 'SuggestionStale', 'DurationMismatch', 'Ambiguous', 'NotStable', 'Recording', 'NotMissing', 'RootOffline',
  'UnknownMedia', 'NotAReference', 'Busy', 'JournalFailed', 'SourceChanged', 'BeingWritten', 'BeingRecorded', 'Unreadable', 'ProbeTimedOut',
  'ProbeUnavailable', 'NotPlayable', 'AlreadyInLibrary', 'RootMismatch', 'BadRequest', 'RemuxUnavailable', 'Unexpected', 'NoAnswer',
];

export function remuxErrorKey(code: string | null | undefined): string {
  return code && KNOWN_CODES.includes(code) ? `libraryRemuxError_${code}` : 'libraryRemuxError_other';
}

// the answers that say there is something to show to the user, and that it is not a suggestion that can be accepted
const BLOCKED_CODES = ['NewItemHasUserData'];

export function parseSuggestion(body: any, mediaId: string): RemuxSuggestion | null {
  const c = body?.candidate;
  if (!c || typeof c.path !== 'string' || typeof c.stamp !== 'string' || typeof c.fileName !== 'string') return null;
  const ok = body.ok === true;
  // a refusal that is not one of the known blocks is not shown: there is nothing the user can do about it here
  if (!ok && !BLOCKED_CODES.includes(body.code)) return null;
  const number = (value: unknown) => (typeof value === 'number' && isFinite(value) ? value : 0);
  return {
    mediaId,
    ok,
    code: ok ? null : body.code,
    candidate: {
      path: c.path,
      stamp: c.stamp,
      fileName: c.fileName,
      size: number(c.size),
      durationSec: number(c.durationSec),
      originalDurationSec: number(c.originalDurationSec),
      deltaSec: number(c.deltaSec),
      newMediaId: typeof c.newMediaId === 'string' ? c.newMediaId : null,
    },
  };
}

export interface Remux {
  // by the id of the video that is missing
  suggestions: Record<string, RemuxSuggestion>;
  // the video the host is linking now
  accepting: string | null;
  outcome: RemuxOutcome | null;
  // the user's yes. Only this sends it, for the suggestion that is in hand
  accept: (mediaId: string) => void;
  // the user does not want this one (until the page is closed)
  dismiss: (mediaId: string) => void;
  dismissOutcome: () => void;
}

// `ids`: the videos that are missing and kept by reference, as the page shows them. The host is asked about each, one at a time,
// and again when the library changes (`revision`): the file may appear after the video is marked missing, or before
export function useLibraryRemux(ids: string[], revision: number, enabled: boolean): Remux {
  const [suggestions, setSuggestions] = useState<Record<string, RemuxSuggestion>>({});
  const [accepting, setAccepting] = useState<string | null>(null);
  const [outcome, setOutcome] = useState<RemuxOutcome | null>(null);
  const dismissed = useRef<Set<string>>(new Set());
  // the videos the host already answered (or let the time run out) for the current `revision`: a new pass, started by the list of
  // videos changing, does not ask them again
  const asked = useRef<{ revision: number; ids: Set<string> }>({ revision, ids: new Set() });
  const acceptPending = useRef<{ requestId: string; mediaId: string; timer: ReturnType<typeof setTimeout> } | null>(null);
  const suggestionsRef = useRef(suggestions);
  suggestionsRef.current = suggestions;
  const key = ids.join('\n');

  useEffect(() => {
    if (!enabled) {
      // out of the view: what was answered is stale when it comes back
      asked.current = { revision, ids: new Set() };
      return;
    }
    if (asked.current.revision !== revision) asked.current = { revision, ids: new Set() };
    const shown = key === '' ? [] : key.split('\n').filter((id) => !dismissed.current.has(id));
    // what is not missing any more is not shown (what is shown stays while the host is asked again)
    setSuggestions((old) => {
      const kept: Record<string, RemuxSuggestion> = {};
      for (const id of shown) if (old[id]) kept[id] = old[id];
      return Object.keys(kept).length === Object.keys(old).length && Object.keys(kept).every((k) => kept[k] === old[k]) ? old : kept;
    });
    const answeredIds = asked.current.ids;
    const queue = shown.filter((id) => !answeredIds.has(id));
    let inBatch = 0;
    let cancelled = false;
    let current: { requestId: string; mediaId: string; timer: ReturnType<typeof setTimeout> } | null = null;
    let retry: ReturnType<typeof setTimeout> | null = null;

    const next = () => {
      if (cancelled || current) return;
      // the host does one thing at a time: while it links, it is not asked
      if (acceptPending.current) {
        retry = setTimeout(next, BUSY_RETRY_MS);
        return;
      }
      let candidate: string | undefined = queue.shift();
      // the user may have turned it down since the queue was made
      while (candidate && dismissed.current.has(candidate)) candidate = queue.shift();
      const mediaId = candidate;
      if (!mediaId) return;
      if (inBatch >= MAX_ASKED) {
        inBatch = 0;
        queue.unshift(mediaId);
        retry = setTimeout(next, BATCH_PAUSE_MS);
        return;
      }
      inBatch++;
      const requestId = newRequestId();
      const timer = setTimeout(() => {
        if (current?.requestId !== requestId) return;
        current = null;
        answeredIds.add(mediaId);
        next();
      }, SUGGEST_TIMEOUT_MS);
      current = { requestId, mediaId, timer };
      postMessage('LibraryRemuxSuggest', { requestId, mediaId });
    };

    const handler = (event: Event) => {
      const data = (event as Webview2Event).data;
      if (data?.message !== 'LibraryRemuxSuggestion') return;
      let body: any;
      try {
        body = JSON.parse(data.data);
      } catch (e) {
        console.error('bad remux message', e);
        return;
      }
      const answered = current;
      // an answer to nothing in hand (late, or to another request) is not shown
      if (!answered || typeof body?.requestId !== 'string' || body.requestId !== answered.requestId) return;
      clearTimeout(answered.timer);
      current = null;
      if (body.code === 'Busy') {
        // the host was at something else: this one is asked again after a pause
        queue.unshift(answered.mediaId);
        retry = setTimeout(next, BUSY_RETRY_MS);
        return;
      }
      answeredIds.add(answered.mediaId);
      const suggestion = dismissed.current.has(answered.mediaId) ? null : parseSuggestion(body, answered.mediaId);
      setSuggestions((old) => {
        if (suggestion) return { ...old, [answered.mediaId]: suggestion };
        if (!(answered.mediaId in old)) return old;
        const { [answered.mediaId]: _gone, ...rest } = old;
        return rest;
      });
      next();
    };

    addEventListener('message', handler);
    next();
    return () => {
      cancelled = true;
      removeEventListener('message', handler);
      if (current) clearTimeout(current.timer);
      if (retry) clearTimeout(retry);
    };
  }, [key, revision, enabled]);

  useEffect(() => {
    const handler = (event: Event) => {
      const data = (event as Webview2Event).data;
      if (data?.message !== 'LibraryRemuxResult') return;
      let body: any;
      try {
        body = JSON.parse(data.data);
      } catch (e) {
        console.error('bad remux message', e);
        return;
      }
      const pending = acceptPending.current;
      if (!pending || typeof body?.requestId !== 'string' || body.requestId !== pending.requestId) return;
      clearTimeout(pending.timer);
      acceptPending.current = null;
      setAccepting(null);
      if (body.ok === true) {
        // it is linked: it is not missing any more, and what is offered for it is not a suggestion
        setSuggestions((old) => {
          const { [pending.mediaId]: _done, ...rest } = old;
          return rest;
        });
        setOutcome({ mediaId: pending.mediaId, ok: true });
      } else {
        setOutcome({ mediaId: pending.mediaId, ok: false, code: typeof body.code === 'string' ? body.code : 'Unexpected' });
      }
    };
    addEventListener('message', handler);
    return () => {
      removeEventListener('message', handler);
      if (acceptPending.current) clearTimeout(acceptPending.current.timer);
      acceptPending.current = null;
    };
  }, []);

  const accept = useCallback((mediaId: string) => {
    const suggestion = suggestionsRef.current[mediaId];
    // only a suggestion that the host said can be accepted, one at a time
    if (!suggestion || !suggestion.ok || acceptPending.current) return;
    const requestId = newRequestId();
    const timer = setTimeout(() => {
      if (acceptPending.current?.requestId !== requestId) return;
      acceptPending.current = null;
      setAccepting(null);
      setOutcome({ mediaId, ok: false, code: 'NoAnswer' });
    }, ACCEPT_TIMEOUT_MS);
    acceptPending.current = { requestId, mediaId, timer };
    setAccepting(mediaId);
    setOutcome(null);
    postMessage('LibraryRemuxAccept', { requestId, mediaId, path: suggestion.candidate.path, stamp: suggestion.candidate.stamp });
  }, []);

  const dismiss = useCallback((mediaId: string) => {
    dismissed.current.add(mediaId);
    setSuggestions((old) => {
      const { [mediaId]: _gone, ...rest } = old;
      return rest;
    });
  }, []);

  const dismissOutcome = useCallback(() => setOutcome(null), []);

  return { suggestions, accepting, outcome, accept, dismiss, dismissOutcome };
}
