import React, { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import type { Cut } from '../helpers/cutEditing';

interface Props {
  canUndo: boolean;
  canRedo: boolean;
  canSplit: boolean;
  selected: Cut | null;
  duration: number;
  notice: string | null;
  onUndo: () => void;
  onRedo: () => void;
  onSplit: () => void;
  onDelete: () => void;
  // true when the numbers were taken
  onBounds: (start: number, end: number) => boolean;
}

const button =
  'justify-center w-auto h-full px-3 py-1 text-sm font-medium leading-5 text-gray-700 bg-white hover:bg-gray-200 focus:outline-none focus:ring-2 focus:ring-blue-300 disabled:opacity-40 disabled:cursor-not-allowed';

// a number in seconds with up to three places, '' while the user is typing
const show = (n: number) => String(Math.round(n * 1000) / 1000);

// The accessible side of the cut editor: buttons for what the keys do, and the times of the selected cut to type in seconds
export const CutToolbar: React.FC<Props> = ({ canUndo, canRedo, canSplit, selected, duration, notice, onUndo, onRedo, onSplit, onDelete, onBounds }) => {
  const { t } = useTranslation();
  const [start, setStart] = useState('');
  const [end, setEnd] = useState('');
  const [bad, setBad] = useState(false);

  // the fields follow the cut (it is moved, resized, undone, or another is picked)
  useEffect(() => {
    setStart(selected ? show(selected.start) : '');
    setEnd(selected ? show(selected.end) : '');
    setBad(false);
  }, [selected?.id, selected?.start, selected?.end]);

  function commit() {
    if (!selected) return;
    const s = start.trim() === '' ? NaN : Number(start);
    const e = end.trim() === '' ? NaN : Number(end);
    if (s === selected.start && e === selected.end) return;
    if (onBounds(s, e)) setBad(false);
    else {
      setBad(true);
      setStart(show(selected.start));
      setEnd(show(selected.end));
    }
  }

  const field = (label: string, value: string, set: (v: string) => void, which: string) => (
    <label className='inline-flex items-center gap-1 text-sm text-gray-700'>
      <span>{label}</span>
      <input
        type='number'
        inputMode='decimal'
        data-testid={`cut-${which}`}
        aria-label={label}
        aria-invalid={bad}
        className='w-24 px-1 border rounded'
        min={0}
        max={duration || undefined}
        step={0.1}
        value={value}
        onChange={(ev) => set(ev.target.value)}
        onBlur={commit}
        onKeyDown={(ev) => {
          if (ev.key === 'Enter') commit();
          if (ev.key === 'Escape' && selected) {
            setStart(show(selected.start));
            setEnd(show(selected.end));
          }
        }}
      />
    </label>
  );

  return (
    <div className='flex flex-wrap items-center gap-2 px-2 py-1 bg-gray-200' role='toolbar' aria-label={t('cutToolbar')}>
      <button type='button' className={button} title={`${t('cutUndo')} (Ctrl+Z)`} aria-label={t('cutUndo')} aria-keyshortcuts='Control+Z' disabled={!canUndo} onClick={onUndo}>
        ↶
      </button>
      <button type='button' className={button} title={`${t('cutRedo')} (Ctrl+Shift+Z)`} aria-label={t('cutRedo')} aria-keyshortcuts='Control+Shift+Z Control+Y' disabled={!canRedo} onClick={onRedo}>
        ↷
      </button>
      <button type='button' className={button} title={`${t('cutSplit')} (S)`} aria-label={t('cutSplit')} aria-keyshortcuts='S' disabled={!canSplit} onClick={onSplit}>
        {t('cutSplit')}
      </button>
      <button type='button' className={button} title={`${t('cutDelete')} (Del)`} aria-label={t('cutDelete')} aria-keyshortcuts='Delete' disabled={!selected} onClick={onDelete}>
        {t('cutDelete')}
      </button>
      {selected && (
        <>
          {field(t('cutStart'), start, setStart, 'start')}
          {field(t('cutEnd'), end, setEnd, 'end')}
          <span className='text-sm text-gray-700'>{`${t('cutLength')}: ${show(selected.end - selected.start)} s`}</span>
        </>
      )}
      <span role='status' aria-live='polite' className='text-sm text-red-700'>
        {bad ? t('cutBoundsInvalid') : notice ?? ''}
      </span>
    </div>
  );
};

export default CutToolbar;
