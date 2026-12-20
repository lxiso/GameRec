import React, { useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { formatBytes } from '../helpers/utils';
import { useCapabilities } from '../helpers/capabilities';
import {
  EditRow,
  ImportMode,
  ReportItem,
  applyGame,
  importableCount,
  pathsFromUriList,
  retryPaths,
  retryable,
  rowsOfReport,
  toEditRows,
  toLocalInput,
  useLibraryImport,
} from '../helpers/libraryImport';

interface Props {
  // the games the library already has, for the field of the game
  games: string[];
  onClose: () => void;
}

const DATALIST = 'import-games';

// the dialog of the import: choose or type what to import, look at what the host found (ready, duplicate, refused), edit
// the game, title and date of each row, confirm each duplicate, choose reference or copy, follow the job and read the
// report. The host checks everything again: nothing here is a promise that a row will be imported
export const ImportDialog: React.FC<Props> = ({ games, onClose }) => {
  const { t } = useTranslation();
  const imp = useLibraryImport();
  const library = useCapabilities('global')?.library;
  const [typed, setTyped] = useState('');
  const [subfolders, setSubfolders] = useState(false);
  const [rows, setRows] = useState<EditRow[]>([]);
  const [mode, setMode] = useState<ImportMode>('reference');
  const [bulkGame, setBulkGame] = useState('');
  // the rows of the last commit: the items of its report follow their order, also after a retry that sent only some
  const sentRows = useRef<EditRow[]>([]);

  // a new plan: its rows are what the user edits, in the mode the settings prefer
  useEffect(() => {
    if (!imp.plan) {
      setRows([]);
      return;
    }
    setRows(toEditRows(imp.plan));
    setMode(imp.plan.defaultMode === 'copy' ? 'copy' : 'reference');
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [imp.plan?.planId]);

  const patch = (rowId: string, change: Partial<EditRow>) => setRows((current) => current.map((r) => (r.rowId === rowId ? { ...r, ...change } : r)));
  const count = useMemo(() => importableCount(rows), [rows]);
  const running = imp.phase === 'running';
  const previewing = imp.phase === 'previewing';
  const entryVisible = imp.phase === 'idle' || imp.phase === 'previewing' || imp.phase === 'plan';

  function close() {
    // a job in hand is stopped with its own button: the dialog does not go away from under it
    if (running) return;
    imp.close();
    onClose();
  }

  function preview() {
    const paths = typed.split(/\r?\n/).map((p) => p.trim()).filter((p) => p !== '');
    if (paths.length === 0) return;
    imp.preview(paths, subfolders);
  }

  function importNow(withMode: ImportMode, only?: EditRow[]) {
    if (!imp.plan) return;
    const chosen = only ? only.map((r) => (r.status === 'ready' ? { ...r, include: true } : r)) : rows;
    sentRows.current = chosen;
    imp.commit(imp.plan.planId, withMode, chosen);
  }

  function onDrop(e: React.DragEvent) {
    e.preventDefault();
    const paths = pathsFromUriList(e.dataTransfer?.getData('text/uri-list') ?? '');
    if (paths.length > 0) imp.preview(paths, subfolders);
  }

  const codeText = (code?: string | null) => (code ? t(`importCode${code}`, { defaultValue: t('importCodeUnknown', { code }) }) : '');

  return (
    <div className='fixed inset-0 flex items-center justify-center bg-black/60' style={{ zIndex: 9999 }}>
      <div role='dialog' aria-modal='true' aria-label={t('importTitle')} className='bg-gray-900 text-white rounded p-4 flex flex-col gap-3 w-11/12 max-w-5xl max-h-[90vh] overflow-y-auto'>
        <div className='flex flex-row justify-between items-center'>
          <span className='text-lg font-semibold'>{t('importTitle')}</span>
          <button type='button' aria-label={t('importClose')} disabled={running} onClick={close}>
            ✕
          </button>
        </div>

        {entryVisible && (
          <section className='flex flex-col gap-2' aria-label={t('importChoose')}>
            {library?.picker && (
              <div>
                <button type='button' className='underline' disabled={previewing} onClick={imp.pick}>
                  {t('importPick')}
                </button>
              </div>
            )}
            <label className='flex flex-col gap-1'>
              <span>{t('importPathLabel')}</span>
              <textarea
                className='bg-transparent border rounded p-1 text-sm'
                rows={2}
                placeholder={t('importPathPlaceholder')}
                value={typed}
                disabled={previewing}
                onChange={(e) => setTyped(e.target.value)}
              />
            </label>
            <label className='flex items-center gap-2'>
              <input type='checkbox' checked={subfolders} disabled={previewing} onChange={(e) => setSubfolders(e.target.checked)} />
              {t('importSubfolders')}
            </label>
            <div className='flex flex-row gap-4 items-center'>
              <button type='button' className='underline' disabled={previewing || typed.trim() === ''} onClick={preview}>
                {t('importPreviewButton')}
              </button>
              {previewing && (
                <>
                  <span role='status'>{t('importReading')}</span>
                  <button type='button' className='underline' onClick={imp.cancel}>
                    {t('importCancel')}
                  </button>
                </>
              )}
            </div>
            {library?.dragPaths ? (
              <div data-testid='import-dropzone' onDragOver={(e) => e.preventDefault()} onDrop={onDrop} className='border border-dashed rounded p-3 text-sm'>
                {t('importDrop')}
              </div>
            ) : (
              library && <span className='text-sm text-gray-400'>{t('importNoDrop')}</span>
            )}
          </section>
        )}

        {imp.notice && (
          <div role='alert' className='text-sm border border-yellow-600 rounded p-2'>
            {t(`importNotice${imp.notice}`, { defaultValue: t('importNoticeUnknown', { code: imp.notice }) })}
          </div>
        )}

        <datalist id={DATALIST}>
          {games.map((g) => (
            <option key={g} value={g} />
          ))}
        </datalist>

        {imp.phase === 'plan' && imp.plan && (
          <section className='flex flex-col gap-2' aria-label={t('importPlan')}>
            <span role='status'>{t('importSummary', { ready: imp.plan.ready, duplicates: imp.plan.duplicates, rejected: imp.plan.rejected })}</span>
            {imp.plan.truncated && <span className='text-sm'>{t('importTruncated')}</span>}
            {imp.plan.unreadFolders.length > 0 && <span className='text-sm'>{t('importUnreadFolders', { count: imp.plan.unreadFolders.length })}</span>}

            <fieldset className='flex flex-col gap-1'>
              <legend>{t('importModeLegend')}</legend>
              <label className='flex items-center gap-2'>
                <input type='radio' name='import-mode' checked={mode === 'reference'} onChange={() => setMode('reference')} />
                {t('importModeReference')}
              </label>
              <label className='flex items-center gap-2'>
                <input type='radio' name='import-mode' checked={mode === 'copy'} onChange={() => setMode('copy')} />
                {t('importModeCopy')}
              </label>
              <span className='text-sm text-gray-400'>{t(mode === 'copy' ? 'importModeCopyHint' : 'importModeReferenceHint')}</span>
            </fieldset>

            <div className='flex flex-row flex-wrap gap-2 items-center'>
              <input
                list={DATALIST}
                aria-label={t('importBulkGame')}
                placeholder={t('importBulkGame')}
                className='bg-transparent border rounded px-2 py-1'
                value={bulkGame}
                onChange={(e) => setBulkGame(e.target.value)}
              />
              <button type='button' className='underline' disabled={bulkGame.trim() === ''} onClick={() => setRows((r) => applyGame(r, 'same', bulkGame.trim()))}>
                {t('importBulkSame')}
              </button>
              <button type='button' className='underline' onClick={() => setRows((r) => applyGame(r, 'parentFolder'))}>
                {t('importBulkParent')}
              </button>
              <button type='button' className='underline' onClick={() => setRows((r) => applyGame(r, 'none'))}>
                {t('importBulkNone')}
              </button>
            </div>

            <ul className='flex flex-col gap-2'>
              {rows.map((r) => (
                <li key={r.rowId} data-testid='import-row' data-status={r.status} className='border rounded p-2 flex flex-col gap-1'>
                  <div className='flex flex-row justify-between gap-2'>
                    <span title={r.path} className='font-medium break-all'>
                      {r.fileName}
                    </span>
                    <span className='text-sm text-gray-400'>{formatBytes(r.sizeBytes)}</span>
                  </div>
                  {r.status === 'rejected' && (
                    <span className='text-sm text-red-400' role='note'>
                      {t(`importRejection${r.rejection.charAt(0).toUpperCase()}${r.rejection.slice(1)}`, { defaultValue: t('importRejectionUnknown', { code: r.rejection }) })}
                    </span>
                  )}
                  {r.status === 'duplicate' && (
                    <>
                      <span className='text-sm text-yellow-400' role='note'>
                        {t(`importDuplicate${r.duplicate.charAt(0).toUpperCase()}${r.duplicate.slice(1)}`, { path: r.duplicateOfPath ?? '' })}
                      </span>
                      <label className='flex items-center gap-2'>
                        <input type='checkbox' aria-label={t('importAnywayFor', { name: r.fileName })} checked={r.confirmed} onChange={(e) => patch(r.rowId, { confirmed: e.target.checked })} />
                        {t('importAnyway')}
                      </label>
                    </>
                  )}
                  {r.status === 'ready' && r.duplicate === 'removedBefore' && (
                    <span className='text-sm text-yellow-400' role='note'>
                      {t('importDuplicateRemovedBefore')}
                    </span>
                  )}
                  {r.status !== 'rejected' && (
                    <div className='flex flex-row flex-wrap gap-2 items-center'>
                      {r.status === 'ready' && (
                        <label className='flex items-center gap-1'>
                          <input type='checkbox' aria-label={t('importIncludeFor', { name: r.fileName })} checked={r.include} onChange={(e) => patch(r.rowId, { include: e.target.checked })} />
                          {t('importInclude')}
                        </label>
                      )}
                      <input
                        list={DATALIST}
                        aria-label={t('importGameFor', { name: r.fileName })}
                        placeholder={t('importNoGame')}
                        className='bg-transparent border rounded px-2 py-1'
                        value={r.game}
                        onChange={(e) => patch(r.rowId, { game: e.target.value })}
                      />
                      <input
                        aria-label={t('importTitleFor', { name: r.fileName })}
                        className='bg-transparent border rounded px-2 py-1'
                        value={r.title}
                        onChange={(e) => patch(r.rowId, { title: e.target.value })}
                      />
                      <input
                        type='datetime-local'
                        aria-label={t('importDateFor', { name: r.fileName })}
                        className='bg-transparent border rounded px-2 py-1'
                        value={r.capturedEdit ?? toLocalInput(r.capturedAtUtc)}
                        onChange={(e) => patch(r.rowId, { capturedEdit: e.target.value })}
                      />
                    </div>
                  )}
                </li>
              ))}
            </ul>

            <div className='flex flex-row gap-4'>
              <button type='button' className='underline' disabled={count === 0} onClick={() => importNow(mode)}>
                {t('importConfirm', { count })}
              </button>
              <button type='button' className='underline' onClick={close}>
                {t('importClose')}
              </button>
            </div>
          </section>
        )}

        {running && (
          <section className='flex flex-col gap-2' aria-label={t('importRunning')}>
            <span role='status'>
              {imp.progress
                ? t('importProgress', { done: imp.progress.done, total: imp.progress.total })
                : t('importStarting')}
            </span>
            {imp.progress && (
              <>
                <progress aria-label={t('importRunning')} max={Math.max(imp.progress.total, 1)} value={imp.progress.done} />
                {imp.progress.current && <span className='text-sm break-all'>{imp.progress.current}</span>}
                <span className='text-sm text-gray-400'>
                  {imp.progress.paused ? t('importPaused') : t(`importPhase${imp.progress.phase.charAt(0).toUpperCase()}${imp.progress.phase.slice(1)}`)}
                  {imp.progress.phase === 'copying' && imp.progress.bytesTotal > 0 && ` · ${formatBytes(imp.progress.bytesCopied)} / ${formatBytes(imp.progress.bytesTotal)}`}
                </span>
              </>
            )}
            <div>
              <button type='button' className='underline' disabled={imp.cancelling} onClick={imp.cancel}>
                {imp.cancelling ? t('importCancelling') : t('importCancel')}
              </button>
            </div>
          </section>
        )}

        {imp.phase === 'done' && imp.done && (
          <section className='flex flex-col gap-2' aria-label={t('importReport')}>
            {imp.done.report.refused ? (
              <span role='alert'>{t('importRefused', { reason: codeText(imp.done.report.refused) })}</span>
            ) : (
              <span role='status'>
                {t(imp.done.cancelled ? 'importReportCancelled' : 'importReportSummary', {
                  imported: imp.done.report.imported,
                  duplicates: imp.done.report.duplicates,
                  failed: imp.done.report.failed,
                  cancelled: imp.done.report.cancelled,
                })}
              </span>
            )}
            <ul className='flex flex-col gap-1 text-sm'>
              {imp.done.report.items
                .map((i: ReportItem, index) => ({ i, index }))
                .filter(({ i }) => i.outcome !== 'imported' || i.warning)
                .map(({ i, index }) => (
                  <li key={index} data-testid='report-item' data-outcome={i.outcome}>
                    <span className='break-all'>{i.path}</span>
                    {' — '}
                    {t(`importOutcome${i.outcome.charAt(0).toUpperCase()}${i.outcome.slice(1)}`)}
                    {i.outcome !== 'imported' && i.code ? `: ${codeText(i.code)}` : ''}
                    {i.warning ? ` (${t('importWarningRemovedBefore')})` : ''}
                    {i.offerReference && (
                      <button type='button' className='underline ml-2' onClick={() => importNow('reference', rowsOfReport(sentRows.current, imp.done!.report, (item) => item === i))}>
                        {t('importAddByReference')}
                      </button>
                    )}
                  </li>
                ))}
            </ul>
            <div className='flex flex-row gap-4'>
              {retryPaths(imp.done.report).length > 0 && (
                <button type='button' className='underline' onClick={() => importNow(imp.done!.mode, rowsOfReport(sentRows.current, imp.done!.report, retryable))}>
                  {t('importRetry', { count: retryPaths(imp.done.report).length })}
                </button>
              )}
              <button type='button' className='underline' onClick={imp.backToPlan}>
                {t('importBack')}
              </button>
              <button type='button' className='underline' onClick={close}>
                {t('importClose')}
              </button>
            </div>
          </section>
        )}
      </div>
    </div>
  );
};

export default ImportDialog;
