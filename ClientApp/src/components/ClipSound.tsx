import React from 'react';
import { useTranslation } from 'react-i18next';
import { AudioStream, trackName, useMediaStreams } from '../helpers/libraryStreams';
import { MAX_VOLUME, MontageClip, MontageTrack, previewIsPartial } from '../helpers/montage';
import { Segmented, Slider, percent } from './MontageControls';

interface Props {
  clip: MontageClip;
  // the application made the video
  recorded: boolean;
  // what was already asked, by media. The host opens the file to answer, and the preview goes back and forth between excerpts
  known: Map<string, AudioStream[]>;
  onChange: (tracks: MontageTrack[], tag: string | null) => void;
}

// What is heard of the selected excerpt: the first stream of the video, or each of the others at its own volume
export const ClipSound: React.FC<Props> = ({ clip, recorded, known, onChange }) => {
  const { t } = useTranslation();
  const asked = useMediaStreams(known.has(clip.mediaId) ? undefined : clip.mediaId);
  if (asked.status === 'ready') known.set(clip.mediaId, asked.streams);
  const streams = known.get(clip.mediaId) ?? [];
  // a recording has all of its sounds together in the first stream, and then each one alone, whether or not it says so
  const mixed =
    streams[0]?.kind === 'combined' || (recorded && streams.length > 1 && !streams[0].kind);
  const others = mixed ? streams.slice(1) : streams;
  const alone = others.length > 1 ? others : [];
  const separate =
    alone.length > 0 && !!clip.tracks && (clip.tracks.length !== 1 || clip.tracks[0].index !== 0);
  const volumeOf = (index: number) =>
    clip.tracks?.find((x) => x.index === index)?.volume ?? (clip.tracks || index > 0 ? 0 : 1);

  return (
    <div className='flex flex-col gap-2'>
      {alone.length > 0 && (
        <Segmented
          label={t('editorSound')}
          value={separate ? 'separate' : 'together'}
          options={[
            ['together', t('editorTogether')],
            ['separate', t('editorSeparate')],
          ]}
          onChange={(value) =>
            onChange(
              value === 'separate'
                ? alone.map((s) => ({ index: s.index, volume: 1 }))
                : [{ index: 0, volume: 1 }],
              null,
            )
          }
        />
      )}
      {separate ? (
        alone.map((s) => (
          <Slider
            key={s.index}
            label={trackName(s, t)}
            value={volumeOf(s.index)}
            max={MAX_VOLUME}
            step={0.05}
            text={percent(volumeOf(s.index))}
            onChange={(volume) =>
              onChange(
                alone.map((x) => ({
                  index: x.index,
                  volume: x.index === s.index ? volume : volumeOf(x.index),
                })),
                `track:${clip.key}:${s.index}`,
              )
            }
          />
        ))
      ) : (
        <Slider
          label={t('editorSound')}
          value={volumeOf(0)}
          max={MAX_VOLUME}
          step={0.05}
          text={percent(volumeOf(0))}
          onChange={(volume) => onChange([{ index: 0, volume }], `track:${clip.key}:0`)}
        />
      )}
      {previewIsPartial(clip) && <p className='text-xs text-muted'>{t('editorSoundPartial')}</p>}
    </div>
  );
};

export default ClipSound;
