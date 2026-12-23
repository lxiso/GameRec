import React, { useState } from 'react';
import { clock } from '../helpers/montage';

export const percent = (volume: number) => `${Math.round(volume * 100)}%`;

// a choice between a few things, all in sight
export function Segmented<T extends string>({
  label,
  value,
  options,
  disabled,
  fit,
  onChange,
}: {
  label: string;
  value: T;
  options: [T, string][];
  disabled?: boolean;
  // each choice as wide as its text, instead of all sharing the width there is
  fit?: boolean;
  onChange: (value: T) => void;
}) {
  return (
    <div role='group' aria-label={label} className='flex gap-0.5 rounded-lg bg-ground p-0.5'>
      {options.map(([option, text]) => (
        <button
          key={option}
          type='button'
          aria-pressed={option === value}
          disabled={disabled}
          className={`${
            fit ? 'px-3' : 'min-w-0 flex-1 px-2'
          } truncate rounded-md py-1.5 text-[13px] font-medium text-muted hover:text-ink disabled:pointer-events-none disabled:opacity-40 aria-pressed:bg-pressed aria-pressed:text-ink`}
          onClick={() => option !== value && onChange(option)}
        >
          {text}
        </button>
      ))}
    </div>
  );
}

export const Slider: React.FC<{
  label: string;
  value: number;
  max: number;
  step: number;
  text: string;
  disabled?: boolean;
  onChange: (value: number) => void;
}> = ({ label, value, max, step, text, disabled, onChange }) => (
  <label className='flex flex-col gap-1 text-[13px]'>
    <span className='flex justify-between gap-3'>
      <span className='truncate' title={label}>
        {label}
      </span>
      <span className='text-muted'>{text}</span>
    </span>
    <input
      type='range'
      aria-label={label}
      className='m-0 w-full'
      min={0}
      max={max}
      step={step}
      value={value}
      disabled={disabled}
      onChange={(e) => onChange(Number(e.target.value))}
    />
  </label>
);

// one end of an excerpt: a slider over the whole video, and the number for what the slider cannot reach
export const Edge: React.FC<{
  label: string;
  value: number;
  max: number;
  onChange: (value: number) => void;
}> = ({ label, value, max, onChange }) => {
  const [typed, setTyped] = useState<string | null>(null);
  const commit = () => {
    if (typed !== null && typed.trim() !== '' && isFinite(Number(typed))) onChange(Number(typed));
    setTyped(null);
  };
  return (
    <div className='flex flex-col gap-1 text-[13px]'>
      <span className='flex items-center justify-between gap-2'>
        <span className='flex-1'>{label}</span>
        <span className='text-muted'>{clock(value, true)}</span>
        <input
          type='number'
          aria-label={`${label} (s)`}
          className='field w-20 px-2 py-1'
          min={0}
          max={max}
          step={0.1}
          value={typed ?? value.toFixed(2)}
          onChange={(e) => setTyped(e.target.value)}
          onBlur={commit}
          onKeyDown={(e) => e.key === 'Enter' && commit()}
        />
      </span>
      <input
        type='range'
        aria-label={label}
        className='m-0 w-full'
        min={0}
        max={max}
        step={0.1}
        value={value}
        onChange={(e) => onChange(Number(e.target.value))}
      />
    </div>
  );
};
