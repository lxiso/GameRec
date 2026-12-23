import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import enFile from '../internationalization/locales/en.json';
import ptFile from '../internationalization/locales/pt.json';

const en = enFile.translation as Record<string, string>;
const pt = ptFile.translation as Record<string, string>;

const posted: { message: string; data: any }[] = [];
const listeners: ((e: Event) => void)[] = [];
vi.mock('../helpers/messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data: JSON.parse(JSON.stringify(data ?? null)) }),
  addEventListener: (_: string, handler: (e: Event) => void) => listeners.push(handler),
  removeEventListener: (_: string, handler: (e: Event) => void) => {
    const i = listeners.indexOf(handler);
    if (i >= 0) listeners.splice(i, 1);
  },
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string, opts?: any) => (opts ? `${key} ${JSON.stringify(opts)}` : key), i18n: { language: 'en', exists: (key: string) => key in en } }),
}));

import StoragePanel from './StoragePanel';
import { REQUEST_TIMEOUT_MS } from '../helpers/libraryRoots';
import { LIBRARY_CHANGED_DEBOUNCE_MS } from '../helpers/libraryChanged';

const tell = (message: string, body: any) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });

const overview = (over: any = {}) => ({
  roots: [{ id: 'main', kind: 'Library', state: 'Online', path: 'D:/Plays', items: 3, bytes: 3000, bytesByKind: {}, known: true, volumeFree: 10, volumeTotal: 100 }],
  trash: { items: 1, bytes: 500 },
  protected: { items: 1, bytes: 100 },
  offline: { items: 0, bytes: 0 },
  missing: { items: 0, bytes: 0 },
  lowDisk: false,
  freeAfterEmptyingTrash: 510,
  ...over,
});
const trash = { items: [{ trashId: 't_00000001', mediaId: 'm1', name: 'a-ses.mp4', game: 'G', trashedUtc: '2026-12-01T10:00:00Z', size: 500, reason: 'user', state: 'intrash' }], bytes: 500, spaceNotFreed: true };
const info = (over: any = {}) => ({ overview: overview(over), trash });

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
});
afterEach(() => {
  vi.useRealTimers();
});

