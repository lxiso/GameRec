import { useTranslation } from 'react-i18next';

import DirectoryBrowser from '../../components/DirectoryBrowser';
import { postMessage } from '../../helpers/messenger';
import StoragePanel from '../../components/StoragePanel';
import RootsPanel from '../../components/RootsPanel';
import {
  Advanced,
  Block,
  Group,
  NumberRow,
  SelectRow,
  SettingsPage,
  Toggle,
} from '../../components/SettingsParts';

interface Props {
  updateSettings: () => void;
  settings: StorageSettings | undefined;
}

export const Storage: React.FC<Props> = ({ settings, updateSettings }) => {
  const { t } = useTranslation();

  // The saved settings can arrive or change after this page has mounted.
  const importMode = settings?.library?.import?.defaultMode === 'copy' ? 'copy' : 'reference';

  // the settings of the library are written as they are read: absent means the defaults, which the host fills in
  const setLibrary = (change: (library: NonNullable<StorageSettings['library']>) => void) => {
    if (!settings) return;
    settings.library ??= {
      trash: { enabled: true, retentionDays: 14, maxSizeGb: -1 },
      retention: { protectAlbumItems: false, includeAutoClips: false, writeGuardMinutes: 10 },
    };
    change(settings.library);
    updateSettings();
  };

  const folder = (id: 'videoSaveDir' | 'tempSaveDir', label: string) => (
    <Block>
      <span className='font-medium'>{label}</span>
      <div className='flex gap-2'>
        <div className='min-w-0 flex-1'>
          <DirectoryBrowser id={id} path={settings?.[id]} />
        </div>
        <button
          type='button'
          className='btn'
          onClick={() => postMessage('ShowFolder', settings ? settings[id] : 'C:\\')}
        >
          {t('settingsStorageItem03')}
        </button>
      </div>
    </Block>
  );
  const limit = (field: 'manageSpaceLimit' | 'manageTimeLimit') => (value: number) => {
    if (!settings) return;
    settings[field] = value;
    updateSettings();
  };

  return (
    <SettingsPage>
      <Group title={t('settingsStorageItem01')}>
        {folder('videoSaveDir', t('settingsStorageItem02'))}
      </Group>

      <StoragePanel />

      <Group title={t('settingsStorageItem05')}>
        <Toggle
          label={t('settingsStorageItem06')}
          note={`${t('settingsStorageItem07')} ${t('settingsStorageItem08')}`}
          checked={settings?.autoManageSpace ?? false}
          onChange={(checked) => {
            if (!settings) return;
            settings.autoManageSpace = checked;
            updateSettings();
          }}
        />
        <NumberRow
          label={t('settingsStorageItem10')}
          note={t('settingsStorageItem09')}
          value={settings?.manageSpaceLimit ?? -1}
          min={1}
          unit='GB'
          noLimit={t('settingsNoLimit')}
          onCommit={limit('manageSpaceLimit')}
        />
        <NumberRow
          label={t('settingsStorageItem12')}
          note={t('settingsStorageItem13')}
          value={settings?.manageTimeLimit ?? -1}
          min={1}
          unit={t('settingsStorageItem11')}
          noLimit={t('settingsNoLimit')}
          onCommit={limit('manageTimeLimit')}
        />
        <Toggle
          label={t('storageTrashSettings')}
          checked={settings?.library?.trash.enabled ?? true}
          onChange={(on) => setLibrary((library) => (library.trash.enabled = on))}
        />
        <NumberRow
          label={t('storageTrashDays')}
          value={settings?.library?.trash.retentionDays ?? 14}
          min={1}
          unit={t('settingsStorageItem11')}
          onCommit={(days) => setLibrary((library) => (library.trash.retentionDays = days))}
        />
      </Group>

      <RootsPanel />

      <Advanced>
        {folder('tempSaveDir', t('settingsStorageItem04'))}
        <Toggle
          label={t('storageProtectAlbums')}
          checked={settings?.library?.retention.protectAlbumItems ?? false}
          onChange={(on) => setLibrary((library) => (library.retention.protectAlbumItems = on))}
        />
        <Toggle
          label={t('storageIncludeAutoClips')}
          checked={settings?.library?.retention.includeAutoClips ?? false}
          onChange={(on) => setLibrary((library) => (library.retention.includeAutoClips = on))}
        />
        <SelectRow
          label={t('storageImportDefaultMode')}
          note={t('storageImportDefaultModeHint')}
          value={importMode}
          options={[
            { value: 'reference', label: t('storageImportModeReference') },
            { value: 'copy', label: t('storageImportModeCopy') },
          ]}
          onChange={(value) => {
            const mode = value === 'copy' ? 'copy' : 'reference';
            setLibrary(
              (library) => ((library.import ??= { defaultMode: 'reference' }).defaultMode = mode),
            );
          }}
        />
      </Advanced>
    </SettingsPage>
  );
};

export default Storage;
