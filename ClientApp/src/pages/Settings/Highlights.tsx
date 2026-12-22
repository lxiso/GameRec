import { useTranslation } from 'react-i18next';

import { ChangeEvent, KeyboardEvent } from 'react';

interface Props {
  updateSettings: () => void;
  settings: HighlightSettings | undefined;
  captureSettings: CaptureSettings | undefined;
}

const EVENT_TYPES: { type: HighlightEventType; label: string }[] = [
  { type: 'Kill', label: 'settingsHighlightsItem07' },
  { type: 'Assist', label: 'settingsHighlightsItem08' },
  { type: 'Death', label: 'settingsHighlightsItem09' },
];

const inputClass =
  'inline-flex w-24 px-2 py-2 text-sm font-medium leading-5 text-gray-700 dark:text-gray-600 transition duration-150 ease-in-out bg-white border border-gray-300 rounded-l-md hover:text-gray-700 focus:outline-none focus:border-blue-300 focus:shadow-outline-blue';
const unitClass =
  'inline-flex items-center py-2 px-3 border border-l-0 border-gray-300 bg-gray-50 text-gray-500 text-sm rounded-r-md';

export const Highlights: React.FC<Props> = ({ settings, captureSettings, updateSettings }) => {
  const { t } = useTranslation();

  // the same bounds as the backend (HighlightSettings.Normalize), which has the last word
  const MAX_SECONDS = 300;

  const commitNumber = (
    e: ChangeEvent<HTMLInputElement>,
    min: number,
    max: number,
    apply: (value: number) => void,
  ) => {
    let value = parseInt(e.target.value);
    if (isNaN(value) || value < min) value = min;
    if (value > max) value = max;
    e.target.value = value.toString();
    apply(value);
    updateSettings();
  };

  const onEnter = (e: KeyboardEvent<HTMLInputElement>) => {
    if (e.key === 'Enter') (e.target as HTMLInputElement).blur();
  };

  const secondsInput = (
    value: number,
    min: number,
    max: number,
    apply: (value: number) => void,
    disabled = false,
  ) => (
    <div className='flex flex-row items-center'>
      <input
        // keyed by the value so a settings object that arrives (or changes) later is shown, while
        // typing does not remount: the value only changes when it is committed on blur
        key={value}
        className={inputClass}
        type='number'
        min={min}
        max={max}
        disabled={disabled}
        defaultValue={value}
        onBlur={(e) => commitNumber(e, min, max, apply)}
        onKeyPress={onEnter}
      />
      <span className={unitClass}>{t('settingsHighlightsItem18')}</span>
    </div>
  );

  const replayBufferOn = captureSettings?.useReplayBuffer === true;
  const bufferSeconds = captureSettings?.replayBufferDuration ?? 0;

  return (
    <div className='flex flex-col gap-2 font-medium text-base pb-7'>
      <h1 className='font-semibold text-2xl'>{t('settingsHighlightsItem01')}</h1>
      <span className='text-gray-700 dark:text-gray-400'>{t('settingsHighlightsItem02')}</span>
      <label className='inline-flex items-center'>
        <input
          type='checkbox'
          className='form-checkbox h-4 w-4 text-gray-600'
          checked={settings?.autoClipsEnabled ?? false}
          onChange={(e) => {
            settings!.autoClipsEnabled = e.target.checked;
            updateSettings();
          }}
        />
        <span className='px-2 text-gray-700 dark:text-gray-400'>
          {t('settingsHighlightsItem03')}
        </span>
      </label>

      {settings?.autoClipsEnabled && !replayBufferOn && (
        <div className='bg-blue-500 text-white px-3 py-3 max-w-md text-sm' role='alert'>
          {t('settingsHighlightsItem14')}
        </div>
      )}

      <h1 className='font-semibold text-2xl mt-4'>{t('settingsHighlightsItem04')}</h1>
      {settings &&
        Object.entries(settings.games).map(([gameName, game]) => {
          const needed = game.beforeSec + game.afterSec + settings.safetyMarginSec;
          const tooLong = replayBufferOn && needed > bufferSeconds;
          return (
            <div key={gameName} className='flex flex-col gap-2 border border-gray-500 rounded-lg p-4 max-w-xl'>
              <label className='inline-flex items-center'>
                <input
                  type='checkbox'
                  className='form-checkbox h-4 w-4 text-gray-600'
                  checked={game.enabled}
                  onChange={(e) => {
                    game.enabled = e.target.checked;
                    updateSettings();
                  }}
                />
                <span className='px-2 text-gray-700 dark:text-gray-400'>
                  {gameName} - {t('settingsHighlightsItem05')}
                </span>
              </label>

              <div className='flex flex-col'>
                {t('settingsHighlightsItem06')}
                <div className='flex gap-4'>
                  {EVENT_TYPES.map(({ type, label }) => (
                    <label key={type} className='inline-flex items-center'>
                      <input
                        type='checkbox'
                        className='form-checkbox h-4 w-4 text-gray-600'
                        checked={game.events.includes(type)}
                        onChange={(e) => {
                          game.events = e.target.checked
                            ? [...game.events.filter((x) => x !== type), type]
                            : game.events.filter((x) => x !== type);
                          updateSettings();
                        }}
                      />
                      <span className='px-2 text-gray-700 dark:text-gray-400'>{t(label)}</span>
                    </label>
                  ))}
                </div>
              </div>

              <div className='flex flex-row gap-4'>
                <div className='flex flex-col'>
                  {t('settingsHighlightsItem10')}
                  {secondsInput(game.beforeSec, 0, MAX_SECONDS, (v) => (game.beforeSec = v))}
                </div>
                <div className='flex flex-col'>
                  {t('settingsHighlightsItem11')}
                  {secondsInput(game.afterSec, 0, MAX_SECONDS, (v) => (game.afterSec = v))}
                </div>
              </div>

              {tooLong && (
                <div className='bg-blue-500 text-white px-3 py-3 text-sm' role='alert'>
                  {t('settingsHighlightsItem15', { buffer: bufferSeconds, needed })}
                </div>
              )}
              <span className='text-xs text-gray-700 dark:text-gray-400'>
                {t('settingsHighlightsItem19')}
              </span>
              {gameName === 'Counter-Strike 2' && (
                <span className='text-xs text-gray-700 dark:text-gray-400'>
                  {t('settingsHighlightsItem17')}
                </span>
              )}
            </div>
          );
        })}

      <h1 className='font-semibold text-2xl mt-4'>{t('settingsCaptureItem27')}</h1>
      <div className='flex flex-row gap-4'>
        <div className='flex flex-col'>
          {t('settingsHighlightsItem12')}
          {secondsInput(settings?.minClipSec ?? 3, 1, MAX_SECONDS, (v) => (settings!.minClipSec = v))}
        </div>
        <div className='flex flex-col'>
          {t('settingsHighlightsItem13')}
          {secondsInput(settings?.safetyMarginSec ?? 2, 0, 30, (v) => (settings!.safetyMarginSec = v))}
        </div>
      </div>
    </div>
  );
};

export default Highlights;
