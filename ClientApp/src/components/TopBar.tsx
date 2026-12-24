import React, { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Link, useLocation } from 'react-router-dom';

import Logo from '../logo.svg?react';
import { postMessage } from '../helpers/messenger';
import { secondsToHHMMSS } from '../helpers/utils';

export interface Recording {
  game: string;
  seconds: number;
}

interface Props {
  // null while nothing is being recorded
  recording: Recording | null;
  showScreenshots: boolean;
  onRecentLinks: () => void;
}

// the tab a page belongs to: a video that is open belongs to the list it was opened from
export function activeTab(pathname: string): string | null {
  const [page, ...rest] = pathname.split('/').filter(Boolean);
  if (page === undefined) return '/';
  if (page === 'player') return rest[rest.length - 1] === 'Clips' ? '/clips' : '/';
  return ['clips', 'screenshots', 'editor', 'settings'].includes(page) ? `/${page}` : null;
}

// a stop that the application did not carry out can be asked for again after this
const STOP_RETRY_MS = 10000;

const iconProps = {
  'aria-hidden': true,
  width: 20,
  height: 20,
  viewBox: '0 0 24 24',
  fill: 'none',
  stroke: 'currentColor',
  strokeWidth: 1.75,
  strokeLinecap: 'round',
  strokeLinejoin: 'round',
} as const;

const iconButton =
  'flex h-11 w-11 flex-none items-center justify-center rounded-lg text-muted transition-colors hover:bg-raised hover:text-ink disabled:opacity-40';

export const TopBar: React.FC<Props> = ({ recording, showScreenshots, onRecentLinks }) => {
  const { t } = useTranslation();
  const active = activeTab(useLocation().pathname);
  const [stopping, setStopping] = useState(false);
  const isRecording = recording !== null;

  useEffect(() => {
    if (!stopping) return;
    if (!isRecording) {
      setStopping(false);
      return;
    }
    const timer = setTimeout(() => setStopping(false), STOP_RETRY_MS);
    return () => clearTimeout(timer);
  }, [stopping, isRecording]);

  const tabs = [
    { to: '/', label: t('menuItem01') },
    { to: '/clips', label: t('menuItem02') },
    ...(showScreenshots ? [{ to: '/screenshots', label: t('menuItemScreenshots') }] : []),
    { to: '/editor', label: t('menuItemEditor') },
  ];

  return (
    <header className='flex h-14 flex-none items-center border-b border-line bg-panel pl-6 pr-3 text-sm font-normal text-ink'>
      <Link to='/' className='flex flex-none items-center gap-2.5 pr-6'>
        <Logo aria-hidden className='h-[26px] w-[26px]' />
        <span
          className='hidden text-[19px] font-bold tracking-tight md:inline'
          style={{ fontStretch: '112%' }}
        >
          ReClutch
        </span>
      </Link>
      <nav aria-label={t('menuMain')} className='flex h-full flex-none'>
        {tabs.map(({ to, label }) => (
          <Link
            key={to}
            to={to}
            aria-current={active === to ? 'page' : undefined}
            className={`flex items-center px-4 text-[15px] transition-colors ${
              active === to
                ? 'font-semibold text-ink shadow-[inset_0_-3px_0_rgb(var(--accent))]'
                : 'text-muted hover:text-ink'
            }`}
          >
            {label}
          </Link>
        ))}
      </nav>
      <div className='ml-auto flex min-w-0 items-center gap-1 pl-4'>
        {recording ? (
          <>
            <span className='h-2.5 w-2.5 flex-none rounded-full bg-accent' />
            <span className='flex min-w-0 gap-2 pl-1 pr-1'>
              <span className='hidden flex-none font-semibold sm:inline'>{t('recordingNow')}</span>
              <span className='truncate text-muted' title={recording.game}>
                {recording.game}
              </span>
              <span className='flex-none text-muted'>{secondsToHHMMSS(recording.seconds)}</span>
            </span>
            <button
              type='button'
              className={iconButton}
              aria-label={t('recordingStop')}
              title={t('recordingStop')}
              disabled={stopping}
              onClick={() => {
                setStopping(true);
                postMessage('StopRecording');
              }}
            >
              <svg {...iconProps}>
                <rect x='7' y='7' width='10' height='10' rx='1.5' fill='currentColor' />
              </svg>
            </button>
          </>
        ) : (
          <span className='truncate pr-2 text-muted'>{t('recordingIdle')}</span>
        )}
        <span className='mx-2 h-6 w-px flex-none bg-line' />
        <button
          type='button'
          className={iconButton}
          aria-label={t('menuTitle02')}
          title={t('menuTitle02')}
          onClick={onRecentLinks}
        >
          <svg {...iconProps}>
            <path d='M10 14a4 4 0 0 0 6 .4l3-3a4 4 0 0 0-5.7-5.7l-1.3 1.3M14 10a4 4 0 0 0-6-.4l-3 3a4 4 0 0 0 5.7 5.7l1.3-1.3' />
          </svg>
        </button>
        <Link
          to='/settings/General'
          className={`${iconButton} ${active === '/settings' ? 'bg-raised !text-ink' : ''}`}
          aria-current={active === '/settings' ? 'page' : undefined}
          aria-label={t('menuTitle03')}
          title={t('menuTitle03')}
        >
          <svg {...iconProps}>
            <path d='M4 7h9M19 7h1M4 17h1M11 17h9' />
            <circle cx='16' cy='7' r='2.5' />
            <circle cx='8' cy='17' r='2.5' />
          </svg>
        </Link>
      </div>
    </header>
  );
};

export default TopBar;
