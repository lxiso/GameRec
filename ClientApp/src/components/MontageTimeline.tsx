import React, { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  MontageClip,
  MontageTitle,
  clock,
  lengthOf,
  overlapOf,
  startOf,
  totalOf,
} from '../helpers/montage';
import { TimeRuler } from './TimeRuler';

export type Trim = (key: string, edge: 'start' | 'end', value: number, tag: string) => void;

interface Props {
  clips: MontageClip[];
  selected: string | undefined;
  position: number;
  playing: boolean;
  // the width of the whole montage, in percent of what is seen
  zoom: number;
  locked: boolean;
  title: MontageTitle | null;
  music: string | null;
  nameOf: (clip: MontageClip) => string;
  // null: its video is not there
  pictureOf: (clip: MontageClip) => string | null;
  isGone: (clip: MontageClip) => boolean;
  onSeek: (time: number) => void;
  onPick: (clip: MontageClip, at: number) => void;
  onMove: (key: string, to: number) => void;
  onTrim: Trim;
  onTitle: () => void;
}

interface Drag {
  key: string;
  edge: 'start' | 'end';
  // where the mouse and the end of the excerpt were
  x: number;
  from: number;
  // the scale stays as it was until the end is let go, or it would run away from the mouse
  basis: number;
  secondsPerPixel: number;
  tag: string;
}

let drags = 0;

