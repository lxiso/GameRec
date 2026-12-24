import React, { useContext } from 'react';
import { useTranslation } from 'react-i18next';

import { ModalContext } from '../Contexts';
import { postMessage } from '../helpers/messenger';
import { formatBytes } from '../helpers/utils';
import { CardCheckbox, CardPicture, CardTag } from './CardParts';

interface Props {
  game: string;
  fileName: string;
  folder: string;
  thumb: string;
  date: string;
  size: number;
  width?: number;
  height?: number;
  checked?: boolean;
  // not there now (offline, missing, unreadable): shown with a badge, never opened, and nothing that needs the file is offered.
  // A reference (external) can only be taken out of the library
  state?: 'offline' | 'missing' | 'unreadable';
  external?: boolean;
  mediaUrl?: string;
  thumbUrl?: string;
  // the list is under the days: the hour is enough
  byDay?: boolean;
  onRemoveReference?: () => void;
  onChange: (e: React.ChangeEvent<HTMLInputElement>) => void;
}

// a screenshot of the library. It is not a video: there is no player for it, the picture opens in the
// window of the app and the thumbnail (a small jpg next to its metadata) is what the grid decodes
export const ScreenshotCard: React.FC<Props> = ({
  game,
  fileName,
  folder,
  thumb,
  date,
  size,
  width,
  height,
  checked,
  state,
  external,
  mediaUrl,
  thumbUrl,
  byDay = false,
  onRemoveReference,
  onChange,
}) => {
  const { t, i18n } = useTranslation();
  const modalCtx = useContext(ModalContext);
  const unavailable = state !== undefined;
  const image = mediaUrl ?? `${folder}/${encodeURIComponent(game)}/${encodeURIComponent(fileName)}`;

  function open() {
    // the picture is not where the library looked for it
    if (unavailable) return;
    modalCtx?.setData({
      title: `${game}`,
      context: <img alt={fileName} src={image} className='max-w-full max-h-96 mx-auto' />,
      cancel: true,
    });
    modalCtx?.setOpen(true);
  }

  const recorded = new Date(date);
  const hour = recorded.toLocaleTimeString(i18n.language, { hour: '2-digit', minute: '2-digit' });
  const action = 'rounded-md bg-[#121315]/80 px-2 py-1.5 text-xs text-white hover:bg-[#121315]';

  return (
    <div
      className={
        'group relative h-full rounded-[10px] bg-panel ' +
        (checked ? 'ring-2 ring-accent' : 'ring-1 ring-line/60')
      }
      data-testid='screenshot-card'
    >
      <CardCheckbox label={fileName} checked={checked === true} onChange={onChange} />
      <div className='absolute right-2 top-2 z-40 flex gap-1 opacity-0 group-focus-within:opacity-100 group-hover:opacity-100'>
        {!unavailable && (
          <button
            type='button'
            className={action}
            onClick={() => postMessage('ShowInFolder', { filePath: `${game}/${fileName}` })}
          >
            {t('componentsCardItem02')}
          </button>
        )}
        {external ? (
          // the file is not deleted from here, only the library forgets it
          <button type='button' className={action} onClick={() => onRemoveReference?.()}>
            {t('libraryRemoveFromLibrary')}
          </button>
        ) : (
          !unavailable && (
            <button
              type='button'
              className={action}
              onClick={() => postMessage('Delete', { filePaths: [`${game}/${fileName}`] })}
            >
              {t('componentsCardItem03')}
            </button>
          )
        )}
      </div>
      <div
        className={unavailable ? 'opacity-60' : 'cursor-pointer'}
        aria-disabled={unavailable ? true : undefined}
        data-state={state}
        onClick={open}
      >
        <CardPicture
          src={
            thumbUrl ??
            (thumb ? `${folder}/${encodeURIComponent(game)}/.thumbs/${thumb}` : undefined)
          }
        >
          {width && height ? (
            <span className='absolute bottom-2 right-2'>
              <CardTag>
                {width}x{height}
              </CardTag>
            </span>
          ) : null}
        </CardPicture>
        <div className='px-3.5 pb-3 pt-2 text-[13px] leading-5 text-ink'>
          <div className='flex items-center gap-2 text-[15px]'>
            <span className='min-w-0 flex-auto truncate font-semibold'>{game}</span>
            <span
              className='flex-none text-sm text-muted'
              title={`${recorded.toLocaleDateString(i18n.language)} ${hour}`}
            >
              {byDay ? hour : recorded.toLocaleDateString(i18n.language)}
            </span>
          </div>
          <div className='flex justify-between gap-3 text-muted'>
            {state ? (
              <span
                className='rounded-full border border-warn px-2 text-xs leading-4 text-warn'
                title={t(`libraryState_${state}_hint`)}
              >
                {t(`libraryState_${state}`)}
              </span>
            ) : (
              <span />
            )}
            <span className='flex-none'>{formatBytes(size)}</span>
          </div>
        </div>
      </div>
    </div>
  );
};

export default ScreenshotCard;
