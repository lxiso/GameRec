import { useTranslation } from 'react-i18next';
import { DraftLoadStatus, DraftSaveState } from '../helpers/libraryDraft';

interface Props {
  status: DraftLoadStatus;
  saveState: DraftSaveState;
  conflict: boolean;
  onRetry: () => void;
  onKeepMine: () => void;
  onUseHost: () => void;
}

// What the user needs to know about the draft of the cuts: that it could not be read or saved (their changes are kept, and the
// button tries again) or that the saved draft is not the one they changed (they choose). Nothing is shown while it goes well.
export const DraftStatus: React.FC<Props> = ({
  status,
  saveState,
  conflict,
  onRetry,
  onKeepMine,
  onUseHost,
}) => {
  const { t } = useTranslation();
  const loadFailed = status === 'failed';
  const saveFailed = saveState === 'failed';
  if (!loadFailed && !saveFailed && !conflict) return null;
  const button = 'btn mr-2 px-3 py-1.5';

  return (
    <div
      role='alert'
      data-testid='draft-status'
      className='rounded-lg border border-danger px-3 py-2 text-[13px] text-ink'
    >
      <div className='flex flex-col items-start gap-1'>
        <span>
          {conflict ? t('draftConflict') : loadFailed ? t('draftLoadFailed') : t('draftSaveFailed')}
        </span>
        {conflict ? (
          <span>
            <button type='button' className={button} onClick={onKeepMine}>
              {t('draftKeepMine')}
            </button>
            <button type='button' className={button} onClick={onUseHost}>
              {t('draftUseSaved')}
            </button>
          </span>
        ) : (
          <button type='button' className={button} onClick={onRetry}>
            {t('draftRetry')}
          </button>
        )}
      </div>
    </div>
  );
};

export default DraftStatus;
