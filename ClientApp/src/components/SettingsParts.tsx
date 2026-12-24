import React from 'react';
import { useTranslation } from 'react-i18next';

// The pieces every page of the settings is made of: groups of rows, each row a name (and a note) with its control at the side

export const SettingsPage: React.FC<{ children: React.ReactNode }> = ({ children }) => (
  <div className='flex max-w-3xl flex-col gap-7 pb-8 text-sm font-normal'>{children}</div>
);

export const Group: React.FC<{
  title?: string;
  note?: React.ReactNode;
  id?: string;
  children?: React.ReactNode;
}> = ({ title, note, id, children }) => (
  <section className='flex flex-col gap-2' aria-labelledby={id}>
    {title && (
      <h2 id={id} className='text-base font-semibold'>
        {title}
      </h2>
    )}
    {note && <p className='-mt-1 text-[13px] text-muted'>{note}</p>}
    <Rows>{children}</Rows>
  </section>
);

export const Rows: React.FC<{ children?: React.ReactNode }> = ({ children }) => (
  <div className='divide-y divide-line rounded-lg bg-panel px-4 empty:hidden'>{children}</div>
);

interface RowProps {
  label: React.ReactNode;
  note?: React.ReactNode;
  children?: React.ReactNode;
  // a label gives the focus to its control; a row with several controls is not one
  as?: 'label' | 'div';
}

export const Row: React.FC<RowProps> = ({ label, note, children, as: Tag = 'label' }) => (
  <Tag className='flex flex-wrap items-center justify-between gap-x-6 gap-y-2 py-3'>
    <span className='min-w-[12rem] flex-1'>
      <span className='block font-medium'>{label}</span>
      {note && (
        <span className='block whitespace-pre-line text-[13px] leading-5 text-muted'>{note}</span>
      )}
    </span>
    {children}
  </Tag>
);

// what does not fit at the side of a name: a list, a warning
export const Block: React.FC<{ children: React.ReactNode }> = ({ children }) => (
  <div className='flex flex-col gap-3 py-3'>{children}</div>
);

export const Toggle: React.FC<{
  label: React.ReactNode;
  note?: React.ReactNode;
  checked: boolean;
  disabled?: boolean;
  onChange: (checked: boolean) => void;
}> = ({ label, note, checked, disabled, onChange }) => (
  <Row label={label} note={note}>
    <input
      type='checkbox'
      className='toggle'
      checked={checked}
      disabled={disabled}
      onChange={(e) => onChange(e.target.checked)}
    />
  </Row>
);

export interface Choice {
  value: string;
  label: string;
  disabled?: boolean;
}

export const Select: React.FC<{
  label: string;
  value: string;
  options: Choice[];
  disabled?: boolean;
  onChange: (value: string) => void;
}> = ({ label, value, options, disabled, onChange }) => (
  <select
    aria-label={label}
    className='field max-w-full'
    value={value}
    disabled={disabled}
    onChange={(e) => onChange(e.target.value)}
  >
    {/* what is saved is shown even when it is not offered any more */}
    {!options.some((o) => o.value === value) && <option value={value}>{value}</option>}
    {options.map((o) => (
      <option key={o.value} value={o.value} disabled={o.disabled}>
        {o.label}
      </option>
    ))}
  </select>
);

export const SelectRow: React.FC<
  React.ComponentProps<typeof Select> & { note?: React.ReactNode }
> = ({ note, ...select }) => (
  <Row label={select.label} note={note}>
    <Select {...select} />
  </Row>
);

// a whole number, taken when the field is left or with Enter. With noLimit, an empty field is -1
export const NumberField: React.FC<{
  label: string;
  value: number;
  min: number;
  max?: number;
  unit?: string;
  noLimit?: string;
  disabled?: boolean;
  onCommit: (value: number) => void;
}> = ({ label, value, min, max = Infinity, unit, noLimit, disabled, onCommit }) => (
  <span className='flex flex-none items-center gap-2'>
    <input
      // another value that arrives later is shown; typing does not change the key
      key={value}
      type='number'
      aria-label={label}
      className='field w-28'
      min={noLimit ? undefined : min}
      max={isFinite(max) ? max : undefined}
      placeholder={noLimit}
      disabled={disabled}
      defaultValue={noLimit && value < min ? '' : value}
      onBlur={(e) => {
        const typed = parseInt(e.target.value);
        const none = noLimit !== undefined && !(typed >= min);
        const next = none ? -1 : Math.min(max, Math.max(min, isNaN(typed) ? min : typed));
        e.target.value = none ? '' : String(next);
        if (next !== value) onCommit(next);
      }}
      onKeyDown={(e) => {
        if (e.key === 'Enter') e.currentTarget.blur();
      }}
    />
    {unit && <span className='min-w-[2.5rem] text-muted'>{unit}</span>}
  </span>
);

export const NumberRow: React.FC<
  React.ComponentProps<typeof NumberField> & { note?: React.ReactNode }
> = ({ note, ...field }) => (
  <Row label={field.label} note={note}>
    <NumberField {...field} />
  </Row>
);

// what most people never change, out of the way
export const Advanced: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const { t } = useTranslation();
  return (
    <details className='group/advanced'>
      <summary className='mb-2 w-fit cursor-pointer rounded text-base font-semibold hover:text-accent-text'>
        {t('settingsCaptureItem27')}
      </summary>
      <Rows>{children}</Rows>
    </details>
  );
};

export const Notice: React.FC<{ children: React.ReactNode }> = ({ children }) => (
  <div className='notice' role='alert'>
    {children}
  </div>
);
