import React from 'react';
import { useTranslation } from 'react-i18next';
import type { LibraryFacets } from '../helpers/library';

interface Props {
  years: LibraryFacets['years'] | undefined;
  selected: { year: number; month: number } | null;
  onSelect: (value: { year: number; month: number } | null) => void;
}

// the years and months that have something, with how many, newest first. Choosing one narrows the library to it; choosing it
// again goes back to all
export const TimelineRail: React.FC<Props> = ({ years, selected, onSelect }) => {
  const { t, i18n } = useTranslation();
  const entries = Object.keys(years ?? {}).sort((a, b) => Number(b) - Number(a));
  if (entries.length === 0) return null;
  const monthName = (month: number) =>
    new Intl.DateTimeFormat(i18n.language, { month: 'short' }).format(new Date(2000, month - 1, 1));

  return (
    <nav aria-label={t('libraryTimeline')} className='flex flex-col gap-1 pt-3 text-sm'>
      {entries.map((year) => (
        <div key={year} className='flex flex-row flex-wrap items-center gap-2'>
          <span className='font-semibold w-12'>{year}</span>
          {Object.keys(years![year])
            .map(Number)
            .sort((a, b) => b - a)
            .map((month) => {
              const active = selected?.year === Number(year) && selected.month === month;
              return (
                <button
                  key={month}
                  type='button'
                  aria-pressed={active}
                  className={`px-2 rounded border ${
                    active ? 'bg-pressed text-ink' : 'border-line'
                  }`}
                  onClick={() => onSelect(active ? null : { year: Number(year), month })}
                >
                  {monthName(month)} ({years![year][String(month)]})
                </button>
              );
            })}
        </div>
      ))}
    </nav>
  );
};

export default TimelineRail;
