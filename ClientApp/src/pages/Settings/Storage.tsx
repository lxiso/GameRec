import { useTranslation } from 'react-i18next';

import Button from '../../components/Button';
import DirectoryBrowser from '../../components/DirectoryBrowser';
import { postMessage } from '../../helpers/messenger';
import React, {KeyboardEvent, ChangeEvent} from 'react';
import StoragePanel from '../../components/StoragePanel';
import RootsPanel from '../../components/RootsPanel';

interface Props {
  updateSettings: () => void;
  settings: StorageSettings | undefined;
}

export const Storage: React.FC<Props> = ({ settings, updateSettings }) => {
  const { t } = useTranslation();

  // The saved settings can arrive or change after this page has mounted.
  const importMode = settings?.library?.import?.defaultMode === 'copy' ? 'copy' : 'reference';

  const validate = (e: ChangeEvent<HTMLInputElement>) => {
    let value: number | string = parseInt(e.target.value);
    if (isNaN(value) || value <= 0) {
      value = -1;
      e.target.value = '';
    }
  }

  const validateAndUpdateSettings = (e: ChangeEvent<HTMLInputElement>, field: keyof StorageSettings) => {
    let value: number | string = parseInt(e.target.value);
    if (isNaN(value) || value <= 0) {
      value = -1;
      e.target.value = '';
    }

    if (settings) {
      (settings[field] as number) = value;
      updateSettings();
    }
  };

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

  const handleOnChange = (e: ChangeEvent<HTMLInputElement>) => {
    validate(e);
  };

  const handleInputBlur = (e: ChangeEvent<HTMLInputElement>, field: keyof StorageSettings) => {
    validateAndUpdateSettings(e, field);
  };

  const handleInputKeyPress = (e: KeyboardEvent<HTMLInputElement>, field: keyof StorageSettings) => {
    if (e.key === 'Enter') {
      validateAndUpdateSettings(e as unknown as ChangeEvent<HTMLInputElement>, field);
      e.preventDefault();
    }
  };

  return (
    <div className='flex flex-col gap-2 font-medium text-base pb-7'>
      <h1 className='text-lg font-semibold'>{t('settingsStorageItem01')}</h1>
      <div className='flex flex-col'>
        <span className='text-muted'>{t('settingsStorageItem02')}</span>
        <div className='flex flex-row gap-2'>
          <DirectoryBrowser
            id='videoSaveDir'
            path={settings === undefined ? undefined : settings.videoSaveDir}
          />
          <Button
            text={t('settingsStorageItem03')}
            width={'auto'}
            onClick={(e) => {
              postMessage('ShowFolder', settings === undefined ? 'C:\\' : settings.videoSaveDir);
            }}
          />
        </div>
      </div>
      <div className='flex flex-col'>
        <span className='text-muted'>{t('settingsStorageItem04')}</span>
        <div className='flex flex-row gap-2'>
          <DirectoryBrowser
            id='tempSaveDir'
            path={settings === undefined ? undefined : settings.tempSaveDir}
          />
          <Button
            text={t('settingsStorageItem03')}
            width={'auto'}
            onClick={(e) => {
              postMessage('ShowFolder', settings === undefined ? 'C:\\' : settings.tempSaveDir);
            }}
          />
        </div>
      </div>
      <h1 className='text-lg font-semibold'>{t('settingsStorageItem05')}</h1>
      <label className='inline-flex items-center'>
        <input
          type='checkbox'
          className='h-4 w-4'
          defaultChecked={settings === undefined ? false : settings.autoManageSpace}
          onChange={(e) => {
            settings!.autoManageSpace = e.target.checked;
            updateSettings();
          }}
        />
        <span className='ml-2 inline-flex items-center text-muted'>
          {t('settingsStorageItem06')}
        </span>
      </label>
      <span className='font-normal text-sm'>
        {t('settingsStorageItem07')}
        <br />
        {t('settingsStorageItem08')}
      </span>
      <label className='inline-flex items-center text-muted'>{t('settingsStorageItem10')}</label>
      <span className='font-normal text-sm'>
        {t('settingsStorageItem09')}
      </span>
      <div className='flex flex-row items-center'>
        <input
          className='field w-24 rounded-r-none'
          type="number"
          min="-1"
          placeholder="No Limit"
          defaultValue={settings?.manageSpaceLimit === -1 ? '' : settings?.manageSpaceLimit}
          onBlur={(e) => handleInputBlur(e, 'manageSpaceLimit')}
          onKeyPress={(e) => handleInputKeyPress(e, 'manageSpaceLimit')}
          onChange={(e) => handleOnChange(e)}
        />
        <span className='inline-flex items-center rounded-r-lg border border-l-0 border-line bg-panel px-3 py-2 text-sm text-muted'>
          GB
        </span>
      </div>
      <label className='inline-flex items-center text-muted'>{t('settingsStorageItem12')}</label>
      <span className='font-normal text-sm'>
        {t('settingsStorageItem13')}
      </span>
      <div className='flex flex-row items-center'>
        <input
          className='field w-24 rounded-r-none'
          type="number"
          min="-1"
          placeholder="No Limit"
          defaultValue={settings?.manageTimeLimit ?? -1 === -1 ? '' : settings?.manageTimeLimit}
          onBlur={(e) => handleInputBlur(e, 'manageTimeLimit')}
          onKeyPress={(e) => handleInputKeyPress(e, 'manageTimeLimit')}
          onChange={(e) => handleOnChange(e)}
        />
        <span className='inline-flex items-center rounded-r-lg border border-l-0 border-line bg-panel px-3 py-2 text-sm text-muted'>
          {t('settingsStorageItem11')}
        </span>
      </div>
      <h1 className='text-lg font-semibold'>{t('storageTrashTitle')}</h1>
      <label className='inline-flex items-center'>
        <input
          type='checkbox'
          className='h-4 w-4'
          defaultChecked={settings?.library?.trash.enabled ?? true}
          onChange={(e) => setLibrary((library) => (library.trash.enabled = e.target.checked))}
        />
        <span className='ml-2 inline-flex items-center text-muted'>{t('storageTrashSettings')}</span>
      </label>
      <label className='inline-flex items-center text-muted'>
        {t('storageTrashDays')}
        <input
          type='number'
          min={1}
          className='ml-2 w-20 px-2 py-1 rounded border border-line bg-transparent'
          defaultValue={settings?.library?.trash.retentionDays ?? 14}
          onBlur={(e) => setLibrary((library) => (library.trash.retentionDays = Math.max(1, parseInt(e.target.value) || 14)))}
        />
      </label>
      <label className='inline-flex items-center'>
        <input
          type='checkbox'
          className='h-4 w-4'
          defaultChecked={settings?.library?.retention.protectAlbumItems ?? false}
          onChange={(e) => setLibrary((library) => (library.retention.protectAlbumItems = e.target.checked))}
        />
        <span className='ml-2 inline-flex items-center text-muted'>{t('storageProtectAlbums')}</span>
      </label>
      <label className='inline-flex items-center'>
        <input
          type='checkbox'
          className='h-4 w-4'
          defaultChecked={settings?.library?.retention.includeAutoClips ?? false}
          onChange={(e) => setLibrary((library) => (library.retention.includeAutoClips = e.target.checked))}
        />
        <span className='ml-2 inline-flex items-center text-muted'>{t('storageIncludeAutoClips')}</span>
      </label>
      <label className='inline-flex items-center text-muted'>
        {t('storageImportDefaultMode')}
        <select
          className='ml-2 px-2 py-1 rounded border border-line bg-transparent'
          aria-label={t('storageImportDefaultMode')}
          value={importMode}
          onChange={(e) => {
            if (!settings) return;
            const mode = e.target.value === 'copy' ? 'copy' : 'reference';
            setLibrary((library) => ((library.import ??= { defaultMode: 'reference' }).defaultMode = mode));
          }}
        >
          <option value='reference'>{t('storageImportModeReference')}</option>
          <option value='copy'>{t('storageImportModeCopy')}</option>
        </select>
      </label>
      <span className='font-normal text-sm'>{t('storageImportDefaultModeHint')}</span>
      <RootsPanel />
      <StoragePanel />
    </div>
  );
};

export default Storage;
