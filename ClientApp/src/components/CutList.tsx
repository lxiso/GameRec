import React, { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import type { Cut } from '../helpers/cutEditing';
import { secondsToHHMMSS } from '../helpers/utils';
import { IconButton } from './Icon';

interface Props {
  cuts: Cut[];
  selected: Cut | null;
  duration: number;
  notice: string | null;
  // the cuts are being played one after the other
  playing: boolean;
  onPlay: () => void;
  onAdd: () => void;
  onSelect: (cut: Cut) => void;
  onDelete: (id: number) => void;
  // true when the numbers were taken
  onBounds: (start: number, end: number) => boolean;
}

// a number in seconds with up to three places, '' while the user is typing
const show = (n: number) => String(Math.round(n * 1000) / 1000);

// The cuts of the video, in words: each with its times, and the times of the selected one to type in seconds
export const CutList: React.FC<Props> = ({
  cuts,
  selected,
  duration,
  notice,
  playing,
  onPlay,
  onAdd,
  onSelect,
  onDelete,
  onBounds,
}) => {
  const { t, i18n } = useTranslation();
  const [start, setStart] = useState('');
  const [end, setEnd] = useState('');
  const [bad, setBad] = useState(false);
  const length = (cut: Cut) =>
    `${new Intl.NumberFormat(i18n.language, { maximumFractionDigits: 1 }).format(
      cut.end - cut.start,
    )} s`;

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
    <label className='flex min-w-0 flex-1 flex-col gap-1 text-xs text-muted'>
      <span>{label}</span>
      <input
        type='number'
        inputMode='decimal'
        data-testid={`cut-${which}`}
        aria-label={label}
        aria-invalid={bad}
        className='field w-full px-2 py-1.5'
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
    <section className='flex flex-col gap-1'>
      <div className='flex items-center'>
        <h2 className='mr-auto text-[15px] font-semibold'>{t('playerCuts')}</h2>
        {cuts.length > 0 && (
          <IconButton
            icon={playing ? 'stop' : 'play'}
            label={t(playing ? 'playerItem06' : 'playerPlayCuts')}
            onClick={onPlay}
          />
        )}
        <button type='button' className='btn btn-quiet px-2' onClick={onAdd}>
          <span aria-hidden>+</span>
          {t('playerNewCut')}
        </button>
      </div>
      {cuts.length === 0 && <p className='text-[13px] text-muted'>{t('playerCutsHint')}</p>}
      {cuts.map((cut, i) => (
        <div key={cut.id} className={`rounded-lg ${cut.id === selected?.id ? 'bg-raised' : ''}`}>
          <div className='flex items-center'>
            <button
              type='button'
              className='flex min-w-0 flex-1 items-center gap-3 rounded-lg px-2 py-2 text-left hover:bg-raised'
              aria-pressed={cut.id === selected?.id}
              onClick={() => onSelect(cut)}
            >
              <span className='flex h-7 w-7 flex-none items-center justify-center rounded-md border-2 border-accent text-xs font-semibold'>
                {i + 1}
              </span>
              <span className='min-w-0'>
                <span className='block text-sm font-semibold'>
                  {t('playerCutRange', {
                    start: secondsToHHMMSS(cut.start),
                    end: secondsToHHMMSS(cut.end),
                  })}
                </span>
                <span className='block text-[13px] text-muted'>{length(cut)}</span>
              </span>
            </button>
            <IconButton
              icon='trash'
              label={t('playerDeleteCut', { n: i + 1 })}
              className='text-muted hover:!bg-pressed'
              onClick={() => onDelete(cut.id)}
            />
          </div>
          {cut.id === selected?.id && (
            <div className='flex gap-2 px-2 pb-2'>
              {field(t('cutStart'), start, setStart, 'start')}
              {field(t('cutEnd'), end, setEnd, 'end')}
            </div>
          )}
        </div>
      ))}
      <span role='status' aria-live='polite' className='text-[13px] text-danger'>
        {bad ? t('cutBoundsInvalid') : notice ?? ''}
      </span>
    </section>
  );
};

export default CutList;
