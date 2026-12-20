import { useCallback, useEffect, useRef, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';

// "Locate..." for a video of the library that is missing (the host: Classes/Library/RelinkCoordinator.cs). The host checks
// everything again: the path, that it is the same video (by its content), that no other video has it. Nothing here is a
// promise that a file will be linked

// what the host answers (LibraryRelinkResult). `code` is null when it was done
export interface RelinkOutcome {
  mediaId: string | null;
  ok: boolean;
  code?: string | null;
  otherMediaId?: string | null;
  message?: string | null;
}

// the host takes at most this many characters of a path (RelinkCoordinator.MaxPathChars)
export const MAX_PATH_CHARS = 32767;
// a typed path is answered within seconds (the host waits at most for the turn of the folder scan in hand); the dialog of
// the host stays open as long as the user likes
export const PATH_TIMEOUT_MS = 60_000;
export const PICK_TIMEOUT_MS = 10 * 60_000;

// the codes the page has a sentence for (libraryRelinkError_<code>); any other is told with the generic one
export const KNOWN_CODES = [
  'DifferentContent', 'NoFingerprint', 'AlreadyInLibrary', 'NotMissing', 'RootOffline', 'UnknownMedia', 'NotAReference',
  'Busy', 'SourceChanged', 'JournalFailed', 'Empty', 'NotAbsolute', 'InvalidName', 'NotFound', 'NotARegularFile', 'Link',
  'Extension', 'ZeroSize', 'Unreadable', 'BeingWritten', 'BeingRecorded', 'InsideLibrary', 'OverlapsLibrary', 'PathTooLong',
  'TooLarge', 'BadRequest', 'PickFailed', 'PickerUnavailable', 'Unexpected', 'NoAnswer',
];

export function errorKey(code: string | null | undefined): string {
  return code && KNOWN_CODES.includes(code) ? `libraryRelinkError_${code}` : 'libraryRelinkError_other';
}

// unique for the life of the page; the host takes 1 to 64 of A-Z a-z 0-9 _ -
let requestCount = 0;
export function newRequestId(): string {
  requestCount += 1;
  return `l${Date.now().toString(36)}${requestCount.toString(36)}${Math.random().toString(36).slice(2, 8)}`;
}

interface Pending {
  requestId: string;
  mediaId: string;
  timer: ReturnType<typeof setTimeout>;
}

export interface Relink {
  // the video whose path is being typed (no dialog on this machine)
  asking: string | null;
  // the video the host is working on (its dialog is open, or it is checking the file)
  busyId: string | null;
  outcome: RelinkOutcome | null;
  // starts "Locate..." for a video: the dialog of the host when there is one, else the field of the path
  locate: (mediaId: string) => void;
  // sends the typed path
  submit: (path: string) => void;
  cancel: () => void;
  dismiss: () => void;
}

// One at a time. The answer counts only when it is to the request in hand (the one that comes late, after the time-out or
// for a request that is gone, is dropped). `picker`: the host has a dialog that chooses a file
export function useLibraryRelink(picker: boolean): Relink {
  const [asking, setAsking] = useState<string | null>(null);
  const [busyId, setBusyId] = useState<string | null>(null);
  const [outcome, setOutcome] = useState<RelinkOutcome | null>(null);
  const pending = useRef<Pending | null>(null);
  const mounted = useRef(true);

  const clear = useCallback(() => {
    if (pending.current) clearTimeout(pending.current.timer);
    pending.current = null;
    setBusyId(null);
  }, []);

  useEffect(() => {
    mounted.current = true;
    const handler = (event: Event) => {
      const data = (event as Webview2Event).data;
      if (data?.message !== 'LibraryRelinkResult') return;
      let body: RelinkOutcome & { requestId?: string };
      try {
        body = JSON.parse(data.data);
      } catch (e) {
        console.error('bad relink message', e);
        return;
      }
      const current = pending.current;
      // an answer to nothing in hand (late, or a message the host could not tie to a request) is not shown
      if (!current || typeof body?.requestId !== 'string' || body.requestId !== current.requestId) return;
      clear();
      if (body.ok === true) {
        setAsking(null);
        setOutcome({ mediaId: body.mediaId ?? current.mediaId, ok: true });
        return;
      }
      // the user closed the dialog: it is not a failure
      if (body.code === 'PickCancelled') return;
      setOutcome({ mediaId: body.mediaId ?? current.mediaId, ok: false, code: body.code ?? 'Unexpected', otherMediaId: body.otherMediaId, message: body.message });
    };
    addEventListener('message', handler);
    return () => {
      mounted.current = false;
      removeEventListener('message', handler);
      if (pending.current) clearTimeout(pending.current.timer);
      pending.current = null;
    };
  }, [clear]);

  const start = useCallback(
    (message: string, mediaId: string, body: object, timeout: number) => {
      const requestId = newRequestId();
      const timer = setTimeout(() => {
        if (pending.current?.requestId !== requestId) return;
        pending.current = null;
        if (!mounted.current) return;
        setBusyId(null);
        setOutcome({ mediaId, ok: false, code: 'NoAnswer' });
      }, timeout);
      pending.current = { requestId, mediaId, timer };
      setBusyId(mediaId);
      setOutcome(null);
      postMessage(message, { requestId, mediaId, ...body });
    },
    [],
  );

  const locate = useCallback(
    (mediaId: string) => {
      if (pending.current || !mediaId) return;
      setOutcome(null);
      if (picker) start('LibraryRelinkPick', mediaId, {}, PICK_TIMEOUT_MS);
      else setAsking(mediaId);
    },
    [picker, start],
  );

  const submit = useCallback(
    (path: string) => {
      if (pending.current || asking == null) return;
      const typed = path.trim();
      if (typed === '') {
        setOutcome({ mediaId: asking, ok: false, code: 'Empty' });
        return;
      }
      if (typed.length > MAX_PATH_CHARS) {
        setOutcome({ mediaId: asking, ok: false, code: 'PathTooLong' });
        return;
      }
      start('LibraryRelink', asking, { path: typed }, PATH_TIMEOUT_MS);
    },
    [asking, start],
  );

  const cancel = useCallback(() => {
    // the request in hand is not taken back: closing the field while the host checks would hide its answer
    if (pending.current) return;
    setAsking(null);
    setOutcome(null);
  }, []);

  const dismiss = useCallback(() => setOutcome(null), []);

  return { asking, busyId, outcome, locate, submit, cancel, dismiss };
}
