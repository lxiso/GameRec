import { useTranslation } from 'react-i18next';

import { useState } from 'react';
import Button from '../../components/Button';
import DropDownMenu from '../../components/DropDownMenu';
import DirectoryBrowser from '../../components/DirectoryBrowser';
import { postMessage } from '../../helpers/messenger';

interface Props {
  updateSettings: () => void;
  settings: UploadSettings | undefined;
}

export const Upload: React.FC<Props> = ({ settings, updateSettings }) => {
  const [subPage, setSubPage] = useState('Streamable');

  const { t } = useTranslation();

  return (
    <div className='flex flex-col h-full gap-2 font-medium text-base'>
      <div className='flex flex-row' style={{ height: 'calc(100%)' }}>
        <div className='w-48 h-full pr-6 flex flex-col gap-0.5'>
          <div className='inline-block text-base align-bottom pb-2 font-semibold'>
            {t('settingsUploadItem01')}
          </div>
          <div
            onClick={() => setSubPage('Streamable')}
            className='section-link'
          >
            {t('settingsUploadItem03')}
          </div>
          {/* <div onClick={() => setSubPage("YouTube")} className="cursor-pointer flex items-center block py-2 px-4 rounded transition duration-100 hover:bg-blue-700 hover:text-white text-base font-medium">
            YouTube
          </div> */}
          <div
            onClick={() => setSubPage('Custom')}
            className='section-link'
          >
            {t('settingsUploadItem04')}
          </div>
          <div
            onClick={() => setSubPage('LocalFolder')}
            className='section-link'
          >
            {t('settingsUploadItem05')}
          </div>
        </div>
        <div className='flex-auto overflow-auto h-full w-full p-7 pt-0'>
          {subPage === 'Streamable' ? (
            <Streamable settings={settings} updateSettings={updateSettings} />
          ) : (
            ''
          )}
          {subPage === 'Custom' ? (
            <Custom settings={settings} updateSettings={updateSettings} />
          ) : (
            ''
          )}
          {subPage === 'LocalFolder' ? (
            <LocalFolder settings={settings} updateSettings={updateSettings} />
          ) : (
            ''
          )}
        </div>
      </div>
    </div>
  );
};

const Streamable: React.FC<Props> = ({ settings, updateSettings }) => {
  const { t } = useTranslation();
  return (
    <div className='flex flex-col gap-2 font-medium text-base pb-7'>
      <div className='font-semibold'>{t('settingsUploadItem03')}</div>
      <div className='flex flex-col'>
        {t('settingsUploadItem06')}
        <input
          className={`field w-64`}
          type='email'
          defaultValue={settings === undefined ? '' : settings.streamableSettings.email}
          onBlur={(e) => {
            if (settings !== undefined) settings.streamableSettings.email = e.target.value;
            updateSettings();
          }}
        />
      </div>
      <div className='flex flex-col'>
        {t('settingsUploadItem07')}
        <input
          className={`field w-64`}
          type='password'
          defaultValue={settings === undefined ? '' : settings.streamableSettings.password}
          onFocus={(e) => {
            e.target.value = '';
          }}
          onBlur={(e) => {
            if (settings !== undefined) settings.streamableSettings.password = e.target.value;
            updateSettings();
          }}
        />
      </div>
      <label className='inline-flex items-center'>
        <input
          type='checkbox'
          className='h-4 w-4'
          defaultChecked={settings === undefined ? false : settings.openAfterUpload}
          onChange={(e) => {
            settings!.openAfterUpload = e.target.checked;
            updateSettings();
          }}
        />
        <span className='ml-2 inline-flex items-center text-muted'>
          {t('settingsUploadItem20')}
        </span>
      </label>
      <a
        onClick={(e) => {
          postMessage('OpenLink', 'https://streamable.com/');
        }}
        className='cursor-pointer'
        style={{ color: 'rgb(var(--accent-text))' }}
      >
        {t('settingsUploadItem19')}
      </a>
    </div>
  );
};

const Youtube: React.FC<Props> = ({ settings, updateSettings }) => {
  return (
    <div className='flex flex-col gap-2 font-medium text-base pb-7'>
      <div className='font-semibold'>Youtube</div>
    </div>
  );
};

const LocalFolder: React.FC<Props> = ({ settings, updateSettings }) => {
  const { t } = useTranslation();
  return (
    <div className='flex flex-col gap-2 font-medium text-base pb-7'>
      <div className='font-semibold'>{t('settingsUploadItem05')}</div>
      <div className='flex flex-col'>
        <div className='flex flex-row'>
          <DirectoryBrowser
            id='localFolderDir'
            path={settings === undefined ? undefined : settings.localFolderSettings.dir}
          />
          <p>&nbsp;&nbsp;</p>
          <Button
            text={t('settingsUploadItem09')}
            width={'auto'}
            onClick={(e) => {
              postMessage(
                'ShowFolder',
                settings === undefined ? 'C:\\' : settings.localFolderSettings.dir,
              );
            }}
          />
        </div>
      </div>
    </div>
  );
};

