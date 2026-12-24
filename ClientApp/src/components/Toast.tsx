import { useTranslation } from 'react-i18next';

interface Props {
  toastData: ModalData;
  onDismiss?: () => void;
}

const RADIUS = 12;
const CIRCUMFERENCE = 2 * Math.PI * RADIUS;

export const Toast: React.FC<Props> = ({ toastData, onDismiss }) => {
  const { t } = useTranslation();
  const working = (toastData.progressMax ?? 0) > 0;
  const done = working ? Math.min(1, (toastData.progress ?? 0) / toastData.progressMax!) : 0;

  return (
    <div className='flex w-full items-center gap-3 rounded-lg border border-line bg-panel py-2 pl-4 pr-2 text-sm font-normal text-ink shadow-lg'>
      {working && (
        <svg className='flex-none' width='30' height='30' fill='none' aria-hidden='true'>
          <circle className='stroke-pressed' strokeWidth='3' r={RADIUS} cx='15' cy='15' />
          <circle
            className='progress-ring__circle stroke-accent'
            strokeWidth='3'
            r={RADIUS}
            cx='15'
            cy='15'
            strokeDasharray={CIRCUMFERENCE}
            strokeDashoffset={CIRCUMFERENCE * (1 - done)}
          />
        </svg>
      )}
      <div className='min-w-0 flex-1'>
        <div className='font-semibold'>{toastData.title}</div>
        <p className='break-words text-muted'>{toastData.context}</p>
      </div>
      {/* one with a progress goes by itself when the work is done */}
      {!working && onDismiss && (
        <button
          type='button'
          className='flex h-9 w-9 flex-none items-center justify-center rounded-lg text-muted hover:bg-raised hover:text-ink'
          aria-label={t('toastDismiss')}
          title={t('toastDismiss')}
          onClick={onDismiss}
        >
          <svg
            width='16'
            height='16'
            viewBox='0 0 24 24'
            stroke='currentColor'
            strokeWidth='2'
            strokeLinecap='round'
            aria-hidden='true'
          >
            <path d='M6 6l12 12M18 6L6 18' />
          </svg>
        </button>
      )}
    </div>
  );
};

export default Toast;
