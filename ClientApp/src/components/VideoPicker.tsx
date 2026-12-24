import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { LibraryItem, useLibraryQuery } from '../helpers/library';
import { gameLabel } from '../helpers/libraryImport';
import { MIN_CLIP_SEC, clock } from '../helpers/montage';
import { pictureAddress } from '../helpers/montageSession';
import { Icon, IconButton } from './Icon';
import { Segmented } from './MontageControls';

interface Props {
  className: string;
  // the montage takes no more
  full: boolean;
  refreshKey: unknown;
  onPick: (item: LibraryItem) => void;
  onClose: () => void;
}

// The videos of the library, to put in the montage
export const VideoPicker: React.FC<Props> = ({ className, full, refreshKey, onPick, onClose }) => {
  const { t, i18n } = useTranslation();
  const [tab, setTab] = useState('Sessions');
  const [text, setText] = useState('');
  const query = useLibraryQuery(
    { tab, game: 'All Games', sortBy: 'Latest', text, favoritesOnly: false, month: null },
    refreshKey,
    60,
    { states: ['ok'], idPrefix: 'e' },
  );
  const when = (item: LibraryItem) =>
    item.capturedAt
      ? new Intl.DateTimeFormat(i18n.language, {
          day: 'numeric',
          month: 'numeric',
          hour: 'numeric',
          minute: '2-digit',
        }).format(new Date(item.capturedAt))
      : '';

  return (
    <section aria-label={t('editorLibrary')} className={`flex-col gap-3 bg-panel p-4 ${className}`}>
      <div className='flex items-center justify-between'>
        <h2 className='text-[15px] font-semibold'>{t('editorLibrary')}</h2>
        <IconButton
          icon='close'
          label={t('editorClose')}
          className='-my-2 lg:hidden'
          onClick={onClose}
        />
      </div>
      <Segmented
        label={t('editorLibrary')}
        value={tab}
        options={[
          ['Sessions', t('menuItem01')],
          ['Clips', t('menuItem02')],
        ]}
        onChange={setTab}
      />
      <input
        type='search'
        aria-label={t('editorSearch')}
        placeholder={t('editorSearch')}
        className='field'
        value={text}
        onChange={(e) => setText(e.target.value)}
      />
      <ul className='-mx-2 flex min-h-0 flex-1 flex-col overflow-y-auto'>
        {query.items.map((item) => {
          const name = item.title || gameLabel(t, item.game ?? '');
          return (
            <li key={item.id}>
              <button
                type='button'
                title={t('editorAddNamed', { name })}
                className='flex w-full items-center gap-3 rounded-lg p-2 text-left hover:bg-raised disabled:pointer-events-none disabled:opacity-40'
                disabled={full || !((item.durationSec ?? 0) >= MIN_CLIP_SEC)}
                onClick={() => onPick(item)}
              >
                <img
                  alt=''
                  loading='lazy'
                  className='h-11 w-20 flex-none rounded-md bg-black object-cover'
                  src={pictureAddress(item)}
                />
                <span className='min-w-0 flex-1'>
                  <span className='block truncate text-sm font-semibold'>{name}</span>
                  <span className='block truncate text-[13px] text-muted'>
                    {[clock(item.durationSec ?? 0), when(item)].filter(Boolean).join(' · ')}
                  </span>
                </span>
                <span className='text-muted'>
                  <Icon name='plus' />
                </span>
              </button>
            </li>
          );
        })}
        {!query.loading && query.items.length === 0 && (
          <li className='px-2 text-[13px] text-muted'>{t('editorNoVideos')}</li>
        )}
        {query.items.length < query.total && (
          <li className='p-2'>
            <button type='button' className='btn w-full' onClick={query.loadMore}>
              {t('editorMore')}
            </button>
          </li>
        )}
      </ul>
    </section>
  );
};

export default VideoPicker;
