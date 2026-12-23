import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
import Button from './Button';
import { MutateResult, summarize } from '../helpers/libraryMutate';

interface Props {
  length: number;
  selectAll: () => void;
  unSelectAll: () => void;
  deleteSelected: () => void;
  // what is selected that is a reference (a file that stays where it is: it can only be taken out of the library, never
  // deleted from here) and what is a file of the library. Without them everything selected is taken for the second
  referenceCount?: number;
  // how many of the selected can be sent to the trash (a reference cannot, and neither can a file that is not there). Defaults to
  // what is not a reference
  deletableCount?: number;
  onRemoveReferences?: () => void;
  onFavorite: (value: boolean) => void;
  // starts a project of the editor with the selected videos. Without it there is no button (nothing selected can be in one)
  onMontage?: () => void;
  onAddTag: (tag: string) => void;
  busy: boolean;
  progress: { done: number; total: number } | null;
  result: MutateResult | null;
  onUndo: () => void;
  onRetry: () => void;
  onDismiss: () => void;
}

// what can be done with the selected videos (it replaces VideoDeleteControls): favorite, tag, delete; and what came of the
// last batch, with undo and "try the ones that failed again"
export const SelectionBar: React.FC<Props> = ({ length, selectAll, unSelectAll, deleteSelected, referenceCount = 0, deletableCount, onRemoveReferences, onMontage, onFavorite, onAddTag, busy, progress, result, onUndo, onRetry, onDismiss }) => {
  const { t } = useTranslation();
  const [tag, setTag] = useState('');
  const summary = result ? summarize(result) : null;

  return (
    <div className='pt-2 flex flex-col gap-2'>
      <div className='grid grid-flow-col gap-4'>
        <span className='text-gray-700 dark:text-gray-400 mt-0.5 inline-flex justify-center w-full px-4 py-2 text-sm font-medium'>
          {length > 0 ? `${length} ${t('componentVideoDeleteControlsItem01')}${length > 1 ? 's' : ''}` : ''}
        </span>
        <div className='inline-flex gap-4'>
          <Button text={t('componentVideoDeleteControlsItem02')} onClick={() => unSelectAll()} />
          <Button text={t('componentVideoDeleteControlsItem03')} onClick={() => selectAll()} />
          <Button text={t('libraryFavorite')} onClick={() => !busy && onFavorite(true)} />
          <Button text={t('libraryUnfavorite')} onClick={() => !busy && onFavorite(false)} />
          {onMontage && <Button text={t('libraryMontage')} onClick={() => !busy && onMontage()} />}
          {(deletableCount ?? length - referenceCount) > 0 && <Button text={t('componentVideoDeleteControlsItem04')} onClick={() => deleteSelected()} />}
          {referenceCount > 0 && (
            <Button text={`${t('libraryRemoveFromLibrary')} (${referenceCount})`} onClick={() => !busy && onRemoveReferences?.()} />
          )}
        </div>
      </div>
      <form
        className='flex flex-row gap-2 items-center'
        onSubmit={(e) => {
          e.preventDefault();
          if (tag.trim() !== '' && !busy) {
            onAddTag(tag);
            setTag('');
          }
        }}
      >
        <input
          aria-label={t('libraryTagLabel')}
          placeholder={t('libraryTagPlaceholder')}
          className='w-48 px-2 py-1 rounded border border-gray-400 bg-transparent'
          value={tag}
          onChange={(e) => setTag(e.target.value)}
        />
        <button type='submit' className='underline' disabled={busy || tag.trim() === ''}>
          {t('libraryAddTag')}
        </button>
      </form>
      {busy && (
        <div role='progressbar' aria-valuenow={progress?.done ?? 0} aria-valuemax={progress?.total ?? 0} className='text-sm'>
          {progress ? `${progress.done}/${progress.total}` : '…'}
        </div>
      )}
      {summary && (
        <div role='status' className='text-sm flex flex-row gap-3 items-center'>
          {summary.refused ? (
            <span>{t('libraryRefused', { reason: summary.refused })}</span>
          ) : (
            <span>{t('libraryResult', { ok: summary.ok, skipped: summary.skipped, failed: summary.failed })}</span>
          )}
          {result?.undoAvailable && (
            <button type='button' className='underline' onClick={onUndo}>
              {t('libraryUndo')}
            </button>
          )}
          {summary.failed > 0 && (
            <button type='button' className='underline' onClick={onRetry}>
              {t('libraryRetryFailed')}
            </button>
          )}
          <button type='button' className='underline' onClick={onDismiss}>
            {t('libraryDismiss')}
          </button>
        </div>
      )}
    </div>
  );
};

export default SelectionBar;
