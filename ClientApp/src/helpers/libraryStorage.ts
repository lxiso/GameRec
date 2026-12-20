import { useCallback, useEffect, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';

// what the host (Classes/Library/LibraryService.Storage.cs, StorageAndExecution.cs) answers
export interface RootOverview {
  id: string;
  kind: string;
  state: string;
  path?: string | null;
  items: number;
  bytes: number;
  bytesByKind: Record<string, number>;
  // what the root holds that cannot be reached now (its folder is offline) and what is marked missing: counted apart, never in
  // items/bytes, which are the local space (a host that does not say reads as none)
  offline?: CountAndBytes;
  missing?: CountAndBytes;
  known: boolean;
  volumeFree: number;
  volumeTotal: number;
}

export interface CountAndBytes {
  items: number;
  bytes: number;
}

export interface StorageOverview {
  roots: RootOverview[];
  trash: CountAndBytes;
  protected: CountAndBytes;
  offline: CountAndBytes;
  missing: CountAndBytes;
  lowDisk: boolean;
  freeAfterEmptyingTrash: number;
}

export interface TrashRow {
  trashId: string;
  mediaId: string;
  name: string;
  game?: string | null;
  trashedUtc: string;
  size: number;
  reason: string;
  state: string;
}

export interface TrashList {
  items: TrashRow[];
  bytes: number;
  // moving to the trash frees no space: said wherever the trash is shown
  spaceNotFreed: boolean;
}

export interface StorageInfo {
  overview: StorageOverview;
  trash: TrashList;
}

export interface RetentionPreviewRow {
  id: string;
  name: string;
  game?: string | null;
  size: number;
  capturedAtUtc: string;
  action: 'Trash' | 'DeletePermanently';
  reason: string;
}

export interface RetentionPreview {
  items: RetentionPreviewRow[];
  trashPurges: number;
  bytesToMove: number;
  bytesFreedNow: number;
  shortfallBytes: number;
  pressure: boolean;
  protected: Record<string, number>;
}

export interface RetentionRunResult {
  trashed: number;
  deleted: number;
  purged: number;
  bytesMoved: number;
  bytesFreed: number;
  skipped: string[];
  failed: string[];
}

function parse<T>(event: Event, message: string): T | null {
  const data = (event as Webview2Event).data;
  if (data?.message !== message) return null;
  try {
    return JSON.parse(data.data) as T;
  } catch (e) {
    console.error('bad library message', e);
    return null;
  }
}

// the space, the trash and the cleanup, as the storage page and the low-disk warning use them. Nothing is asked of the host
// until `enabled` (the page is shown)
export function useLibraryStorage(enabled = true) {
  const [info, setInfo] = useState<StorageInfo | null>(null);
  const [preview, setPreview] = useState<RetentionPreview | null>(null);
  const [lastRun, setLastRun] = useState<RetentionRunResult | null>(null);
  const [running, setRunning] = useState(false);

  useEffect(() => {
    const handler = (event: Event) => {
      const storage = parse<StorageInfo>(event, 'LibraryStorageInfo');
      if (storage) setInfo(storage);
      const previewed = parse<RetentionPreview>(event, 'LibraryRetentionPreviewResult');
      if (previewed) setPreview(previewed);
      const run = parse<RetentionRunResult>(event, 'LibraryRetentionRunResult');
      if (run) {
        setLastRun(run);
        setRunning(false);
        setPreview(null);
      }
    };
    addEventListener('message', handler);
    return () => removeEventListener('message', handler);
  }, []);

  const refresh = useCallback(() => postMessage('LibraryStorage'), []);
  useEffect(() => {
    if (enabled) refresh();
  }, [enabled, refresh]);

  const requestPreview = useCallback(() => {
    setLastRun(null);
    postMessage('LibraryRetentionPreview');
  }, []);
  const run = useCallback(() => {
    setRunning(true);
    postMessage('LibraryRetentionRun');
  }, []);
  const dismissPreview = useCallback(() => setPreview(null), []);

  return { info, preview, lastRun, running, refresh, requestPreview, run, dismissPreview };
}
