import React from 'react';

// the drawings of the buttons, in one line weight
const PATHS = {
  back: <path d='M15 5l-7 7 7 7' />,
  next: <path d='M9 5l7 7-7 7' />,
  play: <path d='M7 4.5v15l12-7.5z' fill='currentColor' />,
  pause: <path d='M8 5v14M16 5v14' strokeWidth='3.5' />,
  rewind: <path d='M4 5v5h5M4.6 10A8 8 0 1 1 4 13' />,
  volume: <path d='M4 10v4h3.5L12 18V6L7.5 10zM15.5 9a4 4 0 0 1 0 6M18 6.5a8 8 0 0 1 0 11' />,
  mark: <path d='M7 4h10v16l-5-4-5 4z' />,
  cut: (
    <>
      <circle cx='7' cy='18' r='2.5' />
      <circle cx='17' cy='18' r='2.5' />
      <path d='M8.5 16L16 4M15.5 16L8 4' />
    </>
  ),
  split: <path d='M12 4v16M8 8l-4 4 4 4M16 8l4 4-4 4' />,
  undo: <path d='M8 5L4 9l4 4M4 9h10a5 5 0 0 1 0 10h-3' />,
  redo: <path d='M16 5l4 4-4 4M20 9H10a5 5 0 0 0 0 10h3' />,
  minus: <path d='M6 12h12' />,
  plus: <path d='M6 12h12M12 6v12' />,
  trash: <path d='M5 7h14M10 7V4h4v3M7 7l1 13h8l1-13' />,
  folder: <path d='M4 6h6l2 2h8v11H4z' />,
  star: <path d='M12 4l2.5 5.2 5.5.8-4 4 1 5.7-5-2.7-5 2.7 1-5.7-4-4 5.5-.8z' />,
  listen: (
    <path d='M5 15v-2a7 7 0 0 1 14 0v2M5 15h3v5H6a1 1 0 0 1-1-1zM19 15h-3v5h2a1 1 0 0 0 1-1z' />
  ),
  copy: (
    <>
      <rect x='8' y='8' width='12' height='12' rx='2' />
      <path d='M16 8V5a1 1 0 0 0-1-1H5a1 1 0 0 0-1 1v10a1 1 0 0 0 1 1h3' />
    </>
  ),
  title: <path d='M5 8V5h14v3M12 5v14M9 19h6' />,
  music: (
    <>
      <circle cx='6.5' cy='18' r='2.5' />
      <circle cx='16.5' cy='16' r='2.5' />
      <path d='M9 18V6l10-2v12' />
    </>
  ),
  close: <path d='M6 6l12 12M18 6L6 18' />,
  stop: <rect x='7' y='7' width='10' height='10' rx='1.5' fill='currentColor' />,
  download: <path d='M12 4v11M8 11l4 4 4-4M4 19h16' />,
  upload: <path d='M12 15V4M8 8l4-4 4 4M4 19h16' />,
} as const;

export type IconName = keyof typeof PATHS;

export const Icon: React.FC<{ name: IconName; size?: number; filled?: boolean }> = ({
  name,
  size = 20,
  filled = false,
}) => (
  <svg
    aria-hidden
    className='flex-none'
    width={size}
    height={size}
    viewBox='0 0 24 24'
    fill={filled ? 'currentColor' : 'none'}
    stroke='currentColor'
    strokeWidth='1.75'
    strokeLinecap='round'
    strokeLinejoin='round'
  >
    {PATHS[name]}
  </svg>
);

interface IconButtonProps extends React.ButtonHTMLAttributes<HTMLButtonElement> {
  icon: IconName;
  // what it does: read by a screen reader and shown under the mouse
  label: string;
  filled?: boolean;
}

export const IconButton: React.FC<IconButtonProps> = ({
  icon,
  label,
  filled,
  title,
  className = '',
  ...rest
}) => (
  <button
    type='button'
    aria-label={label}
    title={title ?? label}
    className={`flex h-10 w-10 flex-none items-center justify-center rounded-lg transition-colors hover:bg-raised aria-pressed:bg-raised disabled:pointer-events-none disabled:opacity-40 ${className}`}
    {...rest}
  >
    <Icon name={icon} filled={filled} />
  </button>
);
