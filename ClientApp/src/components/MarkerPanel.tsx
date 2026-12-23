import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { IconButton } from './Icon';

interface Props {
  selected: { id: number; time: number; label?: string } | null;
  duration: number;
  editable: boolean;
  onChange: (time: number, label: string) => boolean;
  onJump: () => void;
  onCutAround: () => void;
  onDelete: () => void;
}

// the marker that is chosen: its name, its time, and what can be done with it
export const MarkerPanel: React.FC<Props> = ({
  selected,
  duration,
  editable,
  onChange,
  onJump,
  onCutAround,
  onDelete,
}) => {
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
    if (
      !isFinite(value) ||
      value < 0 ||
      value > duration ||
      label.length > 80 ||
      !onChange(value, label.trim())
    ) {
      setInvalid(true);
      return;
    }
    setInvalid(false);
  }

  if (!selected) return null;
  const enter = (e: React.KeyboardEvent) => {
    if (e.key === 'Enter') commit();
  };
  return (
    <section className='flex flex-col gap-2'>
      <div className='flex items-center'>
        <h2 className='mr-auto text-[15px] font-semibold'>{t('playerSelectedMarker')}</h2>
        <IconButton icon='play' label={t('markerJump')} onClick={onJump} />
        <IconButton icon='cut' label={t('markerCutAround')} onClick={onCutAround} />
        {editable && <IconButton icon='trash' label={t('markerDelete')} onClick={onDelete} />}
      </div>
      <div className='flex items-end gap-2'>
        <label className='flex min-w-0 flex-[2] flex-col gap-1 text-xs text-muted'>
          {t('markerLabel')}
          <input
            aria-label={t('markerLabel')}
            data-testid='marker-label'
            type='text'
            maxLength={80}
            value={label}
            disabled={!editable}
            onChange={(e) => setLabel(e.target.value)}
            onBlur={commit}
            onKeyDown={enter}
            className='field w-full px-2 py-1.5'
          />
        </label>
        <label className='flex min-w-0 flex-1 flex-col gap-1 text-xs text-muted'>
          {t('markerTime')}
          <input
            aria-label={t('markerTime')}
            data-testid='marker-time'
            type='number'
            min={0}
            max={duration}
            step={0.1}
            value={time}
            disabled={!editable}
            onChange={(e) => setTime(e.target.value)}
            onBlur={commit}
            onKeyDown={enter}
            className='field w-full px-2 py-1.5'
          />
        </label>
      </div>
      {invalid && (
        <span role='alert' className='text-[13px] text-danger'>
          {t('markerInvalid')}
        </span>
      )}
    </section>
  );
};

export default MarkerPanel;
