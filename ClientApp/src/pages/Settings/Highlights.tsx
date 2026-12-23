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
  'inline-flex w-24 px-2 py-2 text-sm font-medium leading-5 text-ink transition duration-150 ease-in-out bg-raised border border-line rounded-l-md';
const unitClass =
  'inline-flex items-center py-2 px-3 border border-l-0 border-line bg-raised text-muted text-sm rounded-r-md';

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
      <h1 className='text-lg font-semibold'>{t('settingsHighlightsItem01')}</h1>
      <span className='text-muted'>{t('settingsHighlightsItem02')}</span>
      <label className='inline-flex items-center'>
        <input
          type='checkbox'
          className='h-4 w-4'
          checked={settings?.autoClipsEnabled ?? false}
          onChange={(e) => {
            settings!.autoClipsEnabled = e.target.checked;
            updateSettings();
          }}
        />
        <span className='px-2 text-muted'>
          {t('settingsHighlightsItem03')}
        </span>
      </label>

      {settings?.autoClipsEnabled && !replayBufferOn && (
        <div className='notice max-w-md' role='alert'>
          {t('settingsHighlightsItem14')}
        </div>
      )}

      <h1 className='text-lg font-semibold mt-4'>{t('settingsHighlightsItem04')}</h1>
      {settings &&
        Object.entries(settings.games).map(([gameName, game]) => {
          const needed = game.beforeSec + game.afterSec + settings.safetyMarginSec;
          const tooLong = replayBufferOn && needed > bufferSeconds;
          return (
            <div key={gameName} className='flex flex-col gap-2 border border-line rounded-lg p-4 max-w-xl'>
              <label className='inline-flex items-center'>
                <input
                  type='checkbox'
                  className='h-4 w-4'
                  checked={game.enabled}
                  onChange={(e) => {
                    game.enabled = e.target.checked;
                    updateSettings();
                  }}
                />
                <span className='px-2 text-muted'>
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
                        className='h-4 w-4'
                        checked={game.events.includes(type)}
                        onChange={(e) => {
                          game.events = e.target.checked
                            ? [...game.events.filter((x) => x !== type), type]
                            : game.events.filter((x) => x !== type);
                          updateSettings();
                        }}
                      />
                      <span className='px-2 text-muted'>{t(label)}</span>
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
                <div className='notice' role='alert'>
                  {t('settingsHighlightsItem15', { buffer: bufferSeconds, needed })}
                </div>
              )}
              <span className='text-xs text-muted'>
                {t('settingsHighlightsItem19')}
              </span>
              {gameName === 'Counter-Strike 2' && (
                <span className='text-xs text-muted'>
                  {t('settingsHighlightsItem17')}
                </span>
              )}
            </div>
          );
        })}

      <h1 className='text-lg font-semibold mt-4'>{t('settingsCaptureItem27')}</h1>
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
