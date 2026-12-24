import { useTranslation } from 'react-i18next';
import { ExportState, exportErrorKey, exportStageKey } from '../helpers/libraryExport';

interface Props {
  state: ExportState | undefined;
  onCancel: () => void;
  onDismiss: () => void;
}

// The progress of an export, how it ended and the button that cancels it. What is said of a failure is by its code: the host
// sends no text of a tool, and what it sends that is not known here is shown as the general one.
export const ExportStatus: React.FC<Props> = ({ state, onCancel, onDismiss }) => {
  const { t } = useTranslation();
  if (!state) return null;
  const active =
    state.phase === 'starting' || state.phase === 'running' || state.phase === 'cancelling';
  const percent = Math.round(state.fraction * 100);
  const failed = state.phase === 'failed';
  const audio = state.kind === 'audio';

  return (
    <div
      role={failed ? 'alert' : 'status'}
      data-testid='export-status'
      data-kind={state.kind}
      className={`rounded-lg border px-3 py-2 text-[13px] text-ink ${
        failed ? 'border-danger' : ''
      }`}
    >
      {active && (
        <>
          <div className='flex items-center justify-between'>
            <span>
              {state.phase === 'cancelling'
                ? t('exportStage_cancelling')
                : t(exportStageKey(state.stage, state.kind))}
            </span>
            <button
              type='button'
              className='btn btn-quiet ml-2 px-2 py-1 disabled:opacity-50'
              disabled={state.phase === 'cancelling'}
              onClick={onCancel}
            >
              {t('exportCancel')}
            </button>
          </div>
          <div
            role='progressbar'
            aria-valuemin={0}
            aria-valuemax={100}
            aria-valuenow={percent}
            className='mt-1 h-2 w-full overflow-hidden rounded bg-pressed'
          >
            <div className='h-2 bg-accent' style={{ width: `${percent}%` }} />
          </div>
        </>
      )}
      {!active && (
        <div className='flex items-center justify-between'>
          <span>
            {state.phase === 'done' &&
              (audio
                ? state.fileName
                  ? t('exportAudioDoneNamed', { name: state.fileName })
                  : t('exportAudioDone')
                : t('exportDone'))}
            {state.phase === 'cancelled' && t(audio ? 'exportAudioCancelled' : 'exportCancelled')}
            {failed && t(exportErrorKey(state.code, state.kind))}
          </span>
          <button type='button' className='btn btn-quiet ml-2 px-2 py-1' onClick={onDismiss}>
            {t('exportDismiss')}
          </button>
        </div>
      )}
    </div>
  );
};

export default ExportStatus;
