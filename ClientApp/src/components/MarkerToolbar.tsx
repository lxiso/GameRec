import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';

interface Props {
  selected: { id: number; time: number; label?: string } | null;
  duration: number;
  editable: boolean;
  onChange: (time: number, label: string) => boolean;
  onJump: () => void;
  onPrevious: () => void;
  onNext: () => void;
  onCutAround: () => void;
  onDelete: () => void;
}

export const MarkerToolbar: React.FC<Props> = ({ selected, duration, editable, onChange, onJump, onPrevious, onNext, onCutAround, onDelete }) => {
  const { t } = useTranslation();
  const [time, setTime] = useState('');
  const [label, setLabel] = useState('');
  const [invalid, setInvalid] = useState(false);

  useEffect(() => {
    setTime(selected ? String(Math.round(selected.time * 1000) / 1000) : '');
    setLabel(selected?.label ?? '');
    setInvalid(false);
  }, [selected?.id, selected?.time, selected?.label]);

  function commit() {
    if (!selected || !editable) return;
    const value = time.trim() === '' ? NaN : Number(time);
    if (!isFinite(value) || value < 0 || value > duration || label.length > 80 || !onChange(value, label.trim())) {
      setInvalid(true);
      return;
    }
    setInvalid(false);
  }

  const button = 'rounded px-2 py-1 bg-white hover:bg-gray-100 disabled:opacity-40';
  return (
    <div role='toolbar' aria-label={t('markerToolbar')} className='flex flex-wrap items-center gap-2 bg-gray-200 px-2 py-1 text-sm text-gray-700'>
      <button type='button' className={button} onClick={onPrevious} aria-label={t('markerPrevious')}>{t('markerPrevious')}</button>
      <button type='button' className={button} onClick={onNext} aria-label={t('markerNext')}>{t('markerNext')}</button>
      {selected && <>
        <button type='button' className={button} onClick={onJump}>{t('markerJump')}</button>
        <label>{t('markerLabel')}{' '}
          <input aria-label={t('markerLabel')} data-testid='marker-label' type='text' maxLength={80} value={label} disabled={!editable}
            onChange={(e) => setLabel(e.target.value)} onBlur={commit} onKeyDown={(e) => { if (e.key === 'Enter') commit(); }}
            className='w-36 rounded border px-1' />
        </label>
        <label>{t('markerTime')}{' '}
          <input aria-label={t('markerTime')} data-testid='marker-time' type='number' min={0} max={duration} step={0.1} value={time} disabled={!editable}
            onChange={(e) => setTime(e.target.value)} onBlur={commit} onKeyDown={(e) => { if (e.key === 'Enter') commit(); }}
            className='w-24 rounded border px-1' />
        </label>
        {editable && <button type='button' className={button} onClick={onDelete}>{t('markerDelete')}</button>}
        <button type='button' className={button} onClick={onCutAround}>{t('markerCutAround')}</button>
        {invalid && <span role='alert' className='text-red-700'>{t('markerInvalid')}</span>}
      </>}
    </div>
  );
};

export default MarkerToolbar;
