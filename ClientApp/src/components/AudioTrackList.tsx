import { useTranslation } from 'react-i18next';
import { AudioStream, StreamsStatus, streamsErrorKey, trackName } from '../helpers/libraryStreams';
import { AUDIO_FORMATS, AudioFormat } from '../helpers/libraryExport';
import { PreviewStatus, previewErrorKey } from '../helpers/libraryPreview';
import { secondsToHHMMSS } from '../helpers/utils';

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
export const AudioTrackList: React.FC<Props> = ({ status, code, streams, selected, muted, disabled, onToggle, onAll, onNone, onRetry, format, onFormat, onExtract, cutCount, preview }) => {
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
          const name = trackName(s, t);
          const channels = s.channels === 1 ? t('audioChannelsMono') : s.channels === 2 ? t('audioChannelsStereo') : s.channels ? t('audioChannelsN', { count: s.channels }) : null;
          const details = [s.codec, channels, s.durationSec != null ? secondsToHHMMSS(s.durationSec) : null].filter(Boolean).join(' · ');
          return (
            <li key={s.index} className='flex items-center justify-between gap-2'>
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
              {preview && (
                <button
                  type='button'
                  data-testid={`audio-preview-${s.index}`}
                  className={button}
                  aria-pressed={preview.track === s.index}
                  aria-label={t('audioPreviewTrack', { name })}
                  onClick={() => preview.onSelect(preview.track === s.index ? null : s.index)}
                >
                  {preview.track === s.index ? t('audioPreviewStop') : t('audioPreviewPlay')}
                </button>
              )}
              <button
                type='button'
                data-testid={`audio-extract-${s.index}`}
                className={button}
                disabled={disabled}
                aria-label={t('audioExtractTrack', { name })}
                onClick={() => onExtract(s.index)}
              >
                {t('audioExtract')}
              </button>
            </li>
          );
        })}
      </ul>
      {preview && preview.track != null && (
        <div data-testid='audio-preview-status' role={preview.status === 'failed' ? 'alert' : 'status'} className={preview.status === 'failed' ? 'mt-1 text-red-600' : 'mt-1 text-gray-500'}>
          <span>
            {preview.status === 'failed'
              ? t(previewErrorKey(preview.code))
              : preview.status === 'ready'
                ? t('audioPreviewPlaying', { name: trackName(streams.find((s) => s.index === preview.track) ?? { index: preview.track, codec: null, channels: null, title: null, durationSec: null }, t) })
                : t('audioPreviewPreparing')}
          </span>
          {preview.status === 'failed' && (
            <button type='button' data-testid='audio-preview-retry' className={button} onClick={preview.onRetry}>
              {t('audioPreviewRetry')}
            </button>
          )}
          <button type='button' data-testid='audio-preview-off' className={button} onClick={() => preview.onSelect(null)}>
            {t('audioPreviewOff')}
          </button>
        </div>
      )}
      <p data-testid='audio-tracks-note' className={muted ? 'mt-1 text-red-600' : 'mt-1 text-gray-500'}>
        {muted ? t('audioTracksMutedNote') : t('audioTracksExportNote', { count: selected.length, total: streams.length })}
      </p>
      <div className='mt-2 flex items-center gap-2 border-t pt-2'>
        <label htmlFor='audio-extract-format'>{t('audioExtractFormat')}</label>
        <select
          id='audio-extract-format'
          data-testid='audio-extract-format'
          className='rounded border px-1 py-0.5'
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
      <p data-testid='audio-extract-note' className='mt-1 text-gray-500'>
        {cutCount > 0 ? t('audioExtractNoteCuts', { count: cutCount }) : t('audioExtractNoteFull')}
      </p>
    </div>
  );
};

export default AudioTrackList;
