import { useTranslation } from 'react-i18next';
import React, { useContext } from 'react';
import { Link } from 'react-router-dom';
import { formatBytes } from '../helpers/utils';
import { postMessage } from '../helpers/messenger';
import { gameLabel } from '../helpers/libraryImport';
import { momentsOf, tallyOf } from '../helpers/moments';
import MatchLine from './MatchLine';
import { CardCheckbox, CardPicture, CardTag } from './CardParts';
import UploadModal from './UploadModal';
import { ModalContext } from '../Contexts';
import { CompressModal } from './CompressModal';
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
  bookmarks?: { type: unknown; time: number }[];
  // the list is under the days: the hour is enough
  byDay?: boolean;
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
  bookmarks,
  byDay = false,
  onChange,
}) => {
  const { t, i18n } = useTranslation();

  const latestLeagueVersion = useLatestLeagueVersion(game);
  const deadlockHeroIcon = useDeadlockHeroIcon(game, champion);

  const modalCtx = useContext(ModalContext);
  const unavailable = state !== undefined;
  const canLocate = state === 'missing' && external === true && onLocate !== undefined;
  const isMatch = videoType === 'Sessions';
  const moments = momentsOf(bookmarks, duration);
  const tally = tallyOf({ kills, assists, deaths, champion, win }, moments);
  const heroIcon =
    game === 'League of Legends' && champion && champion !== 'TFTChampion'
      ? `https://ddragon.leagueoflegends.com/cdn/${latestLeagueVersion}/img/champion/${champion}.png`
      : game === 'Deadlock' && champion
        ? deadlockHeroIcon
        : null;
  const recorded = new Date(date);
  const hour = recorded.toLocaleTimeString(i18n.language, { hour: '2-digit', minute: '2-digit' });
  // a name the application made from the date says nothing the card does not say already
  const clipName = /^\d{4}_\d\d_\d\d_/.test(video) ? '' : video.replace(/\.[^.]+$/, '');
  const summary = isMatch
    ? [
        ...(tally.kills || tally.deaths || tally.scored
          ? [t('cardKills', { count: tally.kills }), t('cardDeaths', { count: tally.deaths })]
          : []),
      ].join(', ') || (tally.marks ? t('cardMarks', { count: tally.marks }) : '')
    : '';
  // what does not fit in the card
  const details = [
    summary,
    ...(assists ? [t('cardAssists', { count: assists })] : []),
    ...(tally.marks && (tally.kills || tally.deaths || tally.scored)
      ? [t('cardMarks', { count: tally.marks })]
      : []),
  ]
    .filter(Boolean)
    .join(', ');

  function handleUpload() {
    console.log(`${game} ${video} ${videoType} to upload`);
    var thumb = `${folder}/${game}/.thumbs/${video}`;
    thumb = thumbUrl ?? (thumb.substr(0, thumb.lastIndexOf('.')) + '.jpg' || thumb + '.jpg');

    modalCtx?.setData({
      title: t('componentsCardItem04'),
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
      title: t('componentsCardItem01'),
      context: <CompressModal video={video} game={game} thumb={thumb} />,
      cancel: true,
    });
    modalCtx?.setOpen(true);
  }

  return (
    <div
      className={
        'group relative h-full rounded-[10px] bg-panel ' +
        (checked ? 'ring-2 ring-accent' : 'ring-1 ring-line/60')
      }
    >
      <CardCheckbox label={video} checked={checked === true} onChange={onChange} />
      <div className='absolute right-2 top-2 z-40 dropdown'>
        <button
          type='button'
          aria-label={t('cardMenu')}
          title={t('cardMenu')}
          className='flex h-8 w-8 items-center justify-center rounded-md bg-[#121315]/80 text-white opacity-0 focus-visible:opacity-100 group-focus-within:opacity-100 group-hover:opacity-100'
        >
          <svg aria-hidden width='16' height='16' fill='currentColor' viewBox='0 0 16 16'>
            <path d='M3 9.5a1.5 1.5 0 1 1 0-3 1.5 1.5 0 0 1 0 3zm5 0a1.5 1.5 0 1 1 0-3 1.5 1.5 0 0 1 0 3zm5 0a1.5 1.5 0 1 1 0-3 1.5 1.5 0 0 1 0 3z' />
          </svg>
        </button>
        <div className='opacity-0 invisible dropdown-menu transition-all duration-300 transform origin-top-right -translate-y-2 scale-95'>
          <div className='absolute right-0 w-auto mt-2 origin-top-right menu' role='menu'>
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
              <div className='menu-item' onClick={() => !locating && onLocate?.()}>
                {t('libraryRelinkAction')}
              </div>
            )}
            {external ? (
              // the file is not deleted from here, only the library forgets it
              <div className='menu-item' onClick={() => onRemoveReference?.()}>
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
        className={'block rounded-[10px]' + (unavailable ? ' opacity-60' : '')}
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
        <CardPicture
          src={
            thumbUrl ??
            (thumb ? `${folder}/${encodeURIComponent(game)}/.thumbs/${thumb}` : undefined)
          }
          favorite={favorite}
        >
          <span className='absolute bottom-2 left-2 right-16 flex flex-wrap gap-1'>
            {autoClip && (
              <CardTag
                warn={autoClip.shortened}
                title={
                  autoClip.shortened
                    ? t('componentsCardItem06', {
                        requested: autoClip.requestedBefore + autoClip.requestedAfter,
                        actual: Math.round(autoClip.actualLength),
                      })
                    : undefined
                }
              >
                {autoClip.shortened ? t('componentsCardItem07') : t('componentsCardItem05')}
              </CardTag>
            )}
            {clipInfo && (clipInfo.shortened || clipInfo.trimFailed) && (
              <CardTag
                warn
                title={
                  clipInfo.trimFailed
                    ? t('stage2CardTrimFailedHint')
                    : t('stage2CardShortHint', {
                        requested: Math.round(clipInfo.requestedSeconds),
                        actual: Math.round(clipInfo.actualSeconds),
                      })
                }
              >
                {clipInfo.trimFailed ? t('stage2CardTrimFailed') : t('stage2CardShort')}
              </CardTag>
            )}
          </span>
          <span className='absolute bottom-2 right-2'>
            <CardTag>
              {duration >= 3600
                ? new Date(duration * 1000).toISOString().substring(11, 19).replace(/^0/, '')
                : new Date(duration * 1000).toISOString().substring(14, 19)}
            </CardTag>
          </span>
        </CardPicture>
        <div className='px-3.5 pb-3 pt-2 text-[13px] leading-5 text-ink'>
          {isMatch && <MatchLine moments={moments} />}
          <div className='flex items-center gap-2 pt-1 text-[15px]'>
            {isMatch && heroIcon && (
              <img
                className='h-5 w-5 flex-none rounded-full'
                src={heroIcon}
                alt={champion}
                title={champion}
              />
            )}
            <span className='min-w-0 flex-auto truncate font-semibold'>{gameLabel(t, game)}</span>
            <span
              className='flex-none text-sm text-muted'
              title={`${recorded.toLocaleDateString(i18n.language)} ${hour}`}
            >
              {byDay ? hour : recorded.toLocaleDateString(i18n.language)}
            </span>
          </div>
          <div className='flex justify-between gap-3 text-muted'>
            <span className='min-w-0 truncate' title={isMatch ? details : undefined}>
              {/* loose equality: win is null in metadata without a result, undefined when absent */}
              {isMatch && win != null && (
                <span className='text-ink'>{t(win ? 'cardWin' : 'cardLoss')}</span>
              )}
              {isMatch && win != null && summary && ', '}
              {isMatch ? summary || (win == null && t('cardNoMoments')) : clipName}
            </span>
            <span className='flex-none'>{formatBytes(size)}</span>
          </div>
          {(state || imported) && (
            <div className='flex flex-wrap gap-1.5 pt-1.5 text-xs leading-4'>
              {state && (
                <span
                  className='rounded-full border border-warn px-2 py-0.5 text-warn'
                  title={t(`libraryState_${state}_hint`)}
                >
                  {t(`libraryState_${state}`)}
                </span>
              )}
              {imported && (
                <span
                  className='rounded-full border border-line px-2 py-0.5'
                  title={external ? t('libraryLinkedHint') : undefined}
                >
                  {external ? t('libraryLinked') : t('libraryImported')}
                </span>
              )}
            </div>
          )}
        </div>
      </Link>
    </div>
  );
};

export default Card;
