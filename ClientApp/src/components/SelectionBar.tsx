import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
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
export const SelectionBar: React.FC<Props> = ({
  length,
  selectAll,
  unSelectAll,
  deleteSelected,
  referenceCount = 0,
  deletableCount,
  onRemoveReferences,
  onMontage,
  onFavorite,
  onAddTag,
  busy,
  progress,
  result,
  onUndo,
  onRetry,
  onDismiss,
}) => {
  const { t } = useTranslation();
  const [tag, setTag] = useState('');
  const summary = result ? summarize(result) : null;

  return (
    <div className='flex flex-col gap-2 rounded-[10px] bg-panel px-3 py-2'>
      {length > 0 && (
        <div className='flex flex-wrap items-center gap-2'>
          <span className='mr-auto pl-1 text-sm font-semibold'>
            {t('librarySelected', { count: length })}
          </span>
          <button type='button' className='btn' onClick={() => selectAll()}>
            {t('componentVideoDeleteControlsItem03')}
          </button>
          <button type='button' className='btn' onClick={() => unSelectAll()}>
            {t('componentVideoDeleteControlsItem02')}
          </button>
          <button type='button' className='btn' onClick={() => !busy && onFavorite(true)}>
            {t('libraryFavorite')}
          </button>
          <button type='button' className='btn' onClick={() => !busy && onFavorite(false)}>
            {t('libraryUnfavorite')}
          </button>
          <form
            className='flex items-center gap-2'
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
              className='field w-44'
              value={tag}
              onChange={(e) => setTag(e.target.value)}
            />
            {tag.trim() !== '' && (
              <button type='submit' className='btn' disabled={busy}>
                {t('libraryAddTag')}
              </button>
            )}
          </form>
          {onMontage && (
            <button type='button' className='btn' onClick={() => !busy && onMontage()}>
              {t('libraryMontage')}
            </button>
          )}
          {(deletableCount ?? length - referenceCount) > 0 && (
            <button type='button' className='btn' onClick={() => deleteSelected()}>
              {t('componentVideoDeleteControlsItem04')}
            </button>
          )}
          {referenceCount > 0 && (
            <button
              type='button'
              className='btn'
              onClick={() => !busy && onRemoveReferences?.()}
            >{`${t('libraryRemoveFromLibrary')} (${referenceCount})`}</button>
          )}
        </div>
      )}
      {busy && (
        <div
          role='progressbar'
          aria-valuenow={progress?.done ?? 0}
          aria-valuemax={progress?.total ?? 0}
          className='text-sm'
        >
          {progress ? `${progress.done}/${progress.total}` : '…'}
        </div>
      )}
      {summary && (
        <div role='status' className='text-sm flex flex-row gap-3 items-center'>
          {summary.refused ? (
            <span>{t('libraryRefused', { reason: summary.refused })}</span>
          ) : (
            <span>
              {t('libraryResult', {
                ok: summary.ok,
                skipped: summary.skipped,
                failed: summary.failed,
              })}
            </span>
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
