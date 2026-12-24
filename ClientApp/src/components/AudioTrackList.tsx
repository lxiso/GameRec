import { useTranslation } from 'react-i18next';
import { AudioStream, StreamsStatus, streamsErrorKey, trackName } from '../helpers/libraryStreams';
import { AUDIO_FORMATS, AudioFormat } from '../helpers/libraryExport';
import { PreviewStatus, previewErrorKey } from '../helpers/libraryPreview';
import { secondsToHHMMSS } from '../helpers/utils';
import { IconButton } from './Icon';

// the track the user listens to in the player instead of the video's own sound (apart from the tracks a save keeps)
export interface PreviewControl {
  track: number | null;
  status: PreviewStatus;
  code: string | null;
  onSelect: (index: number | null) => void;
  onRetry: () => void;
}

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
  // the format of a track taken out as a file, and the track to take (by the index the host gave)
  format: AudioFormat;
  onFormat: (format: AudioFormat) => void;
  onExtract: (index: number) => void;
  // how many cuts the extraction follows (none: the whole video)
  cutCount: number;
  preview?: PreviewControl;
}

// The audio streams of the video and which of them a video export keeps (all by default, none is a video without audio), and the
// button that takes one of them out as an audio file. What is said of a failure is by its code. Nothing is shown for a video the page cannot name to the host.
export const AudioTrackList: React.FC<Props> = ({
  status,
  code,
  streams,
  selected,
  muted,
  disabled,
  onToggle,
  onAll,
  onNone,
  onRetry,
  format,
  onFormat,
  onExtract,
  cutCount,
  preview,
}) => {
  const { t } = useTranslation();
  if (status === 'idle') return null;
  const button = 'btn btn-quiet px-2 py-1 text-[13px]';
  const box = 'text-[13px] text-ink';

  if (status === 'loading') {
    return (
      <div role='status' data-testid='audio-tracks' className={box}>
        {t('audioTracksLoading')}
      </div>
    );
  }
  if (status === 'failed') {
    return (
      <div role='alert' data-testid='audio-tracks' className={`${box} text-danger`}>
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
        <h2 className='text-[15px] font-semibold' title={t('audioTracksTitle')}>
          {t('playerAudio')}
        </h2>
        <span className='flex'>
          <button
            type='button'
            className={button}
            disabled={disabled || selected.length === streams.length}
            onClick={onAll}
          >
            {t('audioTracksAll')}
          </button>
          <button type='button' className={button} disabled={disabled || muted} onClick={onNone}>
            {t('audioTracksMute')}
          </button>
        </span>
      </div>
      <ul className='mt-1'>
        {streams.map((s) => {
          const name = trackName(s, t);
          const channels =
            s.channels === 1
              ? t('audioChannelsMono')
              : s.channels === 2
                ? t('audioChannelsStereo')
                : s.channels
                  ? t('audioChannelsN', { count: s.channels })
                  : null;
          const details = [
            s.codec,
            channels,
            s.durationSec != null ? secondsToHHMMSS(s.durationSec) : null,
          ]
            .filter(Boolean)
            .join(' · ');
          return (
            <li key={s.index} className='flex min-h-[44px] items-center'>
              <label className='flex min-w-0 flex-1 cursor-pointer items-center gap-3 py-1'>
                <input
                  type='checkbox'
                  className='h-4 w-4 flex-none'
                  data-testid={`audio-track-${s.index}`}
                  checked={selected.includes(s.index)}
                  disabled={disabled}
                  onChange={() => onToggle(s.index)}
                />
                <span className='min-w-0'>
                  <span className='block text-sm'>{name}</span>
                  {details && <span className='block text-muted'>{details}</span>}
                </span>
              </label>
              {preview && (
                <IconButton
                  icon={preview.track === s.index ? 'stop' : 'listen'}
                  data-testid={`audio-preview-${s.index}`}
                  className='text-muted aria-pressed:text-ink'
                  aria-pressed={preview.track === s.index}
                  label={t('audioPreviewTrack', { name })}
                  onClick={() => preview.onSelect(preview.track === s.index ? null : s.index)}
                />
              )}
              <IconButton
                icon='download'
                data-testid={`audio-extract-${s.index}`}
                className='text-muted'
                disabled={disabled}
                label={t('audioExtractTrack', { name })}
                onClick={() => onExtract(s.index)}
              />
            </li>
          );
        })}
      </ul>
      {preview && preview.track != null && (
        <div
          data-testid='audio-preview-status'
          role={preview.status === 'failed' ? 'alert' : 'status'}
          className={preview.status === 'failed' ? 'mt-1 text-danger' : 'mt-1 text-muted'}
        >
          <span>
            {preview.status === 'failed'
              ? t(previewErrorKey(preview.code))
              : preview.status === 'ready'
                ? t('audioPreviewPlaying', {
                    name: trackName(
                      streams.find((s) => s.index === preview.track) ?? {
                        index: preview.track,
                        codec: null,
                        channels: null,
                        title: null,
                        durationSec: null,
                      },
                      t,
                    ),
                  })
                : t('audioPreviewPreparing')}
          </span>
          {preview.status === 'failed' && (
            <button
              type='button'
              data-testid='audio-preview-retry'
              className={button}
              onClick={preview.onRetry}
            >
              {t('audioPreviewRetry')}
            </button>
          )}
          <button
            type='button'
            data-testid='audio-preview-off'
            className={button}
            onClick={() => preview.onSelect(null)}
          >
            {t('audioPreviewOff')}
          </button>
        </div>
      )}
      <p data-testid='audio-tracks-note' className={muted ? 'mt-1 text-danger' : 'mt-1 text-muted'}>
        {muted
          ? t('audioTracksMutedNote')
          : t('audioTracksExportNote', { count: selected.length, total: streams.length })}
      </p>
      <details className='mt-2'>
        <summary className='cursor-pointer text-muted hover:text-ink'>
          {t('playerExtractOptions')}
        </summary>
        <div className='mt-2 flex items-center justify-between gap-2'>
          <label htmlFor='audio-extract-format'>{t('audioExtractFormat')}</label>
          <select
            id='audio-extract-format'
            data-testid='audio-extract-format'
            className='field !py-1.5 pl-2'
            value={format}
            disabled={disabled}
            onChange={(e) => onFormat(e.target.value as AudioFormat)}
          >
            {AUDIO_FORMATS.map((f) => (
              <option key={f} value={f}>
                {t(`audioFormat_${f}`)}
              </option>
            ))}
          </select>
        </div>
        <p data-testid='audio-extract-note' className='mt-1 text-muted'>
          {cutCount > 0
            ? t('audioExtractNoteCuts', { count: cutCount })
            : t('audioExtractNoteFull')}
        </p>
      </details>
    </div>
  );
};

export default AudioTrackList;
