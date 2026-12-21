import { useTranslation } from 'react-i18next';
import { AudioStream, StreamsStatus, streamsErrorKey } from '../helpers/libraryStreams';
import { secondsToHHMMSS } from '../helpers/utils';

interface Props {
  status: StreamsStatus;
  code: string | null;
  streams: AudioStream[];
  // the indexes a video export keeps
  selected: number[];
  muted: boolean;
  disabled: boolean;
  onToggle: (index: number) => void;
  onAll: () => void;
  onNone: () => void;
  onRetry: () => void;
}

// The audio streams of the video and which of them a video export keeps (all by default, none is a video without audio). What is
// said of a failure is by its code. Nothing is shown for a video the page cannot name to the host.
export const AudioTrackList: React.FC<Props> = ({ status, code, streams, selected, muted, disabled, onToggle, onAll, onNone, onRetry }) => {
  const { t } = useTranslation();
  if (status === 'idle') return null;
  const button = 'ml-2 rounded px-2 py-1 hover:bg-gray-200 disabled:opacity-50';
  const box = 'mx-auto my-2 max-w-xl rounded-lg border-2 bg-white px-4 py-2 text-sm text-gray-700';

  if (status === 'loading') {
    return (
      <div role='status' data-testid='audio-tracks' className={box}>
        {t('audioTracksLoading')}
      </div>
    );
  }
  if (status === 'failed') {
    return (
      <div role='alert' data-testid='audio-tracks' className={`${box} border-red-400`}>
        <div className='flex items-center justify-between'>
          <span>{t(streamsErrorKey(code))}</span>
          <button type='button' className={button} onClick={onRetry}>
            {t('audioTracksRetry')}
          </button>
        </div>
      </div>
    );
  }
  if (streams.length === 0) {
    return (
      <div data-testid='audio-tracks' className={box}>
        {t('audioTracksNone')}
      </div>
    );
  }
  return (
    <div data-testid='audio-tracks' className={box}>
      <div className='flex items-center justify-between'>
        <span className='font-medium'>{t('audioTracksTitle')}</span>
        <span>
          <button type='button' className={button} disabled={disabled || selected.length === streams.length} onClick={onAll}>
            {t('audioTracksAll')}
          </button>
          <button type='button' className={button} disabled={disabled || muted} onClick={onNone}>
            {t('audioTracksMute')}
          </button>
        </span>
      </div>
      <ul className='mt-1'>
        {streams.map((s) => {
          const name = s.title ?? t('audioTrackN', { n: s.index + 1 });
          const channels = s.channels === 1 ? t('audioChannelsMono') : s.channels === 2 ? t('audioChannelsStereo') : s.channels ? t('audioChannelsN', { count: s.channels }) : null;
          const details = [s.codec, channels, s.durationSec != null ? secondsToHHMMSS(s.durationSec) : null].filter(Boolean).join(' · ');
          return (
            <li key={s.index}>
              <label className='flex items-center gap-2'>
                <input
                  type='checkbox'
                  data-testid={`audio-track-${s.index}`}
                  checked={selected.includes(s.index)}
                  disabled={disabled}
                  onChange={() => onToggle(s.index)}
                />
                <span>{name}</span>
                {details && <span className='text-gray-500'>{details}</span>}
              </label>
            </li>
          );
        })}
      </ul>
      <p data-testid='audio-tracks-note' className={muted ? 'mt-1 text-red-600' : 'mt-1 text-gray-500'}>
        {muted ? t('audioTracksMutedNote') : t('audioTracksExportNote', { count: selected.length, total: streams.length })}
      </p>
    </div>
  );
};

export default AudioTrackList;
