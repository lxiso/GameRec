import { useTranslation } from 'react-i18next';
import { Segmented } from '../../components/MontageControls';
import {
  Advanced,
  Group,
  Row,
  SelectRow,
  SettingsPage,
  Toggle,
} from '../../components/SettingsParts';
import { postMessage } from '../../helpers/messenger';
import { languages } from '../../internationalization/i18n';

interface Props {
  updateSettings: () => void;
  settings: GeneralSettings | undefined;
}

export const General: React.FC<Props> = ({ settings, updateSettings }) => {
  const { t } = useTranslation();
  if (!settings) return null;

  const set = (change: Partial<GeneralSettings>) => {
    Object.assign(settings, change);
    updateSettings();
  };
  const upToDate = settings.currentVersion === settings.latestVersion;
  // the version is not known until the first answer of GitHub, and never without a network
  const known = /^\d/.test(settings.latestVersion ?? '');

  return (
    <SettingsPage>
      <Group>
        <SelectRow
          label={t('settingsGeneralItem19')}
          value={settings.language}
          options={languages.map((l) => ({ value: l.code, label: l.name }))}
          onChange={(language) => set({ language: language as GeneralSettings['language'] })}
        />
        <Row as='div' label={t('settingsGeneralItem04')}>
          <Segmented
            fit
            label={t('settingsGeneralItem04')}
            value={settings.theme}
            options={[
              ['System', t('settingsGeneralItem05')],
              ['Light', t('settingsGeneralItem06')],
              ['Dark', t('settingsGeneralItem07')],
            ]}
            onChange={(theme) => set({ theme })}
          />
        </Row>
      </Group>

      <Group title={t('settingsGeneralItem01')}>
        <Toggle
          label={t('settingsGeneralItem02')}
          checked={settings.launchStartup}
          onChange={(launchStartup) => set({ launchStartup })}
        />
        <Toggle
          label={t('settingsGeneralItem03')}
          checked={settings.startMinimized}
          onChange={(startMinimized) => set({ startMinimized })}
        />
        <Toggle
          label={t('settingsCloseToTray')}
          note={t('settingsCloseToTrayNote')}
          checked={settings.closeToTray}
          onChange={(closeToTray) => set({ closeToTray })}
        />
      </Group>

      <Group title={t('settingsGeneralItem08')}>
        <Row
          as='div'
          label={`ReClutch ${settings.currentVersion}`}
          note={
            known
              ? upToDate
                ? t('settingsUpToDate')
                : t('settingsNewVersion', { version: settings.latestVersion })
              : t('settingsVersionUnknown')
          }
        >
          <button
            type='button'
            className={`btn ${known && !upToDate ? 'btn-accent' : ''}`}
            // true also downloads what is found, so only the button that says it updates sends it
            onClick={() => postMessage('CheckForUpdates', String(known && !upToDate))}
          >
            {t(known && !upToDate ? 'settingsGeneralItem18' : 'settingsGeneralItem17')}
          </button>
        </Row>
        <Row as='div' label={t('settingsUpdateMode')}>
          <Segmented
            fit
            label={t('settingsUpdateMode')}
            value={settings.update}
            options={[
              ['automatic', t('settingsGeneralItem09')],
              ['prompt', t('settingsGeneralItem10')],
              ['off', t('settingsGeneralItem11')],
            ]}
            onChange={(update) => set({ update })}
          />
        </Row>
      </Group>

      <Advanced>
        <SelectRow
          label={t('settingsGeneralItem12')}
          note={t('settingsChannelNote')}
          value={settings.updateChannel}
          options={[
            { value: 'Stable', label: t('settingsGeneralItem13') },
            { value: 'Nightly', label: t('settingsGeneralItem14') },
          ]}
          onChange={(updateChannel) => set({ updateChannel })}
        />
      </Advanced>
    </SettingsPage>
  );
};

export default General;
