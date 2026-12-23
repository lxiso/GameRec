import React, { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';

interface Props {
  text: string;
  favoritesOnly: boolean;
  filtering: boolean;
  onText: (text: string) => void;
  onFavoritesOnly: (value: boolean) => void;
  onClear: () => void;
  // Latest | Oldest | Smallest | Largest
  sortBy: string;
  onSort: (sortBy: string) => void;
  // opens the import dialog
  onImport?: () => void;
  // the view of what is missing (files the library has but did not find in their folders): off by default, it is not in the list.
  // Without the handler the toggle is not shown
  missingOnly?: boolean;
  onMissingOnly?: (value: boolean) => void;
  // how many are missing, when known
  missingCount?: number | null;
  debounceMs?: number;
}

const SORTS = [
  ['Latest', 'componentVideoSortControlsItem02'],
  ['Oldest', 'componentVideoSortControlsItem03'],
  ['Smallest', 'componentVideoSortControlsItem04'],
  ['Largest', 'componentVideoSortControlsItem05'],
];

const iconProps = {
  'aria-hidden': true,
  width: 18,
  height: 18,
  viewBox: '0 0 24 24',
  fill: 'none',
  stroke: 'currentColor',
  strokeWidth: 1.75,
  strokeLinecap: 'round',
  strokeLinejoin: 'round',
} as const;

const Toggle: React.FC<{
  checked: boolean;
  title?: string;
  label?: string;
  onChange: (value: boolean) => void;
  children: React.ReactNode;
}> = ({ checked, title, label, onChange, children }) => (
  <label
    title={title}
    className={`btn h-10 cursor-pointer px-3 focus-within:outline focus-within:outline-2 focus-within:outline-accent-text ${
      checked ? '' : 'btn-quiet'
    }`}
  >
    <input
      type='checkbox'
      className='sr-only'
      aria-label={label}
      checked={checked}
      onChange={(e) => onChange(e.target.checked)}
    />
    {children}
  </label>
);

// the search box and the filters of the library. What is typed is sent after a pause, not on every key
export const LibraryToolbar: React.FC<Props> = ({
  text,
  favoritesOnly,
  filtering,
  onText,
  onFavoritesOnly,
  onClear,
  sortBy,
  onSort,
  onImport,
  missingOnly = false,
  onMissingOnly,
  missingCount = null,
  debounceMs = 200,
}) => {
  const { t } = useTranslation();
  const [typed, setTyped] = useState(text);

  // cleared from outside (the clear button)
  useEffect(() => setTyped(text), [text]);

  useEffect(() => {
    if (typed === text) return;
    const timer = setTimeout(() => onText(typed), debounceMs);
    return () => clearTimeout(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [typed]);

  return (
    <div className='flex min-w-0 flex-wrap items-center gap-2' role='search'>
      <label className='flex h-10 w-64 items-center gap-2.5 rounded-lg bg-panel px-3 text-muted focus-within:outline focus-within:outline-2 focus-within:outline-accent-text'>
        <svg {...iconProps} className='flex-none'>
          <circle cx='11' cy='11' r='6' />
          <path d='M20 20l-4.5-4.5' />
        </svg>
        <input
          type='search'
          aria-label={t('librarySearchLabel')}
          placeholder={t('librarySearchPlaceholder')}
          title={t('librarySearchHint')}
          className='min-w-0 flex-1 bg-transparent text-sm text-ink !outline-none placeholder:text-muted'
          value={typed}
          onChange={(e) => setTyped(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === 'Escape') {
              setTyped('');
              onText('');
            }
          }}
        />
      </label>
      <Toggle checked={favoritesOnly} label={t('libraryFavoritesOnly')} onChange={onFavoritesOnly}>
        <svg
          {...iconProps}
          className={favoritesOnly ? 'text-gold' : ''}
          fill={favoritesOnly ? 'currentColor' : 'none'}
        >
          <path d='M12 4l2.5 5.2 5.5.8-4 4 1 5.7-5-2.7-5 2.7 1-5.7-4-4 5.5-.8z' />
        </svg>
        {t('libraryFavorites')}
      </Toggle>
      {onMissingOnly && (
        <Toggle checked={missingOnly} title={t('libraryMissingHint')} onChange={onMissingOnly}>
          {missingCount === null
            ? t('libraryMissingOnly')
            : t('libraryMissingOnlyCount', { count: missingCount })}
        </Toggle>
      )}
      <select
        aria-label={t('librarySort')}
        className='h-10 cursor-pointer rounded-lg bg-ground !py-0 !pl-3 text-sm font-medium text-ink hover:bg-raised'
        value={sortBy}
        onChange={(e) => onSort(e.target.value)}
      >
        {SORTS.map(([value, label]) => (
          <option key={value} value={value} className='bg-panel text-ink'>
            {t(label)}
          </option>
        ))}
      </select>
      {filtering && (
        <button type='button' className='btn btn-quiet h-10 px-3' onClick={onClear}>
          {t('libraryClearFilters')}
        </button>
      )}
      {onImport && (
        <button type='button' className='btn h-10' onClick={onImport}>
          <svg {...iconProps}>
            <path d='M12 4v11M8 11l4 4 4-4M4 19h16' />
          </svg>
          {t('importButton')}
        </button>
      )}
    </div>
  );
};

export default LibraryToolbar;
