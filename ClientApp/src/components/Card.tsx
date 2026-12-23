import { useTranslation } from 'react-i18next';
import React, { useContext } from 'react';
import { Link } from 'react-router-dom';
import { formatBytes } from '../helpers/utils';
import { postMessage } from '../helpers/messenger';
import { gameLabel } from '../helpers/libraryImport';
import UploadModal from './UploadModal';
import { ModalContext } from '../Contexts';
import {CompressModal} from './CompressModal';
import { useLatestLeagueVersion } from '../integrations/league';
import { useDeadlockHeroIcon } from '../integrations/deadlock';

interface Props {
  game?: string;
  size?: number;
  duration?: number;
  kills?: number;
  assists?: number;
  deaths?: number;
  champion?: string;
  win?: boolean;
  date?: string;
  video?: string;
  videoType?: string;
  folder?: string;
  thumb?: string;
  // the identity in the library; where the video and its picture are, when they are not under "folder"; and what kind of
  // item it is. A reference (external) is a file the library only reads: it can be taken out of the library and nothing else
  id?: string;
  external?: boolean;
  imported?: boolean;
  mediaUrl?: string;
  thumbUrl?: string;
  // not there now (offline: its folder is not reachable; missing: the file is gone from its folder; unreadable): shown with a
  // badge, never opened, and nothing that needs the file is offered
  state?: 'offline' | 'missing' | 'unreadable';
  // takes a reference out of the library (the file is not touched)
  onRemoveReference?: () => void;
  // "Locate...": points a reference that is missing at the file the user chooses. Offered only for a missing reference
  onLocate?: () => void;
  locating?: boolean;
  autoClip?: AutoClipInfo;
  clipInfo?: ClipInfo;
  checked?: boolean;
  favorite?: boolean;
  onChange: (e: React.ChangeEvent<HTMLInputElement>) => void;
}

