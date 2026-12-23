import React, { useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { formatBytes } from '../helpers/utils';
import { useLibraryMutations } from '../helpers/libraryMutate';
import { useLibraryStorage, RetentionPreview, RootOverview } from '../helpers/libraryStorage';
import { LIBRARY_CHANGED_DEBOUNCE_MS, parseLibraryChanged } from '../helpers/libraryChanged';
import { useWatchedRoots } from '../helpers/libraryRoots';
import { addEventListener, removeEventListener } from '../helpers/messenger';
import { outcomeText, rootName } from './RootsPanel';

// the low-disk warning, on its own so that any page can show it
// each action is shown only where the page that shows the notice can do it: none of them is a button without an effect.
// Emptying the trash deletes for good, so it asks first
export const LowDiskNotice: React.FC<{
  lowDisk: boolean;
  freeAfterEmptyingTrash: number;
  trashBytes: number;
  trashItems?: number;
  busy?: boolean;
  onPreview?: () => void;
  onEmptyTrash?: () => void;
  onOpenSettings?: () => void;
}> = ({ lowDisk, freeAfterEmptyingTrash, trashBytes, trashItems = 0, busy = false, onPreview, onEmptyTrash, onOpenSettings }) => {
  const { t } = useTranslation();
  const [confirming, setConfirming] = useState(false);
  if (!lowDisk) return null;
  const canEmpty = !!onEmptyTrash && trashBytes > 0;
  return (
    <div role='alert' className='p-2 border border-yellow-600 rounded text-sm flex flex-col gap-1'>
      <span>
        {t('storageLowDisk')}
        {trashBytes > 0 && <> {t('storageLowDiskTrash', { size: formatBytes(trashBytes), free: formatBytes(freeAfterEmptyingTrash) })}</>}
      </span>
      <div className='flex flex-row gap-4'>
        {onPreview && (
          <button type='button' className='underline' onClick={onPreview}>
            {t('storageLowDiskPreview')}
          </button>
        )}
        {canEmpty && !confirming && (
          <button type='button' className='underline' disabled={busy} onClick={() => setConfirming(true)}>
            {t('storageLowDiskEmpty', { size: formatBytes(trashBytes) })}
          </button>
        )}
        {onOpenSettings && (
          <button type='button' className='underline' onClick={onOpenSettings}>
            {t('storageLowDiskSettings')}
          </button>
        )}
      </div>
      {canEmpty && confirming && (
        <div role='alertdialog' className='flex flex-row gap-3 items-center'>
          <span>{t('storageEmptyConfirm', { count: trashItems, size: formatBytes(trashBytes) })}</span>
          <button
            type='button'
            className='underline'
            onClick={() => {
              setConfirming(false);
              onEmptyTrash!();
            }}
          >
            {t('storageEmptyYes')}
          </button>
          <button type='button' className='underline' onClick={() => setConfirming(false)}>
            {t('storageEmptyNo')}
          </button>
        </div>
      )}
    </div>
  );
};

export const PreviewList: React.FC<{ preview: RetentionPreview; onRun: () => void; onCancel: () => void; running: boolean }> = ({ preview, onRun, onCancel, running }) => {
  const { t } = useTranslation();
  const nothing = preview.items.length === 0 && preview.trashPurges === 0;
  return (
    <div className='flex flex-col gap-2 border rounded p-2' aria-label={t('storagePreviewTitle')}>
      <span className='font-semibold'>{t('storagePreviewTitle')}</span>
      {nothing ? (
        <span role='status'>{t('storagePreviewNothing')}</span>
      ) : (
        <>
          <ul className='text-sm max-h-48 overflow-y-auto'>
            {preview.items.map((i) => (
              <li key={i.id}>
                {i.game ? `${i.game}/` : ''}
                {i.name} · {formatBytes(i.size)} · {i.action === 'Trash' ? t('storageActionTrash') : t('storageActionDelete')} ({i.reason})
              </li>
            ))}
          </ul>
          {preview.trashPurges > 0 && <span className='text-sm'>{t('storagePreviewPurges', { count: preview.trashPurges })}</span>}
          <span className='text-sm'>{t('storagePreviewMoves', { size: formatBytes(preview.bytesToMove) })}</span>
          <span className='text-sm'>{t('storagePreviewFrees', { size: formatBytes(preview.bytesFreedNow) })}</span>
          {preview.shortfallBytes > 0 && (
            <span role='status' className='text-sm'>
              {t('storagePreviewShortfall', { size: formatBytes(preview.shortfallBytes) })}
            </span>
          )}
        </>
      )}
      {Object.keys(preview.protected).length > 0 && (
        <span className='text-sm text-gray-700 dark:text-gray-400'>
          {t('storageProtected')}: {Object.entries(preview.protected).map(([reason, n]) => `${reason} ${n}`).join(', ')}
        </span>
      )}
      <div className='flex flex-row gap-4'>
        {!nothing && (
          <button type='button' className='underline' disabled={running} onClick={onRun}>
            {t('storageRunNow')}
          </button>
        )}
        <button type='button' className='underline' onClick={onCancel}>
          {t('libraryDismiss')}
        </button>
      </div>
    </div>
  );
};

// one root of the space list. What is local (items, bytes) and what cannot be reached or is missing are three different numbers:
// the last two are never part of the space. "Try again" is the scan request of the watched folders (RootsRescan), here for the
// roots that the list of watched folders does not show (the folders that only hold imported items)
const StorageRoot: React.FC<{
  root: RootOverview;
  retry?: { busy: boolean; queued: boolean; error?: string | null; onRetry: () => void };
  watchedElsewhere: boolean;
}> = ({ root, retry, watchedElsewhere }) => {
  const { t } = useTranslation();
  const offline = root.state === 'Offline';
  const away = root.offline;
  const gone = root.missing;
  const name = rootName({ path: root.path, id: root.id });
  return (
    <li data-testid={`storage-root-${root.id}`}>
      {root.kind === 'External' ? t('storageRootExternal') : t('storageRootLibrary')}
      {root.path ? ` ${root.path}` : ''}: {root.items} · {formatBytes(root.bytes)}
      {root.known && ` · ${t('storageFree', { size: formatBytes(root.volumeFree) })}`}
      {offline && ` · ${t('storageOffline')}`}
      {away && away.items > 0 && ` · ${t('storageRootOffline', { count: away.items, size: formatBytes(away.bytes) })}`}
      {gone && gone.items > 0 && ` · ${t('storageRootMissing', { count: gone.items, size: formatBytes(gone.bytes) })}`}
      {offline && retry && (
        <>
          {' '}
          <button type='button' className='underline' disabled={retry.busy || retry.queued} aria-label={t('storageRetryAria', { name })} onClick={retry.onRetry}>
            {t('storageRetry')}
          </button>
          {retry.queued && ` ${t('rootsScanQueued')}`}
        </>
      )}
      {offline && !retry && watchedElsewhere && ` · ${t('storageRetryWatched')}`}
      {offline && retry?.error && (
        <span role='alert' className='text-red-600'>
          {' '}
          {t('rootsLastError', { error: retry.error })}
        </span>
      )}
    </li>
  );
};

// the space the recordings use, the trash (restore, delete for good, empty) and what the cleanup would do
export const StoragePanel: React.FC = () => {
  const { t, i18n } = useTranslation();
  const storage = useLibraryStorage();
  const mutations = useLibraryMutations();
  const roots = useWatchedRoots();
  const [confirmEmpty, setConfirmEmpty] = useState(false);
  // the one item whose permanent deletion is being asked about
  const [confirmPurge, setConfirmPurge] = useState<string | null>(null);

  // a restore or a purge changes the trash and the space
  useEffect(() => {
    if (mutations.result) storage.refresh();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [mutations.result]);

  // what the monitoring says changes what the roots are (a folder goes offline or comes back, with or without an item changing):
  // the space is asked again when a root's state changes in what the host pushes, and when it says the items changed
  const refresh = storage.refresh;
  const stateKey = useMemo(() => (roots.state ? roots.state.roots.map((r) => `${r.id}:${r.state}`).sort().join('|') : null), [roots.state]);
  const seenKey = useRef<string | null>(null);
  useEffect(() => {
    if (stateKey === null) return;
    const before = seenKey.current;
    seenKey.current = stateKey;
    if (before !== null && before !== stateKey) refresh();
  }, [stateKey, refresh]);
  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | null = null;
    const handler = (event: Event) => {
      if (parseLibraryChanged(event) === null) return;
      if (timer) clearTimeout(timer);
      timer = setTimeout(() => {
        timer = null;
        refresh();
      }, LIBRARY_CHANGED_DEBOUNCE_MS);
    };
    addEventListener('message', handler);
    return () => {
      removeEventListener('message', handler);
      if (timer) clearTimeout(timer);
    };
  }, [refresh]);

  const overview = storage.info?.overview;
  const trash = storage.info?.trash;
  const watchedIds = new Set((roots.state?.roots ?? []).filter((r) => r.kind !== 'reference').map((r) => r.id));
  const known = new Map((roots.state?.roots ?? []).map((r) => [r.id, r]));
  // the answer to a "try again" is said next to the list
  const retrying = roots.outcome?.op === 'rescan' ? roots.outcome : null;

  return (
    <div className='flex flex-col gap-3 pb-7'>
      <h1 className='font-semibold text-2xl'>{t('storageLibraryTitle')}</h1>
      {overview && (
        <LowDiskNotice
          lowDisk={overview.lowDisk}
          freeAfterEmptyingTrash={overview.freeAfterEmptyingTrash}
          trashBytes={overview.trash.bytes}
          trashItems={overview.trash.items}
          busy={mutations.busy}
          onPreview={storage.requestPreview}
          onEmptyTrash={() => mutations.mutate('emptyTrash', [])}
        />
      )}
      {overview && (
        <ul className='text-sm'>
          {overview.roots.map((r) => {
            const live = known.get(r.id);
            // only an external folder the monitoring knows can be asked about again; the ones of the watched list have their button there
            const canRetry = r.kind === 'External' && !!live && !watchedIds.has(r.id);
            return (
              <StorageRoot
                key={r.id}
                root={r}
                watchedElsewhere={watchedIds.has(r.id)}
                retry={canRetry ? { busy: roots.busy !== null, queued: live!.scanQueued === true, error: live!.lastError, onRetry: () => roots.rescan(r.id) } : undefined}
              />
            );
          })}
          {(overview.offline.items > 0 || overview.missing.items > 0) && (
            <li data-testid='storage-unavailable-totals'>
              {t('storageUnavailableTotals', {
                offline: overview.offline.items,
                offlineSize: formatBytes(overview.offline.bytes),
                missing: overview.missing.items,
                missingSize: formatBytes(overview.missing.bytes),
              })}
            </li>
          )}
          <li>{t('storageProtectedFavorites', { count: overview.protected.items, size: formatBytes(overview.protected.bytes) })}</li>
        </ul>
      )}
      {retrying && (
        <div role={retrying.ok ? 'status' : 'alert'} className={`flex flex-row gap-3 items-center text-sm ${retrying.ok ? '' : 'text-red-600'}`}>
          <span>{outcomeText(t, i18n, retrying)}</span>
          <button type='button' className='underline' onClick={roots.dismissOutcome}>
            {t('libraryDismiss')}
          </button>
        </div>
      )}

      <h2 className='font-semibold text-xl'>{t('storageTrashTitle')}</h2>
      <span className='text-sm'>{t('storageTrashNote')}</span>
      {trash && trash.items.length === 0 && <span role='status'>{t('storageTrashEmpty')}</span>}
      {trash && trash.items.length > 0 && (
        <>
          <ul className='text-sm flex flex-col gap-1'>
            {trash.items.map((row) => (
              <li key={row.trashId} className='flex flex-row gap-3 items-center'>
                <span className='flex-1'>
                  {row.game ? `${row.game}/` : ''}
                  {row.name} · {formatBytes(row.size)} · {new Date(row.trashedUtc).toLocaleDateString()}
                </span>
                <button type='button' className='underline' disabled={mutations.busy} onClick={() => mutations.mutate('restore', [row.trashId])}>
                  {t('storageRestore')}
                </button>
                {confirmPurge === row.trashId ? (
                  <span role='alertdialog' className='flex flex-row gap-3 items-center'>
                    <span>{t('storagePurgeConfirm', { name: row.name, size: formatBytes(row.size) })}</span>
                    <button
                      type='button'
                      className='underline'
                      disabled={mutations.busy}
                      onClick={() => {
                        setConfirmPurge(null);
                        mutations.mutate('purge', [row.trashId]);
                      }}
                    >
                      {t('storageEmptyYes')}
                    </button>
                    <button type='button' className='underline' onClick={() => setConfirmPurge(null)}>
                      {t('storageEmptyNo')}
                    </button>
                  </span>
                ) : (
                  <button type='button' className='underline' disabled={mutations.busy} onClick={() => setConfirmPurge(row.trashId)}>
                    {t('storageDeleteForGood')}
                  </button>
                )}
              </li>
            ))}
          </ul>
          {!confirmEmpty ? (
            <button type='button' className='underline self-start' disabled={mutations.busy} onClick={() => setConfirmEmpty(true)}>
              {t('storageEmptyTrash', { size: formatBytes(trash.bytes) })}
            </button>
          ) : (
            <div role='alertdialog' className='flex flex-row gap-3 items-center'>
              <span>{t('storageEmptyConfirm', { count: trash.items.length, size: formatBytes(trash.bytes) })}</span>
              <button
                type='button'
                className='underline'
                onClick={() => {
                  setConfirmEmpty(false);
                  mutations.mutate('emptyTrash', []);
                }}
              >
                {t('storageEmptyYes')}
              </button>
              <button type='button' className='underline' onClick={() => setConfirmEmpty(false)}>
                {t('storageEmptyNo')}
              </button>
            </div>
          )}
        </>
      )}
      {mutations.result && (
        <div role='status' className='text-sm'>
          {mutations.result.refused
            ? t('libraryRefused', { reason: mutations.result.refused })
            : t('libraryResult', { ok: mutations.result.ok, skipped: mutations.result.skipped.length, failed: mutations.result.failed.length })}
          {mutations.result.failed.length > 0 && <> ({mutations.result.failed.map((f) => f.code).join(', ')})</>}
        </div>
      )}

      <h2 className='font-semibold text-xl'>{t('storageCleanupTitle')}</h2>
      {!storage.preview && (
        <button type='button' className='underline self-start' onClick={storage.requestPreview}>
          {t('storagePreviewButton')}
        </button>
      )}
      {storage.preview && <PreviewList preview={storage.preview} running={storage.running} onRun={storage.run} onCancel={storage.dismissPreview} />}
      {storage.lastRun && (
        <div role='status' className='text-sm'>
          {t('storageRunResult', { trashed: storage.lastRun.trashed, deleted: storage.lastRun.deleted, purged: storage.lastRun.purged, failed: storage.lastRun.failed.length })}
        </div>
      )}
    </div>
  );
};

export default StoragePanel;