// The montage over time: the title, the excerpts and the music, each on a row. Any free place moves the preview; an excerpt is
// taken to another place, and its ends are pulled
export const MontageTimeline: React.FC<Props> = ({
  clips,
  selected,
  position,
  playing,
  zoom,
  locked,
  title,
  music,
  nameOf,
  pictureOf,
  isGone,
  onSeek,
  onPick,
  onMove,
  onTrim,
  onTitle,
}) => {
  const { t } = useTranslation();
  const view = useRef<HTMLDivElement>(null);
  const content = useRef<HTMLDivElement>(null);
  const [moved, setMoved] = useState<string | null>(null);
  const [over, setOver] = useState<string | null>(null);
  const [drag, setDrag] = useState<Drag | null>(null);
  const total = totalOf(clips);
  const basis = drag?.basis ?? total;
  const at = (time: number) => `${basis > 0 ? (time / basis) * 100 : 0}%`;

  // while the beginning of an excerpt is pulled, its end stays where it is
  const pulled = drag?.edge === 'start' ? clips.findIndex((c) => c.key === drag.key) : -1;
  const shift = pulled >= 0 ? clips[pulled].start - drag!.from : 0;

  const reveal = (always: boolean) => {
    const el = view.current;
    if (!el || basis <= 0) return;
    const x = (position / basis) * (content.current?.clientWidth ?? 0);
    if (always || x < el.scrollLeft || x > el.scrollLeft + el.clientWidth)
      el.scrollLeft = x - el.clientWidth / (always ? 2 : 8);
  };
  useEffect(() => reveal(true), [zoom]);
  useEffect(() => {
    if (playing) reveal(false);
  }, [playing, position]);

  const pull = (e: React.PointerEvent, clip: MontageClip, edge: 'start' | 'end') => {
    if (locked || e.button !== 0) return;
    e.stopPropagation();
    e.currentTarget.setPointerCapture?.(e.pointerId);
    const width = content.current?.getBoundingClientRect().width ?? 0;
    setDrag({
      key: clip.key,
      edge,
      x: e.clientX,
      from: clip[edge],
      basis: total,
      secondsPerPixel: width > 0 ? total / width : 0,
      tag: `pull:${++drags}`,
    });
  };
  const letGo = () => setDrag(null);

  const pick = (e: React.MouseEvent, clip: MontageClip) => {
    const box = e.currentTarget.getBoundingClientRect();
    // from the keyboard there is no place under the mouse
    const part = e.detail > 0 && box.width > 0 ? (e.clientX - box.left) / box.width : 0;
    onPick(clip, clip.start + Math.max(0, Math.min(1, part)) * lengthOf(clip));
  };

  const row = 'relative rounded-md bg-panel';
  const label = 'flex items-center truncate text-[13px] text-muted';
  return (
    <div className='flex gap-3'>
      <div className='flex w-14 flex-none flex-col gap-1.5'>
        <span className='h-5' />
        {title && <span className={`${label} h-7`}>{t('editorTitle')}</span>}
        <span className={`${label} h-16`}>{t('editorTrackVideo')}</span>
        {music !== null && <span className={`${label} h-7`}>{t('editorMusic')}</span>}
      </div>
      <div ref={view} className='min-w-0 flex-1 overflow-x-auto overflow-y-hidden pb-1'>
        <div ref={content} className='relative flex flex-col gap-1.5' style={{ width: `${zoom}%` }}>
          <TimeRuler duration={basis} zoom={zoom} />
          {title && <div className={`${row} h-7`} />}
          <div className={`${row} h-16`} />
          {music !== null && <div className={`${row} h-7`} />}
          <input
            type='range'
            aria-label={t('editorPosition')}
            className='scrub peer absolute inset-0 m-0 h-full cursor-pointer'
            style={{ width: at(total) }}
            min={0}
            max={total}
            step={0.01}
            disabled={clips.length === 0}
            value={position}
            onChange={(e) => onSeek(Number(e.target.value))}
          />
          {title && total > 0 && (
            <button
              type='button'
              title={title.text}
              className='absolute left-0 top-[26px] h-7 truncate rounded-md bg-pressed px-2 text-left text-xs font-medium'
              style={{ width: at(title.seconds === 0 ? total : Math.min(total, title.seconds)) }}
              onClick={onTitle}
            >
              {title.text}
            </button>
          )}
          <ol
            aria-label={t('editorClips')}
            className={`pointer-events-none absolute inset-x-0 h-16 ${
              title ? 'top-[60px]' : 'top-[26px]'
            }`}
          >
            {clips.map((clip, i) => {
              const picture = pictureOf(clip);
              const gone = isGone(clip);
              const current = clip.key === selected;
              // the part that lies under the excerpt ahead, which has no room for the name
              const under = i > 0 ? (overlapOf(clips, i - 1) / lengthOf(clip)) * 100 : 0;
              const from = startOf(clips, i) + (pulled >= 0 && i >= pulled ? shift : 0);
              return (
                <li
                  key={clip.key}
                  draggable={!locked && !drag}
                  className={`pointer-events-auto absolute inset-y-0 overflow-hidden rounded-md border-2 bg-raised ${
                    over === clip.key && moved !== clip.key
                      ? 'border-ink'
                      : gone
                        ? 'border-danger'
                        : current
                          ? 'border-accent'
                          : 'border-ground'
                  } ${current ? 'z-10' : ''} ${moved === clip.key ? 'opacity-40' : ''}`}
                  style={{ left: at(from), width: at(lengthOf(clip)) }}
                  onDragStart={() => setMoved(clip.key)}
                  onDragEnd={() => {
                    setMoved(null);
                    setOver(null);
                  }}
                  onDragOver={(e) => {
                    if (!moved) return;
                    e.preventDefault();
                    setOver(clip.key);
                  }}
                  onDrop={(e) => {
                    e.preventDefault();
                    if (moved) onMove(moved, i);
                    setMoved(null);
                    setOver(null);
                  }}
                >
                  <button
                    type='button'
                    aria-current={current}
                    title={gone ? t('editorClipMissing') : nameOf(clip)}
                    className='absolute inset-0 text-left'
                    onClick={(e) => pick(e, clip)}
                  >
                    {picture && (
                      <span
                        aria-hidden
                        className='absolute inset-0 bg-black bg-left bg-repeat-x'
                        style={{
                          backgroundImage: `url("${picture}")`,
                          backgroundSize: 'auto 100%',
                        }}
                      />
                    )}
                    <span
                      style={{
                        left: `calc(${under}% + 4px)`,
                        maxWidth: `calc(${100 - under}% - 8px)`,
                      }}
                      className={`absolute top-1 flex overflow-hidden gap-1.5 rounded px-1.5 text-xs leading-5 ${
                        current ? 'bg-accent text-on-accent' : 'bg-black/75 text-white'
                      }`}
                    >
                      <span className='truncate font-semibold'>{`${i + 1}. ${nameOf(clip)}`}</span>
                      <span className='flex-none'>{clock(lengthOf(clip), true)}</span>
                    </span>
                  </button>
                  {current &&
                    !gone &&
                    !locked &&
                    (['start', 'end'] as const).map((edge) => (
                      <span
                        key={edge}
                        aria-hidden
                        data-testid={`pull-${edge}`}
                        className={`absolute inset-y-0 flex w-2.5 cursor-ew-resize touch-none items-center justify-center bg-accent ${
                          edge === 'start' ? 'left-0' : 'right-0'
                        }`}
                        onPointerDown={(e) => pull(e, clip, edge)}
                        onPointerMove={(e) =>
                          drag &&
                          onTrim(
                            drag.key,
                            drag.edge,
                            drag.from + (e.clientX - drag.x) * drag.secondsPerPixel,
                            drag.tag,
                          )
                        }
                        onPointerUp={letGo}
                        onPointerCancel={letGo}
                        onLostPointerCapture={letGo}
                      >
                        <span className='h-5 w-0.5 rounded bg-on-accent' />
                      </span>
                    ))}
                </li>
              );
            })}
          </ol>
          {music !== null && total > 0 && (
            <div
              className='pointer-events-none absolute bottom-0 left-0 flex h-7 items-center truncate rounded-md bg-steel/25 px-2 text-xs font-medium'
              style={{ width: at(total) }}
            >
              <span className='truncate'>{music}</span>
            </div>
          )}
          {total > 0 && (
            <div
              data-testid='playhead'
              className='pointer-events-none absolute bottom-0 top-4 z-20 -ml-px w-0.5 bg-ink outline-offset-2 outline-accent-text peer-focus-visible:outline'
              style={{ left: at(position + (pulled >= 0 ? shift : 0)) }}
            />
          )}
        </div>
      </div>
    </div>
  );
};

export default MontageTimeline;
