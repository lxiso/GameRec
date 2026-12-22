import React, { useContext } from 'react';
import { useTranslation } from 'react-i18next';

import { ModalContext } from '../Contexts';
import { postMessage } from '../helpers/messenger';
import { formatBytes } from '../helpers/utils';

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
  onRemoveReference?: () => void;
  onChange: (e: React.ChangeEvent<HTMLInputElement>) => void;
}

// a screenshot of the library. It is not a video: there is no player for it, the picture opens in the
// window of the app and the thumbnail (a small jpg next to its metadata) is what the grid decodes
export const ScreenshotCard: React.FC<Props> = ({ game, fileName, folder, thumb, date, size, width, height, checked, state, external, mediaUrl, thumbUrl, onRemoveReference, onChange }) => {
  const { t } = useTranslation();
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

  return (
    <div
      className={'relative w-full block h-full group rounded-lg border ' + (checked ? 'border-2 border-blue-500' : 'border border-gray-500')}
      data-testid='screenshot-card'
    >
      <div className='absolute z-50 w-full flex justify-between'>
        <div className={'m-2 group-hover:opacity-100 ' + (checked ? 'opacity-100' : 'opacity-0')}>
          <input tabIndex={-1} type='checkbox' aria-label={fileName} className='h-4 w-4' checked={checked === true} onChange={onChange} />
        </div>
        <div className='m-1 mr-2 flex gap-2 text-xs text-white opacity-0 group-hover:opacity-100'>
          {!unavailable && (
            <button type='button' onClick={() => postMessage('ShowInFolder', { filePath: `${game}/${fileName}` })}>
              {t('componentsCardItem02')}
            </button>
          )}
          {external ? (
            // the file is not deleted from here, only the library forgets it
            <button type='button' onClick={() => onRemoveReference?.()}>
              {t('libraryRemoveFromLibrary')}
            </button>
          ) : (
            !unavailable && (
              <button type='button' onClick={() => postMessage('Delete', { filePaths: [`${game}/${fileName}`] })}>
                {t('componentsCardItem03')}
              </button>
            )
          )}
        </div>
      </div>
      <div
        className={unavailable ? 'opacity-60' : 'cursor-pointer'}
        aria-disabled={unavailable ? true : undefined}
        data-state={state}
        onClick={open}
      >
        <div className='relative text-white w-full rounded-t-lg overflow-hidden items-center'>
          {width && height ? (
            <span className='absolute z-40 bottom-1 right-1 py-0.5 px-2 rounded-full text-xs font-normal' style={{ backgroundColor: 'rgba(0, 0, 0, 0.5)' }}>
              {width}x{height}
            </span>
          ) : null}
          {thumbUrl ? (
            <img className='absolute z-20 w-full' alt='' src={thumbUrl} />
          ) : (
            thumb && <img className='absolute z-20 w-full' alt='' src={`${folder}/${encodeURIComponent(game)}/.thumbs/${thumb}`} />
          )}
          <img className='relative z-10 w-full' alt='' src={'video_thumbnail_placeholder.png'} />
        </div>
        <div className='bg-white dark:bg-gray-900 text-gray-800 dark:text-white w-full rounded-b-lg p-4 text-xs font-medium'>
          {game}
          {state && (
            <span className='ml-2 py-0.5 px-2 rounded-full border border-yellow-600 text-yellow-600 font-normal' title={t(`libraryState_${state}_hint`)}>
              {t(`libraryState_${state}`)}
            </span>
          )}
          <p className='text-gray-700 dark:text-gray-400 font-light'>
            {new Date(date).toLocaleDateString()} | {new Date(date).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })} | {formatBytes(size)}
          </p>
        </div>
      </div>
    </div>
  );
};

export default ScreenshotCard;
