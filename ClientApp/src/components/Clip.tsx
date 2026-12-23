import { forwardRef } from 'react';

interface Props {
  id: number;
  // percentages of the duration
  start?: number;
  duration?: number;
  selected?: boolean;
  // held at a limit (the video, a neighbour, the shortest cut) while it is dragged
  limited?: boolean;
  // what a screen reader says: the cut and its times
  label?: string;
  // the times shown over a cut that is being dragged
  hint?: string;
  keyShortcuts?: string;
  onFocus?: () => void;
}

export const Clip = forwardRef<HTMLDivElement, Props>(
  (
    {
      id,
      start = 0,
      duration = 5,
      selected = false,
      limited = false,
      label,
      hint,
      keyShortcuts,
      onFocus,
    },
    ref,
  ) => {
    const border = limited ? 'border-danger' : selected ? 'border-ink' : 'border-accent';
    return (
      <div
        ref={ref}
        data-index={id}
        data-cut={id}
        data-selected={selected}
        data-limited={limited}
        role='button'
        tabIndex={0}
        aria-pressed={selected}
        aria-label={label}
        aria-keyshortcuts={keyShortcuts}
        onFocus={onFocus}
        style={{ zIndex: selected ? 2 : 1, width: `${duration}%`, left: `${start}%` }}
        className={`absolute bottom-0 top-7 grid grid-flow-col rounded-md border-2 ${border} ${
          selected ? 'bg-accent/50' : 'bg-accent/25'
        } cursor-grab active:cursor-grabbing`}
        onContextMenu={(e) => {
          e.preventDefault();
        }}
      >
        {hint && (
          <span
            data-testid='cut-hint'
            className='absolute -top-7 left-0 z-10 whitespace-nowrap rounded bg-ink px-1.5 py-0.5 text-xs text-ground pointer-events-none'
          >
            {hint}
          </span>
        )}
        <div data-side='left' className='h-full w-full'>
          <div data-handle='start' className='h-full w-2 -ml-0.5 cursor-col-resize'></div>
        </div>
        <div data-side='right' className='h-full w-full flex justify-end'>
          <div data-handle='end' className='h-full w-2 -mr-0.5 cursor-col-resize'></div>
        </div>
      </div>
    );
  },
);

export default Clip;
