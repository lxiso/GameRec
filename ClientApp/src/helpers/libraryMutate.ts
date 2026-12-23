import { useCallback, useEffect, useRef, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';
import { selectionKey, videoKey } from './library';

// what the host (Classes/Library/LibraryService.Mutations.cs) answers to a LibraryMutate
export interface MutateResult {
  requestId: string;
  op: string;
  ok: number;
  skipped: { id: string; reason: string }[];
  failed: { id: string; code: string; message?: string }[];
  refused?: string | null;
  cancelled?: boolean;
  albumId?: string | null;
  undoAvailable?: boolean;
}

export interface MutateArgs {
  tag?: string;
  tags?: string[];
  albumId?: string;
  albumName?: string;
  game?: string;
  title?: string;
  kind?: string;
}

export interface MutateSummary {
  ok: number;
  skipped: number;
  failed: number;
  refused: string | null;
  // what can be tried again: only what failed
  retryIds: string[];
}

export function summarize(result: MutateResult): MutateSummary {
  return {
    ok: result.ok,
    skipped: result.skipped?.length ?? 0,
    failed: result.failed?.length ?? 0,
    refused: result.refused ?? null,
    retryIds: (result.failed ?? []).map((f) => f.id),
  };
}

// the ids of the selected videos, in the order of the list, for the ones the library knows by id. A video that has no id yet (the list of an old build, a file the library has not seen) is left out, and counted so that the interface can say so
export function idsOf(selectedKeys: ReadonlySet<string>, videos: { game: string; fileName: string; id?: string }[]): { ids: string[]; unknown: number } {
  const ids: string[] = [];
  let unknown = 0;
  for (const video of videos) {
    if (!selectedKeys.has(selectionKey(video))) continue;
    if (video.id) ids.push(video.id);
    else unknown++;
  }
  return { ids, unknown };
}

// the "game/file" names of the selected videos that have no id: what the messages that are still by path take
export function pathsOf(selectedKeys: ReadonlySet<string>, videos: { game: string; fileName: string; id?: string }[]): string[] {
  return videos.filter((v) => !v.id && selectedKeys.has(selectionKey(v))).map(videoKey);
}

export interface Mutations {
  result: MutateResult | null;
  busy: boolean;
  progress: { done: number; total: number } | null;
  mutate: (op: string, ids: string[], args?: MutateArgs) => void;
  undo: () => void;
  retryFailed: () => void;
  dismiss: () => void;
}

// sends the batch operations of the library and keeps the answer of the last one. Only the answer to the latest request counts
export function useLibraryMutations(): Mutations {
  const [result, setResult] = useState<MutateResult | null>(null);
  const [busy, setBusy] = useState(false);
  const [progress, setProgress] = useState<{ done: number; total: number } | null>(null);
  const latest = useRef('');
  const counter = useRef(0);
  const last = useRef<{ op: string; args?: MutateArgs } | null>(null);

  useEffect(() => {
    const handler = (event: Event) => {
      const data = (event as Webview2Event).data;
      if (data?.message !== 'LibraryMutateResult' && data?.message !== 'LibraryProgress') return;
      let body: any;
      try {
        body = JSON.parse(data.data);
      } catch (e) {
        console.error('bad library message', e);
        return;
      }
      if (body.requestId !== latest.current) return;
      if (data.message === 'LibraryProgress') {
        setProgress({ done: body.done, total: body.total });
        return;
      }
      setResult(body as MutateResult);
      setBusy(false);
      setProgress(null);
    };
    addEventListener('message', handler);
    return () => removeEventListener('message', handler);
  }, []);

  const send = useCallback((op: string, ids: string[], args?: MutateArgs) => {
    const requestId = `m${++counter.current}`;
    latest.current = requestId;
    last.current = { op, args };
    setBusy(true);
    setResult(null);
    postMessage('LibraryMutate', { requestId, op, target: { ids }, args });
  }, []);

  const undo = useCallback(() => send('undo', []), [send]);

  const retryFailed = useCallback(() => {
    if (!result || !last.current) return;
    const failed = result.failed.map((f) => f.id);
    if (failed.length > 0) send(last.current.op, failed, last.current.args);
  }, [result, send]);

  return { result, busy, progress, mutate: send, undo, retryFailed, dismiss: () => setResult(null) };
}
