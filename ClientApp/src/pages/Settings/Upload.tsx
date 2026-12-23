import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import DirectoryBrowser from '../../components/DirectoryBrowser';
import { IconButton } from '../../components/Icon';
import { Segmented } from '../../components/MontageControls';
import { Block, Group, Row, SelectRow, SettingsPage, Toggle } from '../../components/SettingsParts';
import { postMessage } from '../../helpers/messenger';

interface Props {
  updateSettings: () => void;
  settings: UploadSettings | undefined;
}

type Destination = 'Streamable' | 'Custom' | 'LocalFolder';

const choices = (values: string[]) => values.map((value) => ({ value, label: value }));

export const Upload: React.FC<Props> = ({ settings, updateSettings }) => {
  const { t } = useTranslation();
  const [destination, setDestination] = useState<Destination>('Streamable');
  if (!settings) return null;
  const { streamableSettings: streamable, customUploaderSettings: custom } = settings;

  const field = (label: string, type: string, value: string, save: (value: string) => void) => (
    <Row label={label}>
      <input
        className='field w-72 max-w-full'
        type={type}
        defaultValue={value}
        // the password is not the real one: it is typed again whole, or left alone
        onFocus={(e) => type === 'password' && (e.target.value = '')}
        onBlur={(e) => {
          if (type === 'password' && e.target.value === '') {
            e.target.value = value;
            return;
          }
          if (e.target.value === value) return;
          save(e.target.value);
          updateSettings();
        }}
      />
    </Row>
  );

  const pairs = (list: { Key: string; Value: string }[], title: string, add: string) => (
    <Block>
      <span className='font-medium'>{title}</span>
      {list.map((pair, i) => (
        <div key={`${list.length}-${i}`} className='flex items-center gap-2'>
          {(['Key', 'Value'] as const).map((part) => (
            <input
              key={part}
              className={`field min-w-0 ${part === 'Key' ? 'w-1/3' : 'flex-1'}`}
              type='text'
              aria-label={`${title} ${i + 1}: ${part}`}
              placeholder={t(part === 'Key' ? 'settingsPairName' : 'settingsPairValue')}
              defaultValue={pair[part]}
              onBlur={(e) => {
                if (pair[part] === e.target.value) return;
                pair[part] = e.target.value;
                updateSettings();
              }}
            />
          ))}
          <IconButton
            icon='trash'
            label={t('settingsUploadItem12')}
            className='text-muted'
            onClick={() => {
              list.splice(i, 1);
              updateSettings();
            }}
          />
        </div>
      ))}
      <button
        type='button'
        className='btn self-start'
        onClick={() => {
          list.push({ Key: '', Value: '' });
          updateSettings();
        }}
      >
        {add}
      </button>
    </Block>
  );

  return (
    <SettingsPage>
      <Group>
        <Toggle
          label={t('settingsUploadItem20')}
          checked={settings.openAfterUpload}
          onChange={(openAfterUpload) => {
            settings.openAfterUpload = openAfterUpload;
            updateSettings();
          }}
        />
      </Group>

      <div className='flex flex-col gap-3'>
        <h2 className='text-base font-semibold'>{t('settingsUploadItem01')}</h2>
        <div className='self-start'>
          <Segmented<Destination>
            fit
            label={t('settingsUploadItem01')}
            value={destination}
            options={[
              ['Streamable', t('settingsUploadItem03')],
              ['LocalFolder', t('settingsUploadItem05')],
              ['Custom', t('settingsUploadItem04')],
            ]}
            onChange={setDestination}
          />
        </div>

        {destination === 'Streamable' && (
          <Group key='streamable'>
            {field(
              t('settingsUploadItem06'),
              'email',
              streamable.email,
              (v) => (streamable.email = v),
            )}
            {field(
              t('settingsUploadItem07'),
              'password',
              streamable.password,
              (v) => (streamable.password = v),
            )}
            <Block>
              <button
                type='button'
                className='self-start rounded text-accent-text hover:underline'
                onClick={() => postMessage('OpenLink', 'https://streamable.com/')}
              >
                {t('settingsUploadItem19')}
              </button>
            </Block>
          </Group>
        )}

        {destination === 'LocalFolder' && (
          <Group key='folder'>
            <Block>
              <div className='flex gap-2'>
                <div className='min-w-0 flex-1'>
                  <DirectoryBrowser id='localFolderDir' path={settings.localFolderSettings.dir} />
                </div>
                <button
                  type='button'
                  className='btn'
                  onClick={() => postMessage('ShowFolder', settings.localFolderSettings.dir)}
                >
                  {t('settingsUploadItem09')}
                </button>
              </div>
            </Block>
          </Group>
        )}

        {destination === 'Custom' && (
          <Group key='custom'>
            {field('URL', 'url', custom.url, (v) => (custom.url = v))}
            <SelectRow
              label={t('settingsUploadItem10')}
              value={custom.method}
              options={choices(['POST', 'PUT', 'PATCH'])}
              onChange={(method) => {
                custom.method = method;
                updateSettings();
              }}
            />
            {pairs(custom.headers, t('settingsUploadItem11'), t('settingsUploadItem13'))}
            {pairs(custom.urlparams, t('settingsUploadItem14'), t('settingsUploadItem15'))}
            <SelectRow
              label={t('settingsUploadItem16')}
              value={custom.responseType}
              options={choices(['JSON', 'TEXT'])}
              onChange={(responseType) => {
                custom.responseType = responseType;
                updateSettings();
              }}
            />
            {field(
              t('settingsUploadItem17'),
              'text',
              custom.responsePath,
              (v) => (custom.responsePath = v),
            )}
            <Block>
              <p className='text-[13px] text-muted'>
                {t('settingsUploadItem18')}{' '}
                <a
                  className='text-accent-text hover:underline'
                  href='https://jsonpath.com/'
                  target='_blank'
                  rel='noreferrer'
                >
                  JSONPath
                </a>
              </p>
            </Block>
          </Group>
        )}
      </div>
    </SettingsPage>
  );
};

export default Upload;
