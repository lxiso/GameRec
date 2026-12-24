import { forwardRef } from 'react';
import { BookmarkType } from '../helpers/bookmarkType';
import { Mark } from './MatchLine';

interface Props {
  id: number;
  time?: number;
  type?: BookmarkType;
  // placed by the automatic highlights instead of the user
  auto?: boolean;
  // what kind of moment it is, for who gave it no name
  name?: string;
  label?: string;
  selected?: boolean;
  onFocus?: () => void;
  // arrow keys on the focused marker: seconds to move it by (negative is earlier)
  onNudge?: (seconds: number) => void;
}

// a marker over the timeline, with the shape of its kind
export const Bookmark = forwardRef<HTMLDivElement, Props>(
  (
    {
      id,
      time = 0,
      type = BookmarkType.Manual,
      auto = false,
      name,
      label,
      selected = false,
      onFocus,
      onNudge,
    },
    ref,
  ) => {
    const said = label || name || (auto ? 'Auto' : 'Marker');
    return (
      <div
        ref={ref}
        title={auto ? `${said} (Auto)` : said}
        data-index={id}
        data-bookmark-id={id}
        role='button'
        tabIndex={0}
        aria-label={said}
        aria-pressed={selected}
        onFocus={onFocus}
        onKeyDown={(e) => {
          if (!onNudge || (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight')) return;
          e.preventDefault();
          e.stopPropagation();
          onNudge((e.key === 'ArrowLeft' ? -1 : 1) * (e.shiftKey ? 1 : 0.1));
        }}
        style={{ zIndex: selected ? 4 : 3, left: `${time}%` }}
        className={`bookmark absolute top-0 -ml-2.5 flex h-6 w-5 cursor-pointer items-center justify-center rounded-md hover:bg-raised ${
          selected ? 'bg-pressed ring-1 ring-ink' : ''
        }`}
        onContextMenu={(e) => {
          e.preventDefault();
        }}
      >
        <svg aria-hidden width='14' height='14' viewBox='0 0 12 12' fill='none'>
          <Mark type={type} />
        </svg>
      </div>
    );
  },
);

export default Bookmark;
