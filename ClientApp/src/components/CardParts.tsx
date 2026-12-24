import React from 'react';

// what the cards of a video and of a screenshot have in common

export const CardTag: React.FC<{ warn?: boolean; title?: string; children: React.ReactNode }> = ({
  warn,
  title,
  children,
}) => (
  <span
    className={`rounded-[5px] bg-[#121315]/85 px-1.5 py-0.5 text-[13px] font-semibold leading-4 ${
      warn ? 'text-gold' : 'text-white'
    }`}
    title={title}
  >
    {children}
  </span>
);

export const CardPicture: React.FC<{
  src?: string;
  favorite?: boolean;
  children?: React.ReactNode;
}> = ({ src, favorite, children }) => (
  <div className='relative aspect-video overflow-hidden rounded-t-[10px] bg-pressed'>
    <img
      className='absolute inset-0 h-full w-full object-cover'
      alt=''
      src='video_thumbnail_placeholder.png'
    />
    {src && <img className='absolute inset-0 h-full w-full object-cover' alt='' src={src} />}
    {favorite && (
      // the checkbox takes its place while the mouse is over the card
      <span
        aria-label='favorite'
        className='absolute left-2 top-2 flex h-7 w-7 items-center justify-center rounded-md bg-[#121315]/80 text-gold group-hover:opacity-0'
      >
        <svg aria-hidden width='16' height='16' viewBox='0 0 24 24' fill='currentColor'>
          <path d='M12 3l2.8 5.8 6.2.9-4.5 4.4 1 6.3L12 17.4l-5.5 3 1-6.3L3 9.7l6.2-.9z' />
        </svg>
      </span>
    )}
    {children}
  </div>
);

export const CardCheckbox: React.FC<{
  label: string;
  checked: boolean;
  onChange: (e: React.ChangeEvent<HTMLInputElement>) => void;
}> = ({ label, checked, onChange }) => (
  <label
    className={`absolute left-2 top-2 z-40 flex h-8 w-8 cursor-pointer items-center justify-center rounded-md bg-[#121315]/80 focus-within:opacity-100 group-hover:opacity-100 ${
      checked ? 'opacity-100' : 'opacity-0'
    }`}
  >
    <input
      type='checkbox'
      aria-label={label}
      className='h-4 w-4 cursor-pointer'
      checked={checked}
      onChange={onChange}
    />
  </label>
);
