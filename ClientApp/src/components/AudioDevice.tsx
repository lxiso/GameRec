import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { postMessage } from '../helpers/messenger';
import { Icon, IconButton } from './Icon';

interface Props {
  item: AudioDevice;
  isInput: boolean;
  isRemovable: boolean;
  device?: Device;
  hasNvidiaAudioSDK: boolean;
  // when the slider is let go, not at each step of it
  onVolume: (volume: number) => void;
  onDenoiser: (on: boolean) => void;
  onRemove: () => void;
}

export const AudioDevice: React.FC<Props> = ({
  item,
  isInput,
  isRemovable,
  device,
  hasNvidiaAudioSDK,
  onVolume,
  onDenoiser,
  onRemove,
}) => {
  const { t } = useTranslation();
  const [volume, setVolume] = useState(item.deviceVolume);
  useEffect(() => setVolume(item.deviceVolume), [item.deviceVolume]);
  const commit = () => volume !== item.deviceVolume && onVolume(volume);

  return (
    <div className='flex flex-col gap-1 rounded-lg bg-raised py-1 pl-3 pr-1'>
      <div className='flex min-h-[2.5rem] items-center gap-3'>
        <span className='min-w-0 flex-1 truncate' title={item.deviceLabel}>
          {item.deviceLabel}
        </span>
        <span className='text-muted'>
          <Icon name='volume' size={18} />
        </span>
        <input
          type='range'
          aria-label={`${t('settingsVolume')}: ${item.deviceLabel}`}
          className='m-0 w-40'
          min='0'
          max='200'
          step='1'
          value={volume}
          onChange={(e) => setVolume(parseInt(e.target.value))}
          onPointerUp={commit}
          onKeyUp={commit}
          onBlur={commit}
        />
        <span className='w-11 text-right text-muted'>{volume}%</span>
        <span className='h-10 w-10 flex-none'>
          {isRemovable && (
            <IconButton
              icon='trash'
              label={`${t('componentsAudioDeviceItem01')}: ${item.deviceLabel}`}
              className='text-muted hover:!bg-pressed'
              onClick={onRemove}
            />
          )}
        </span>
      </div>
      {isInput && device?.gpuManufacturer === 'NVIDIA' && (
        <div className='flex items-center gap-3 pb-2'>
          <label className='inline-flex items-center gap-2 text-muted'>
            <input
              type='checkbox'
              className='m-0 h-4 w-4'
              disabled={!hasNvidiaAudioSDK}
              checked={item.denoiser ?? false}
              onChange={(e) => onDenoiser(e.target.checked)}
            />
            {t('settingsNvidiaNoise')}
          </label>
          {!hasNvidiaAudioSDK && (
            <button
              type='button'
              className='rounded text-accent-text hover:underline'
              onClick={() => postMessage('DownloadNvidiaAudioSDK')}
            >
              {t('settingsNvidiaDownload')}
            </button>
          )}
        </div>
      )}
    </div>
  );
};

export default AudioDevice;