const Custom: React.FC<Props> = ({ settings, updateSettings }) => {
  const { t } = useTranslation();
  return (
    <div className='flex flex-col gap-2 font-medium text-base'>
      <div className='font-semibold'> {t('settingsUploadItem04')}</div>
      <div className='flex flex-col'>
        URL
        <input
          className={`field w-64`}
          type='email'
          defaultValue={settings === undefined ? '' : settings.customUploaderSettings.url}
          onBlur={(e) => {
            if (settings !== undefined) settings.customUploaderSettings.url = e.target.value;
            updateSettings();
          }}
        />
      </div>
      <div className='flex flex-col'>
        {t('settingsUploadItem10')}
        <DropDownMenu
          text={settings === undefined ? 'POST' : settings!.customUploaderSettings.method}
          width={'auto'}
          zIndex={52}
          items={[
            {
              name: 'POST',
              onClick: () => {
                settings!.customUploaderSettings.method = 'POST';
                updateSettings();
              },
            },
            {
              name: 'PUT',
              onClick: () => {
                settings!.customUploaderSettings.method = 'PUT';
                updateSettings();
              },
            },
            {
              name: 'PATCH',
              onClick: () => {
                settings!.customUploaderSettings.method = 'PATCH';
                updateSettings();
              },
            },
          ]}
        />
      </div>
      <div className='flex flex-col'>
        {t('settingsUploadItem11')}
        {settings === undefined ? (
          <></>
        ) : (
          settings.customUploaderSettings.headers.map((header, index) => {
            return (
              <div className='flex flex-row gap-2 py-2'>
                <input
                  className={`field w-16`}
                  type='text'
                  placeholder='Key'
                  defaultValue={header.Key}
                  onBlur={(e) => {
                    if (settings !== undefined)
                      settings.customUploaderSettings.headers[index].Key = e.target.value;
                    updateSettings();
                  }}
                />
                <input
                  className={`field w-32`}
                  type='text'
                  placeholder='Value'
                  defaultValue={header.Value}
                  onBlur={(e) => {
                    if (settings !== undefined)
                      settings.customUploaderSettings.headers[index].Value = e.target.value;
                    updateSettings();
                  }}
                />
                <Button
                  text={t('settingsUploadItem12')}
                  width={'auto'}
                  onClick={(e) => {
                    if (settings !== undefined)
                      settings.customUploaderSettings.headers.splice(index, 1);
                    updateSettings();
                  }}
                />
              </div>
            );
          })
        )}
        <Button
          text={t('settingsUploadItem13')}
          width={'auto'}
          onClick={(e) => {
            if (settings !== undefined)
              settings.customUploaderSettings.headers.push({
                Key: '',
                Value: '',
              });
            updateSettings();
          }}
        />
      </div>
      <div className='flex flex-col'>
        {t('settingsUploadItem14')}
        {settings === undefined ? (
          <></>
        ) : (
          settings.customUploaderSettings.urlparams.map((params, index) => {
            return (
              <div className='flex flex-row gap-2 py-2'>
                <input
                  className={`field w-16`}
                  type='text'
                  placeholder='Key'
                  defaultValue={params.Key}
                  onBlur={(e) => {
                    if (settings !== undefined)
                      settings.customUploaderSettings.urlparams[index].Key = e.target.value;
                    updateSettings();
                  }}
                />
                <input
                  className={`field w-32`}
                  type='text'
                  placeholder='Value'
                  defaultValue={params.Value}
                  onBlur={(e) => {
                    if (settings !== undefined)
                      settings.customUploaderSettings.urlparams[index].Value = e.target.value;
                    updateSettings();
                  }}
                />
                <Button
                  text={t('settingsUploadItem12')}
                  width={'auto'}
                  onClick={(e) => {
                    if (settings !== undefined)
                      settings.customUploaderSettings.urlparams.splice(index, 1);
                    updateSettings();
                  }}
                />
              </div>
            );
          })
        )}
        <Button
          text={t('settingsUploadItem15')}
          width={'auto'}
          onClick={(e) => {
            if (settings !== undefined)
              settings.customUploaderSettings.urlparams.push({
                Key: '',
                Value: '',
              });
            updateSettings();
          }}
        />
      </div>
      <div className='flex flex-col'>
        {t('settingsUploadItem16')}
        <DropDownMenu
          text={settings === undefined ? 'JSON' : settings!.customUploaderSettings.responseType}
          width={'auto'}
          zIndex={52}
          items={[
            {
              name: 'JSON',
              onClick: () => {
                settings!.customUploaderSettings.responseType = 'JSON';
                updateSettings();
              },
            },
            {
              name: 'TEXT',
              onClick: () => {
                settings!.customUploaderSettings.responseType = 'TEXT';
                updateSettings();
              },
            },
          ]}
        />
      </div>
      <div className='flex flex-col'>
        {t('settingsUploadItem17')}
        <input
          className={`field w-64`}
          type='text'
          defaultValue={settings === undefined ? '' : settings.customUploaderSettings.responsePath}
          onBlur={(e) => {
            if (settings !== undefined)
              settings.customUploaderSettings.responsePath = e.target.value;
            updateSettings();
          }}
        />
        <p className='text-xs text-muted'>
          {t('settingsUploadItem18')}{' '}
          <a
            href='https://jsonpath.com/'
            style={{ color: 'rgb(var(--accent-text))' }}
            target='_blank'
            rel='noreferrer'
          >
            JSONPath
          </a>
          {/*or  <a href="http://xpather.com/" target="_blank" rel="noreferrer">XPath</a>*/}
        </p>
      </div>
    </div>
  );
};

export default Upload;
