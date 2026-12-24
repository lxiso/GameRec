import { useTranslation } from 'react-i18next';
import { Group, Row, SettingsPage } from '../../components/SettingsParts';
import { postMessage } from '../../helpers/messenger';

const LIBRARIES = [
  ['OBS Studio (libobs)', 'https://obsproject.com'],
  ['FFmpeg', 'https://ffmpeg.org'],
  ['7-zip', 'https://www.7-zip.org'],
  ['Velopack', 'https://velopack.io'],
  ['NHotkey', 'https://github.com/thomaslevesque/NHotkey'],
  ['Tailwind', 'https://tailwindcss.com'],
  ['Archivo', 'https://github.com/Omnibus-Type/Archivo'],
];

const Link: React.FC<{ to: string }> = ({ to }) => (
  <button
    type='button'
    className='break-all rounded text-left text-accent-text hover:underline'
    onClick={() => postMessage('ShowFolder', to)}
  >
    {to.replace(/^https:\/\/(www\.)?/, '')}
  </button>
);

export const About: React.FC = () => {
  const { t } = useTranslation();

  return (
    <SettingsPage>
      <Group title={t('settingsHelpItem01')}>
        <Row as='div' label={t('settingsHelpItem03')} note={t('settingsHelpItem04')}>
          <button
            type='button'
            className='btn'
            onClick={() => postMessage('ShowFolder', 'https://github.com/lxiso/ReClutch/issues')}
          >
            {t('settingsHelpItem05')}
          </button>
        </Row>
        <Row as='div' label={t('settingsHelpItem09')} note={t('settingsHelpItem10')}>
          <button type='button' className='btn' onClick={() => postMessage('ShowLogs')}>
            {t('settingsHelpItem11')}
          </button>
        </Row>
      </Group>

      <Group title={t('settingsAboutItem01')} note={t('settingsAboutItem02')}>
        <Row as='div' label='ReClutch'>
          <Link to='https://github.com/lxiso/ReClutch' />
        </Row>
        <Row as='div' label='RePlays'>
          <Link to='https://github.com/lulzsun/RePlays' />
        </Row>
        <Row as='div' label={t('settingsAboutItem06').replace(/:$/, '')}>
          <Link to='https://github.com/lulzsun/RePlays/graphs/contributors' />
        </Row>
        <Row as='div' label={t('settingsAboutItem08')} note='GNU GPL 3'>
          <button type='button' className='btn' onClick={() => postMessage('ShowLicense')}>
            {t('settingsAboutItem09')}
          </button>
        </Row>
      </Group>

      <Group title={t('settingsAboutItem07')}>
        {LIBRARIES.map(([name, link]) => (
          <Row key={name} as='div' label={name}>
            <Link to={link} />
          </Row>
        ))}
      </Group>
    </SettingsPage>
  );
};

export default About;