export const Card: React.FC<Props> = ({
  date = Date.now().toString(),
  game = 'Game Unknown',
  thumb = 'video_thumbnail_placeholder.png',
  size = 0,
  duration = 0,
  kills,
  assists,
  deaths,
  champion,
  win,
  video = '',
  videoType = '',
  folder = '',
  id,
  external,
  imported,
  thumbUrl,
  state,
  onRemoveReference,
  onLocate,
  locating,
  autoClip,
  clipInfo,
  checked,
  favorite,
  onChange,
}) => {
  const { t } = useTranslation();

  const latestLeagueVersion = useLatestLeagueVersion(game);
  const deadlockHeroIcon = useDeadlockHeroIcon(game, champion);

  const modalCtx = useContext(ModalContext);
  const unavailable = state !== undefined;
  const canLocate = state === 'missing' && external === true && onLocate !== undefined;
  // loose equality: win is null in metadata without a result, undefined when absent
  const resultText = win == null ? null : (win ? 'Win' : 'Loss');
  const resultColor = win == null ? null : `text-${win ? 'green' : 'red'}-500`;

  function handleUpload() {
    console.log(`${game} ${video} ${videoType} to upload`);
    var thumb = `${folder}/${game}/.thumbs/${video}`;
    thumb = thumbUrl ?? (thumb.substr(0, thumb.lastIndexOf('.')) + '.jpg' || thumb + '.jpg');

    modalCtx?.setData({
      title: 'Upload',
      context: <UploadModal video={video} game={game} thumb={thumb} />,
      cancel: true,
    });
    modalCtx?.setOpen(true);
  }

  function handleCompress() {
    console.log(`${game} ${video} ${videoType} to compress`);
    var thumb = `${folder}/${game}/.thumbs/${video}`;
    thumb = thumbUrl ?? (thumb.substr(0, thumb.lastIndexOf('.')) + '.jpg' || thumb + '.jpg');

    modalCtx?.setData({
      title: 'Compress',
      context: <CompressModal video={video} game={game} thumb={thumb} />,
      cancel: true,
    });
    modalCtx?.setOpen(true);
  }

  return (
    <div
      className={
        'relative w-full block h-full group rounded-lg border ' +
        (checked ? 'border-2 border-accent' : 'border border-line')
      }
    >
      {favorite && (
        <span aria-label='favorite' title='favorite' className='absolute z-50 left-9 top-1 text-gold text-xl leading-none'>
          ★
        </span>
      )}
      <div className='absolute z-50 w-full flex justify-between'>
        <div className={'m-2 group-hover:opacity-100 ' + (checked ? 'opacity-100' : 'opacity-0')}>
          <input
            tabIndex={-1}
            type='checkbox'
            className='h-4 w-4'
            checked={checked === undefined || checked === false ? false : true}
            onChange={(e) => {
              onChange(e);
            }}
          />
        </div>
        <div className='m-1 mr-2 dropdown' style={{ zIndex: 50 }}>
          <button tabIndex={-1} type='button' className='opacity-0 group-hover:opacity-100'>
            <svg
              xmlns='http://www.w3.org/2000/svg'
              width='16'
              height='16'
              fill='currentColor'
              className='h-6 w-6 text-white'
              viewBox='0 0 16 16'
            >
              <path d='M3 9.5a1.5 1.5 0 1 1 0-3 1.5 1.5 0 0 1 0 3zm5 0a1.5 1.5 0 1 1 0-3 1.5 1.5 0 0 1 0 3zm5 0a1.5 1.5 0 1 1 0-3 1.5 1.5 0 0 1 0 3z' />
            </svg>
          </button>
          <div className='opacity-0 invisible dropdown-menu transition-all duration-300 transform origin-top-right -translate-y-2 scale-95'>
            <div
              className='absolute right-0 w-auto mt-2 origin-top-right menu'
              role='menu'
            >
              {/* compressing writes a file next to the video: not for a file that stays where the user keeps it */}
              {!external && !unavailable && (
                <div
                  className='menu-item'
                  onClick={() => {
                    handleCompress();
                  }}
                >
                  {t('componentsCardItem01')}
                </div>
              )}
              {/* there is no file to show while it is not there */}
              {!unavailable && (
                <div
                  className='menu-item'
                  onClick={() => {
                    // by identity when the library knows the video: where a reference is, the interface does not say
                    if (id) postMessage('LibraryShowInFolder', { id });
                    else postMessage('ShowInFolder', { filePath: `${game}/${video}` });
                  }}
                >
                  {t('componentsCardItem02')}
                </div>
              )}
              {canLocate && (
                <div
                  className='menu-item'
                  onClick={() => !locating && onLocate?.()}
                >
                  {t('libraryRelinkAction')}
                </div>
              )}
              {external ? (
                // the file is not deleted from here, only the library forgets it
                <div
                  className='menu-item'
                  onClick={() => onRemoveReference?.()}
                >
                  {t('libraryRemoveFromLibrary')}
                </div>
              ) : (
                !unavailable && (
                  <div
                    className='menu-item'
                    onClick={() => {
                      postMessage('Delete', { filePaths: [`${game}/${video}`] });
                    }}
                  >
                    {t('componentsCardItem03')}
                  </div>
                )
              )}
              {videoType === 'Clips' && !external && !unavailable && (
                <div
                  className='menu-item'
                  onClick={() => {
                    handleUpload();
                  }}
                >
                  {t('componentsCardItem04')}
                </div>
              )}
            </div>
          </div>
        </div>
      </div>
      {canLocate && (
        // outside the link: a button inside it would also open the (absent) video. Always visible: the menu shows on hover only
        <div className='absolute z-50 w-full flex justify-center' style={{ top: '35%' }}>
          <button
            type='button'
            className='px-3 py-1 rounded bg-accent text-on-accent text-xs disabled:opacity-60'
            disabled={locating}
            onClick={() => onLocate?.()}
          >
            {t('libraryRelinkAction')}
          </button>
        </div>
      )}
      <Link
        className={'rounded-lg' + (unavailable ? ' opacity-60' : '')}
        aria-disabled={unavailable ? true : undefined}
        data-state={state}
        to={{
          pathname: `/player/${encodeURIComponent(game)}/${encodeURIComponent(video)}/${videoType}`,
          // two files with the same name in two folders are two videos: the player finds the one that was clicked by its id
          search: id ? `?id=${encodeURIComponent(id)}` : '',
        }}
        onClick={(e) => {
          // a file that is not there is not opened (the player would be given an address that leads nowhere)
          if (unavailable) e.preventDefault();
          else console.log(folder);
        }}
      >
        <div className='relative text-white w-full rounded-t-lg object-cover overflow-hidden items-center'>
          <span
            className='absolute z-40 bottom-1 right-1 py-0.5 px-2 rounded-full text-xs font-normal'
            style={{ backgroundColor: `rgba(0, 0, 0, 0.5)` }}
          >
            {duration > 3600
              ? new Date(duration * 1000).toISOString().substr(11, 8).replace(/^0+/, '')
              : new Date(duration * 1000).toISOString().substring(14, 19)}
          </span>
          {autoClip && (
            <span
              className={`absolute z-40 bottom-1 left-1 py-0.5 px-2 rounded-full text-xs font-normal ${autoClip.shortened ? 'text-gold' : ''}`}
              style={{ backgroundColor: `rgba(0, 0, 0, 0.5)` }}
              title={
                autoClip.shortened
                  ? t('componentsCardItem06', { requested: autoClip.requestedBefore + autoClip.requestedAfter, actual: Math.round(autoClip.actualLength) })
                  : undefined
              }
            >
              {autoClip.shortened ? t('componentsCardItem07') : t('componentsCardItem05')}
            </span>
          )}
          {clipInfo && (clipInfo.shortened || clipInfo.trimFailed) && (
            <span
              className='absolute z-40 bottom-8 left-1 py-0.5 px-2 rounded-full text-xs font-normal text-gold'
              style={{ backgroundColor: `rgba(0, 0, 0, 0.5)` }}
              title={
                clipInfo.trimFailed
                  ? t('stage2CardTrimFailedHint')
                  : t('stage2CardShortHint', { requested: Math.round(clipInfo.requestedSeconds), actual: Math.round(clipInfo.actualSeconds) })
              }
            >
              {clipInfo.trimFailed ? t('stage2CardTrimFailed') : t('stage2CardShort')}
            </span>
          )}
          {game === 'League of Legends' &&
            videoType === 'Sessions' &&
            champion &&
            champion !== 'TFTChampion' && (
              <span className='absolute z-40 bottom-1 left-1 text-xs font-normal flex items-center'>
                  <img
                    className='border border-black -mr-4 z-40 rounded-full'
                    src={`https://ddragon.leagueoflegends.com/cdn/${latestLeagueVersion}/img/champion/${champion}.png`}
                    style={{ width: '20px' }}
                    alt={champion}
                  />
                <p
                  className='py-0.5 pl-5 rounded-full p-2'
                  style={{ backgroundColor: `rgba(0, 0, 0, 0.5)` }}
                >
                  {`${kills}/${deaths}/${assists}`}
                  {resultText && ' - '}
                  {resultText && <span className={`font-bold ${resultColor}`}>{resultText}</span>}
                </p>
              </span>
            )}
          {game === 'Deadlock' && videoType === 'Sessions' && champion && (
            <span className='absolute z-40 bottom-1 left-1 text-xs font-normal flex items-center'>
              {deadlockHeroIcon && (
                <img
                  className='border border-black -mr-4 z-40 rounded-full'
                  src={deadlockHeroIcon}
                  style={{ width: '20px' }}
                  alt={champion}
                />
              )}
              <p
                className={'py-0.5 rounded-full p-2' + (deadlockHeroIcon ? ' pl-5' : '')}
                style={{ backgroundColor: `rgba(0, 0, 0, 0.5)` }}
              >
                {`${kills}/${deaths}/${assists}`}
                {resultText && ' - '}
                {resultText && <span className={`font-bold ${resultColor}`}>{resultText}</span>}
              </p>
            </span>
          )}
          <div className='absolute z-30 w-full h-full bg-black opacity-0 group-hover:opacity-50' />
          {thumbUrl ? (
            <img className='absolute z-20 w-full' alt='' src={thumbUrl} />
          ) : (
            thumb && <img className='absolute z-20 w-full' alt='' src={`${folder}/${encodeURIComponent(game)}/.thumbs/${thumb}`} />
          )}
          <img className='relative z-10 w-full' alt='' src={'video_thumbnail_placeholder.png'} />
        </div>
        <div className='bg-panel text-ink w-full rounded-b-lg p-4 text-xs font-medium'>
          {gameLabel(t, game)}
          {state && (
            <span
              className='ml-2 py-0.5 px-2 rounded-full border border-warn text-warn font-normal'
              title={t(`libraryState_${state}_hint`)}
            >
              {t(`libraryState_${state}`)}
            </span>
          )}
          {imported && (
            <span
              className='ml-2 py-0.5 px-2 rounded-full border border-line font-normal'
              title={external ? t('libraryLinkedHint') : undefined}
            >
              {external ? t('libraryLinked') : t('libraryImported')}
            </span>
          )}
          <p className='text-muted font-light'>
            {new Date(date).toLocaleDateString()} |{' '}
            {new Date(date).toLocaleTimeString([], {
              hour: '2-digit',
              minute: '2-digit',
            })}{' '}
            | {formatBytes(size)}
          </p>
        </div>
      </Link>
    </div>
  );
};

export default Card;
