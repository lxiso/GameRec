import { useTranslation } from 'react-i18next';
import {
  Advanced,
  Block,
  Group,
  Notice,
  NumberRow,
  Row,
  SettingsPage,
  Toggle,
} from '../../components/SettingsParts';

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

// the same bounds as the backend (HighlightSettings.Normalize), which has the last word
const MAX_SECONDS = 300;

export const Highlights: React.FC<Props> = ({ settings, captureSettings, updateSettings }) => {
  const { t } = useTranslation();
  const replayBufferOn = captureSettings?.useReplayBuffer === true;
  const bufferSeconds = captureSettings?.replayBufferDuration ?? 0;
  const unit = t('settingsHighlightsItem18');

  return (
    <SettingsPage>
      <Group title={t('settingsHighlightsItem01')} note={t('settingsHighlightsItem02')}>
        <Toggle
          label={t('settingsHighlightsItem03')}
          checked={settings?.autoClipsEnabled ?? false}
          onChange={(checked) => {
            settings!.autoClipsEnabled = checked;
            updateSettings();
          }}
        />
        {settings?.autoClipsEnabled && !replayBufferOn && (
          <Block>
            <Notice>{t('settingsHighlightsItem14')}</Notice>
          </Block>
        )}
      </Group>

      {settings &&
        Object.entries(settings.games).map(([gameName, game]) => {
          const needed = game.beforeSec + game.afterSec + settings.safetyMarginSec;
          const tooLong = replayBufferOn && needed > bufferSeconds;
          return (
            <Group key={gameName} title={gameName}>
              <Toggle
                label={t('settingsHighlightsItem05')}
                note={gameName === 'Counter-Strike 2' ? t('settingsHighlightsItem17') : undefined}
                checked={game.enabled}
                onChange={(checked) => {
                  game.enabled = checked;
                  updateSettings();
                }}
              />
              <Row as='div' label={t('settingsHighlightsItem06')}>
                <div className='flex flex-wrap gap-4'>
                  {EVENT_TYPES.map(({ type, label }) => (
                    <label key={type} className='inline-flex items-center gap-2'>
                      <input
                        type='checkbox'
                        className='m-0 h-4 w-4'
                        checked={game.events.includes(type)}
                        onChange={(e) => {
                          const others = game.events.filter((x) => x !== type);
                          game.events = e.target.checked ? [...others, type] : others;
                          updateSettings();
                        }}
                      />
                      {t(label)}
                    </label>
                  ))}
                </div>
              </Row>
              <NumberRow
                label={t('settingsHighlightsItem10')}
                value={game.beforeSec}
                min={0}
                max={MAX_SECONDS}
                unit={unit}
                onCommit={(v) => {
                  game.beforeSec = v;
                  updateSettings();
                }}
              />
              <NumberRow
                label={t('settingsHighlightsItem11')}
                note={t('settingsHighlightsItem19')}
                value={game.afterSec}
                min={0}
                max={MAX_SECONDS}
                unit={unit}
                onCommit={(v) => {
                  game.afterSec = v;
                  updateSettings();
                }}
              />
              {tooLong && (
                <Block>
                  <Notice>
                    {t('settingsHighlightsItem15', { buffer: bufferSeconds, needed })}
                  </Notice>
                </Block>
              )}
            </Group>
          );
        })}

      <Advanced>
        <NumberRow
          label={t('settingsHighlightsItem12')}
          value={settings?.minClipSec ?? 3}
          min={1}
          max={MAX_SECONDS}
          unit={unit}
          onCommit={(v) => {
            settings!.minClipSec = v;
            updateSettings();
          }}
        />
        <NumberRow
          label={t('settingsHighlightsItem13')}
          value={settings?.safetyMarginSec ?? 2}
          min={0}
          max={30}
          unit={unit}
          onCommit={(v) => {
            settings!.safetyMarginSec = v;
            updateSettings();
          }}
        />
      </Advanced>
    </SettingsPage>
  );
};

export default Highlights;
