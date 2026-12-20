import React, { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';

interface Props {
  text: string;
  favoritesOnly: boolean;
  filtering: boolean;
  onText: (text: string) => void;
  onFavoritesOnly: (value: boolean) => void;
  onClear: () => void;
  // opens the import dialog
  onImport?: () => void;
  debounceMs?: number;
}

// the search box and the filters of the library. What is typed is sent after a pause, not on every key
export const LibraryToolbar: React.FC<Props> = ({ text, favoritesOnly, filtering, onText, onFavoritesOnly, onClear, onImport, debounceMs = 200 }) => {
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
    <div className='flex flex-row items-center gap-4 pt-3' role='search'>
      <input
        type='search'
        aria-label={t('librarySearchLabel')}
        placeholder={t('librarySearchPlaceholder')}
        className='w-72 px-3 py-1 rounded border border-gray-400 bg-transparent'
        value={typed}
        onChange={(e) => setTyped(e.target.value)}
        onKeyDown={(e) => {
          if (e.key === 'Escape') {
            setTyped('');
            onText('');
          }
        }}
      />
      <label className='flex items-center gap-2 cursor-pointer'>
        <input type='checkbox' checked={favoritesOnly} onChange={(e) => onFavoritesOnly(e.target.checked)} />
        {t('libraryFavoritesOnly')}
      </label>
      {onImport && (
        <button type='button' className='underline' onClick={onImport}>
          {t('importButton')}
        </button>
      )}
      {filtering && (
        <button type='button' className='underline' onClick={onClear}>
          {t('libraryClearFilters')}
        </button>
      )}
    </div>
  );
};

export default LibraryToolbar;
