import React from 'react';
import { useTranslation } from 'react-i18next';

import { gameLabel } from '../helpers/libraryImport';

export interface GameEntry {
  name: string;
  // null while the library has not answered
  count: number | null;
  picture?: string;
}

interface Props {
  games: GameEntry[];
  // "All Games" or a game
  selected: string;
  total: number | null;
  onSelect: (game: string) => void;
  children?: React.ReactNode;
}

const row =
  'flex h-11 w-full flex-none items-center gap-2.5 rounded-lg px-1.5 text-left text-sm transition-colors hover:bg-raised aria-pressed:bg-raised aria-pressed:font-semibold';

// the games of the library, one click away. In a narrow window only their pictures are left
export const GameSidebar: React.FC<Props> = ({ games, selected, total, onSelect, children }) => {
  const { t } = useTranslation();
  const entry = (value: string, label: string, count: number | null, picture: React.ReactNode) => (
    <button
      key={value}
      type='button'
      className={row}
      aria-pressed={selected === value}
      title={label}
      onClick={() => onSelect(value)}
    >
      <span className='flex h-8 w-8 flex-none items-center justify-center overflow-hidden rounded-md bg-pressed text-xs font-semibold text-ink'>
        {picture}
      </span>
      <span className='hidden min-w-0 flex-1 truncate md:block'>{label}</span>
      {count !== null && (
        <span className='hidden pr-1.5 font-normal text-muted md:block'>{count}</span>
      )}
    </button>
  );

  return (
    <aside
      aria-label={t('libraryGames')}
      className='flex w-[68px] flex-none flex-col gap-6 overflow-y-auto bg-panel px-3 py-5 md:w-[232px]'
    >
      <div className='flex flex-col gap-0.5'>
        <h2 className='hidden px-1.5 pb-2 text-[15px] font-semibold md:block'>
          {t('libraryGames')}
        </h2>
        {entry(
          'All Games',
          t('libraryAllGames'),
          total,
          <svg
            aria-hidden
            width='18'
            height='18'
            viewBox='0 0 24 24'
            fill='none'
            stroke='currentColor'
            strokeWidth='1.75'
          >
            <rect x='3' y='4' width='7' height='7' rx='1.5' />
            <rect x='14' y='4' width='7' height='7' rx='1.5' />
            <rect x='3' y='14' width='7' height='6' rx='1.5' />
            <rect x='14' y='14' width='7' height='6' rx='1.5' />
          </svg>,
        )}
        {games.map((game) => {
          const label = gameLabel(t, game.name);
          return entry(
            game.name,
            label,
            game.count,
            game.picture ? (
              <img alt='' src={game.picture} className='h-full w-full object-cover' />
            ) : (
              label.trim().charAt(0).toUpperCase()
            ),
          );
        })}
      </div>
      <div className='mt-auto hidden flex-col gap-6 px-1.5 md:flex'>{children}</div>
    </aside>
  );
};

export default GameSidebar;
