import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';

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
  useTranslation: () => ({ t: (key: string, opts?: any) => (opts ? `${key} ${JSON.stringify(opts)}` : key), i18n: { language: 'en' } }),
}));

import StoragePanel from './StoragePanel';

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
});
