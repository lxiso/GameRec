import React from 'react';
import { secondsToHHMMSS } from '../helpers/utils';

const STEPS = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200];

// the round step that leaves room for the hours to be read, with the timeline this many percent wide
export function rulerStep(duration: number, zoom: number): number {
  const most = (10 * zoom) / 100;
  return STEPS.find((step) => duration / step <= most) ?? Math.ceil(duration / most / 3600) * 3600;
}

export const TimeRuler: React.FC<{ duration: number; zoom: number }> = React.memo(
  ({ duration, zoom }) => {
    if (!(duration > 0) || !Number.isFinite(duration)) return <div className='h-5' />;
    const step = rulerStep(duration, zoom);
    const times = Array.from({ length: Math.floor(duration / step) + 1 }, (_, i) => i * step);
    return (
      <div aria-hidden className='relative h-5 text-xs leading-5 text-muted'>
        {times.map((time) => {
          const at = (time / duration) * 100;
          // the last ones would go out of the timeline
          if (at > 100 - 300 / zoom) return null;
          return (
            <span
              key={time}
              className={`absolute ${time > 0 ? '-translate-x-1/2' : ''}`}
              style={{ left: `${at}%` }}
            >
              {secondsToHHMMSS(time)}
            </span>
          );
        })}
      </div>
    );
  },
);

export default TimeRuler;
