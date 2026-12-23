import React from 'react';

import { BookmarkType } from '../helpers/bookmarkType';
import type { Moment } from '../helpers/moments';

// the shape says what it is, not only the color
export function Mark({ type }: { type: BookmarkType }) {
  switch (type) {
    case BookmarkType.Kill:
      return <path d='M6 .8L11.2 6 6 11.2.8 6z' className='fill-[#C98500] dark:fill-gold' />;
    case BookmarkType.Death:
      return (
        <path
          d='M2 2l8 8M10 2l-8 8'
          className='stroke-[#5B7698] dark:stroke-steel'
          strokeWidth='2.6'
          strokeLinecap='round'
        />
      );
    case BookmarkType.Assist:
      return (
        <circle
          cx='6'
          cy='6'
          r='3.6'
          fill='none'
          className='stroke-[#C98500] dark:stroke-gold'
          strokeWidth='2'
        />
      );
    default:
      return <path d='M3 1h6v10L6 8.6 3 11z' className='fill-accent' />;
  }
}

// the match from its start to its end, with what happened in it. What it shows is said in words by the card
export const MatchLine: React.FC<{ moments: Moment[] }> = ({ moments }) => (
  <div aria-hidden className='px-1'>
    <div className='relative h-4'>
      <div className='absolute inset-x-0 top-[7px] h-0.5 rounded-full bg-line' />
      {moments.map((moment, i) => (
        <svg
          key={i}
          width='12'
          height='12'
          viewBox='0 0 12 12'
          fill='none'
          data-moment={BookmarkType[moment.type]}
          className='absolute top-1/2 -mt-1.5'
          style={{ left: `calc(${moment.at}% - 6px)` }}
        >
          <Mark type={moment.type} />
        </svg>
      ))}
    </div>
  </div>
);

export default MatchLine;
