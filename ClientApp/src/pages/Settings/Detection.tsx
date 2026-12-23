import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { IconButton } from '../../components/Icon';
import { Block, Group, SettingsPage } from '../../components/SettingsParts';
import { postMessage } from '../../helpers/messenger';

interface Props {
  updateSettings: () => void;
  settings: DetectionSettings | undefined;
}

const fileOf = (path: string) => path.replace(/^.*[\\/]/, '');

export const Detection: React.FC<Props> = ({ settings, updateSettings }) => {
  const { t } = useTranslation();
  // a program added by its path or by its file name, without a dialog and without it running
  const [manualExe, setManualExe] = useState('');

  function addManual() {
    const exe = manualExe.trim();
    if (exe.length === 0) return;
    postMessage('AddProgramManual', { list: 'whitelist', exe });
    setManualExe('');
  }

  const program = (list: 'whitelist' | 'blacklist', exe: string, name?: React.ReactNode) => (
    <div key={exe} className='flex items-center gap-3 py-2'>
      <span className={`min-w-0 truncate ${name ? 'w-48 text-muted' : 'flex-1'}`} title={exe}>
        {fileOf(exe)}
      </span>
      {name}
      <IconButton
        icon='trash'
        label={`${t('stage2Remove')}: ${fileOf(exe)}`}
        className='ml-auto text-muted'
        onClick={() => postMessage('RemoveProgram', { list, exe })}
      />
    </div>
  );

  return (
    <SettingsPage>
      <Group title={t('settingsDetectionItem03')} note={t('settingsDetectionItem04')}>
        {settings?.whitelist.map((item) =>
          program(
            'whitelist',
            item.gameExe,
            <input
              className='field min-w-0 flex-1'
              type='text'
              aria-label={`${t('stage2GameName')}: ${fileOf(item.gameExe)}`}
              defaultValue={item.gameName}
              onBlur={(e) => {
                if (item.gameName === e.target.value) return;
                item.gameName = e.target.value;
                updateSettings();
              }}
            />,
          ),
        )}
        <Block>
          <div className='flex flex-wrap gap-2'>
            <button
              type='button'
              className='btn'
              onClick={() => postMessage('AddProgram', 'whitelist')}
            >
              {t('settingsDetectionItem05')}
            </button>
            <input
              type='text'
              aria-label={t('stage2ManualExe')}
              placeholder={t('stage2ManualExePlaceholder')}
              className='field ml-auto w-64'
              value={manualExe}
              onChange={(e) => setManualExe(e.target.value)}
              onKeyDown={(e) => e.key === 'Enter' && addManual()}
            />
            <button type='button' className='btn' disabled={!manualExe.trim()} onClick={addManual}>
              {t('stage2AddManualGame')}
            </button>
          </div>
        </Block>
      </Group>

      <Group title={t('settingsDetectionItem06')} note={t('settingsDetectionItem07')}>
        {settings?.blacklist.map((exe) => program('blacklist', exe))}
        <Block>
          <button
            type='button'
            className='btn self-start'
            onClick={() => postMessage('AddProgram', 'blacklist')}
          >
            {t('settingsDetectionItem05')}
          </button>
        </Block>
      </Group>
    </SettingsPage>
  );
};

export default Detection;
