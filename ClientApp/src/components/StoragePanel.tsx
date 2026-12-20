import React, { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { formatBytes } from '../helpers/utils';
import { useLibraryMutations } from '../helpers/libraryMutate';
import { useLibraryStorage, RetentionPreview } from '../helpers/libraryStorage';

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

// the space the recordings use, the trash (restore, delete for good, empty) and what the cleanup would do
export const StoragePanel: React.FC = () => {
  const { t } = useTranslation();
  const storage = useLibraryStorage();
  const mutations = useLibraryMutations();
  const [confirmEmpty, setConfirmEmpty] = useState(false);
  // the one item whose permanent deletion is being asked about
  const [confirmPurge, setConfirmPurge] = useState<string | null>(null);

  // a restore or a purge changes the trash and the space
  useEffect(() => {
    if (mutations.result) storage.refresh();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [mutations.result]);

  const overview = storage.info?.overview;
  const trash = storage.info?.trash;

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
          {overview.roots.map((r) => (
            <li key={r.id}>
              {r.kind === 'External' ? t('storageRootExternal') : t('storageRootLibrary')}
              {r.path ? ` ${r.path}` : ''}: {r.items} · {formatBytes(r.bytes)}
              {r.known && ` · ${t('storageFree', { size: formatBytes(r.volumeFree) })}`}
              {r.state === 'Offline' && ` · ${t('storageOffline')}`}
            </li>
          ))}
          <li>{t('storageProtectedFavorites', { count: overview.protected.items, size: formatBytes(overview.protected.bytes) })}</li>
        </ul>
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