describe('the storage panel', () => {
  it('asks the host for the space and the trash when it is shown', () => {
    render(<StoragePanel />);
    expect(posted.some((p) => p.message === 'LibraryStorage')).toBe(true);
  });

  it('says that the trash frees no space, and warns when the disk is low', () => {
    render(<StoragePanel />);
    tell('LibraryStorageInfo', info({ lowDisk: true }));
    expect(screen.getByText('storageTrashNote')).toBeInTheDocument();
    expect(screen.getByRole('alert')).toBeInTheDocument();
  });

  it('shows no warning when the disk is fine', () => {
    render(<StoragePanel />);
    tell('LibraryStorageInfo', info());
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('restores and purges by trash id', () => {
    render(<StoragePanel />);
    tell('LibraryStorageInfo', info());
    fireEvent.click(screen.getByText('storageRestore'));
    expect(posted.filter((p) => p.message === 'LibraryMutate').at(-1)!.data).toMatchObject({ op: 'restore', target: { ids: ['t_00000001'] } });
    tell('LibraryMutateResult', { requestId: posted.filter((p) => p.message === 'LibraryMutate').at(-1)!.data.requestId, op: 'restore', ok: 1, skipped: [], failed: [] });
    // deleting for good asks first: the click on the row sends nothing
    const before = posted.filter((p) => p.message === 'LibraryMutate').length;
    fireEvent.click(screen.getByText('storageDeleteForGood'));
    expect(posted.filter((p) => p.message === 'LibraryMutate').length).toBe(before);
    expect(screen.getByRole('alertdialog')).toBeInTheDocument();
    fireEvent.click(within(screen.getByRole('alertdialog')).getByText('storageEmptyYes'));
    expect(posted.filter((p) => p.message === 'LibraryMutate').at(-1)!.data).toMatchObject({ op: 'purge', target: { ids: ['t_00000001'] } });
  });

  it('sends no purge when the answer to the question is no', () => {
    render(<StoragePanel />);
    tell('LibraryStorageInfo', info());
    fireEvent.click(screen.getByText('storageDeleteForGood'));
    fireEvent.click(within(screen.getByRole('alertdialog')).getByText('storageEmptyNo'));
    expect(screen.queryByRole('alertdialog')).toBeNull();
    expect(screen.getByText('storageDeleteForGood')).toBeInTheDocument();
    expect(posted.some((p) => p.message === 'LibraryMutate')).toBe(false);
  });

  it('low disk: shows the preview of the cleanup, and empties the trash only after the question', () => {
    render(<StoragePanel />);
    tell('LibraryStorageInfo', info({ lowDisk: true }));
    const alert = screen.getByRole('alert');
    // this page is the storage settings: no button that leads to itself
    expect(within(alert).queryByText('storageLowDiskSettings')).toBeNull();
    fireEvent.click(within(alert).getByText('storageLowDiskPreview'));
    expect(posted.some((p) => p.message === 'LibraryRetentionPreview')).toBe(true);
    expect(posted.some((p) => p.message === 'LibraryRetentionRun')).toBe(false);

    fireEvent.click(within(alert).getByText(/storageLowDiskEmpty/));
    expect(posted.some((p) => p.message === 'LibraryMutate')).toBe(false);
    fireEvent.click(within(alert).getByText('storageEmptyNo'));
    expect(posted.some((p) => p.message === 'LibraryMutate')).toBe(false);
    fireEvent.click(within(alert).getByText(/storageLowDiskEmpty/));
    fireEvent.click(within(alert).getByText('storageEmptyYes'));
    expect(posted.filter((p) => p.message === 'LibraryMutate').at(-1)!.data).toMatchObject({ op: 'emptyTrash' });
  });

  it('low disk with an empty trash offers no empty-the-trash button', () => {
    render(<StoragePanel />);
    tell('LibraryStorageInfo', { overview: overview({ lowDisk: true, trash: { items: 0, bytes: 0 } }), trash: { items: [], bytes: 0, spaceNotFreed: false } });
    expect(within(screen.getByRole('alert')).queryByText(/storageLowDiskEmpty/)).toBeNull();
  });

  it('asks before emptying the trash and sends nothing if the answer is no', () => {
    render(<StoragePanel />);
    tell('LibraryStorageInfo', info());
    fireEvent.click(screen.getByText(/storageEmptyTrash/));
    expect(posted.some((p) => p.message === 'LibraryMutate')).toBe(false);
    fireEvent.click(screen.getByText('storageEmptyNo'));
    expect(posted.some((p) => p.message === 'LibraryMutate')).toBe(false);
    fireEvent.click(screen.getByText(/storageEmptyTrash/));
    fireEvent.click(screen.getByText('storageEmptyYes'));
    expect(posted.filter((p) => p.message === 'LibraryMutate').at(-1)!.data).toMatchObject({ op: 'emptyTrash' });
  });

  it('shows the preview first and runs the cleanup only when asked', () => {
    render(<StoragePanel />);
    tell('LibraryStorageInfo', info());
    fireEvent.click(screen.getByText('storagePreviewButton'));
    expect(posted.some((p) => p.message === 'LibraryRetentionPreview')).toBe(true);
    expect(posted.some((p) => p.message === 'LibraryRetentionRun')).toBe(false);
    tell('LibraryRetentionPreviewResult', {
      items: [{ id: 'x', name: 'old-ses.mp4', game: 'G', size: 1000, capturedAtUtc: '2026-01-01T00:00:00Z', action: 'Trash', reason: 'age' }],
      trashPurges: 0, bytesToMove: 1000, bytesFreedNow: 0, shortfallBytes: 0, pressure: false, protected: { Favorite: 2 },
    });
    expect(screen.getByText(/old-ses.mp4/)).toBeInTheDocument();
    expect(screen.getByText(/Favorite 2/)).toBeInTheDocument();
    fireEvent.click(screen.getByText('storageRunNow'));
    expect(posted.some((p) => p.message === 'LibraryRetentionRun')).toBe(true);
    tell('LibraryRetentionRunResult', { trashed: 1, deleted: 0, purged: 0, bytesMoved: 1000, bytesFreed: 0, skipped: [], failed: [] });
    expect(screen.getByText(/storageRunResult/)).toBeInTheDocument();
  });

  it('says so when there is nothing to clean', () => {
    render(<StoragePanel />);
    tell('LibraryStorageInfo', info());
    fireEvent.click(screen.getByText('storagePreviewButton'));
    tell('LibraryRetentionPreviewResult', { items: [], trashPurges: 0, bytesToMove: 0, bytesFreedNow: 0, shortfallBytes: 0, pressure: false, protected: {} });
    expect(screen.getByText('storagePreviewNothing')).toBeInTheDocument();
    expect(screen.queryByText('storageRunNow')).toBeNull();
  });

  describe('offline and missing, by root', () => {
    const count = (name: string) => posted.filter((p) => p.message === name).length;
    const none = { items: 0, bytes: 0 };
    const rootsOf = [
      { id: 'main', kind: 'Library', state: 'Online', path: 'D:/Plays', items: 3, bytes: 3000, bytesByKind: {}, known: true, volumeFree: 10, volumeTotal: 100, offline: none, missing: { items: 1, bytes: 40 } },
      { id: 'w1', kind: 'External', state: 'Offline', path: 'E:/Watched', items: 0, bytes: 0, bytesByKind: {}, known: false, volumeFree: 0, volumeTotal: 0, offline: { items: 4, bytes: 4000 }, missing: none },
      { id: 'ref1', kind: 'External', state: 'Offline', path: 'F:/Imported', items: 0, bytes: 0, bytesByKind: {}, known: false, volumeFree: 0, volumeTotal: 0, offline: { items: 2, bytes: 200 }, missing: none },
    ];
    const watchedRoot = (id: string, kind: string, state: string, over: any = {}) => ({
      id, kind, state, enabled: true, recursive: true, gameFrom: 'parentFolder', stableSeconds: 5, items: 1, missing: 0, path: id === 'w1' ? 'E:/Watched' : 'F:/Imported', ...over,
    });
    const rootsState = (roots: any[], over: any = {}) => ({
      running: true, functional: true, paused: false, intervalMinutes: 5, waiting: 0, ready: 0, imported: 0, relinked: 0, touched: 0, duplicates: 0, gaveUp: 0, referenceRootsTotal: 1, roots, ...over,
    });
    const open = (state = rootsState([watchedRoot('w1', 'watched', 'offline'), watchedRoot('ref1', 'reference', 'offline')])) => {
      render(<StoragePanel />);
      tell('LibraryStorageInfo', info({ roots: rootsOf, offline: { items: 6, bytes: 4200 }, missing: { items: 1, bytes: 40 } }));
      tell('RootsState', state);
    };
    const lastRescan = () => posted.filter((p) => p.message === 'RootsRescan').at(-1)!;

    it('says what each root holds apart: local space, not reachable now, and missing', () => {
      open();
      const main = screen.getByTestId('storage-root-main');
      expect(main).toHaveTextContent('3 · ');
      expect(main).toHaveTextContent('storageRootMissing {"count":1');
      expect(main).not.toHaveTextContent('storageRootOffline');
      const w1 = screen.getByTestId('storage-root-w1');
      expect(w1).toHaveTextContent('storageOffline');
      expect(w1).toHaveTextContent('storageRootOffline {"count":4');
      expect(w1).not.toHaveTextContent('storageRootMissing');
      // the totals say it is not space on this computer: one line for both, the same items the roots add up to
      expect(screen.getByTestId('storage-unavailable-totals')).toHaveTextContent('"offline":6');
      expect(screen.getByTestId('storage-unavailable-totals')).toHaveTextContent('"missing":1');
    });

    it('a host that says nothing of offline and missing per root still shows the list', () => {
      render(<StoragePanel />);
      tell('LibraryStorageInfo', info());
      expect(screen.getByTestId('storage-root-main')).not.toHaveTextContent('storageRootOffline');
      expect(screen.queryByTestId('storage-unavailable-totals')).toBeNull();
    });

    it('offers "try again" only for an offline root that the watched list does not show, and asks with the existing message', () => {
      open();
      // the watched folder has its button in the list of watched folders: not repeated here
      expect(within(screen.getByTestId('storage-root-w1')).queryByRole('button')).toBeNull();
      expect(screen.getByTestId('storage-root-w1')).toHaveTextContent('storageRetryWatched');
      // the Library root is not a folder the monitoring knows
      expect(within(screen.getByTestId('storage-root-main')).queryByRole('button')).toBeNull();
      fireEvent.click(within(screen.getByTestId('storage-root-ref1')).getByRole('button'));
      expect(lastRescan().data).toEqual({ id: 'ref1', requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/) });
      expect(count('RootsRescan')).toBe(1);
    });

    it('no retry button on an online root', () => {
      render(<StoragePanel />);
      tell('LibraryStorageInfo', info({ roots: [{ ...rootsOf[2], state: 'Online', items: 2, offline: none }] }));
      tell('RootsState', rootsState([watchedRoot('ref1', 'reference', 'online')]));
      expect(within(screen.getByTestId('storage-root-ref1')).queryByRole('button')).toBeNull();
    });

    it('the answer settles the request: queued while the host says so, and a refusal is told', () => {
      open();
      const retry = () => within(screen.getByTestId('storage-root-ref1')).getByRole('button');
      fireEvent.click(retry());
      expect(retry()).toBeDisabled();
      const id = lastRescan().data.requestId;
      tell('RootsState', rootsState([watchedRoot('w1', 'watched', 'offline'), watchedRoot('ref1', 'reference', 'offline', { scanQueued: true })], { request: { op: 'rescan', ok: true, id: 'ref1', requestId: id } }));
      expect(screen.getByText('rootsRescanQueued')).toBeInTheDocument();
      expect(screen.getByTestId('storage-root-ref1')).toHaveTextContent('rootsScanQueued');
      expect(retry()).toBeDisabled();
      fireEvent.click(screen.getByText('libraryDismiss'));
      // the scan ran and the folder is still not there: the host says why, in the row
      tell('RootsState', rootsState([watchedRoot('w1', 'watched', 'offline'), watchedRoot('ref1', 'reference', 'offline', { lastError: 'not found' })]));
      expect(screen.getByTestId('storage-root-ref1')).toHaveTextContent('rootsLastError {"error":"not found"}');
      expect(retry()).not.toBeDisabled();
      fireEvent.click(retry());
      tell('RootsState', rootsState([watchedRoot('ref1', 'reference', 'offline')], { request: { op: 'rescan', ok: false, id: 'ref1', code: 'UnknownRoot', requestId: lastRescan().data.requestId } }));
      expect(screen.getByRole('alert')).toHaveTextContent('rootsScanRefusedUnknownRoot');
    });

    it('a notice that turns the request down is told, and the button is free again', () => {
      open();
      fireEvent.click(within(screen.getByTestId('storage-root-ref1')).getByRole('button'));
      tell('RootsNotice', { code: 'NotRunning', requestId: lastRescan().data.requestId });
      expect(screen.getByRole('alert')).toHaveTextContent('rootsScanRefusedNotRunning');
      expect(within(screen.getByTestId('storage-root-ref1')).getByRole('button')).not.toBeDisabled();
    });

    it('no answer: after the time-out it says so, and the request can be made again', () => {
      vi.useFakeTimers();
      open();
      fireEvent.click(within(screen.getByTestId('storage-root-ref1')).getByRole('button'));
      expect(within(screen.getByTestId('storage-root-ref1')).getByRole('button')).toBeDisabled();
      act(() => {
        vi.advanceTimersByTime(REQUEST_TIMEOUT_MS + 1);
      });
      expect(screen.getByRole('alert')).toHaveTextContent('rootsScanRefusedNoAnswer');
      fireEvent.click(within(screen.getByTestId('storage-root-ref1')).getByRole('button'));
      expect(count('RootsRescan')).toBe(2);
    });

    it('asks for the space again when the monitoring pushes a root that went offline or came back', () => {
      render(<StoragePanel />);
      tell('LibraryStorageInfo', info({ roots: rootsOf }));
      tell('RootsState', rootsState([watchedRoot('w1', 'watched', 'online')]));
      const before = count('LibraryStorage');
      // the same states again (a push with a new request, a scan counter): nothing to ask
      tell('RootsState', rootsState([watchedRoot('w1', 'watched', 'online', { scans: 2 })]));
      expect(count('LibraryStorage')).toBe(before);
      tell('RootsState', rootsState([watchedRoot('w1', 'watched', 'offline')]));
      expect(count('LibraryStorage')).toBe(before + 1);
      tell('RootsState', rootsState([watchedRoot('w1', 'watched', 'scanning')]));
      expect(count('LibraryStorage')).toBe(before + 2);
    });

    it('asks for the space again, once, when the host says the items changed', () => {
      vi.useFakeTimers();
      render(<StoragePanel />);
      tell('LibraryStorageInfo', info());
      const before = count('LibraryStorage');
      tell('LibraryChanged', { revision: 4 });
      tell('LibraryChanged', { revision: 5 });
      tell('LibraryChanged', 'not a change');
      expect(count('LibraryStorage')).toBe(before);
      act(() => {
        vi.advanceTimersByTime(LIBRARY_CHANGED_DEBOUNCE_MS + 1);
      });
      expect(count('LibraryStorage')).toBe(before + 1);
    });

    it('every text of this part is in both languages, and the retry says the same in both panels', () => {
      for (const key of ['storageRootOffline', 'storageRootMissing', 'storageUnavailableTotals', 'storageRetry', 'storageRetryAria', 'storageRetryWatched', 'rootsRetry', 'rootsRetryAria']) {
        expect(en[key], key).toBeTruthy();
        expect(pt[key], key).toBeTruthy();
      }
      expect(pt.storageRetry).toBe('Tentar de novo');
      expect(pt.rootsRetry).toBe(pt.storageRetry);
      expect(en.rootsRetry).toBe(en.storageRetry);
    });
  });
});
