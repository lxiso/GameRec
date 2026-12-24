import { useTranslation } from 'react-i18next';
import { NavLink, Redirect, Route, HashRouter as Router, Switch } from 'react-router-dom';
import About from './Settings/About';
import Storage from './Settings/Storage';
import Capture from './Settings/Capture';
import General from './Settings/General';
import Upload from './Settings/Upload';
import Detection from './Settings/Detection';
import KeyBind from './Settings/Keybind';
import { postMessage } from '../helpers/messenger';
import { Clip } from './Settings/Clip';
import Highlights from './Settings/Highlights';
import ProfilePanel from '../components/ProfilePanel';

interface Props {
  userSettings: UserSettings | undefined;
  setUserSettings: React.Dispatch<React.SetStateAction<UserSettings | undefined>>;
}

const PAGES = [
  ['General', 'settingsItem01'],
  ['Capture', 'settingsItem02'],
  ['Detection', 'settingsItem03'],
  ['Highlights', 'settingsItem10'],
  ['Clip', 'settingsItem09'],
  ['Keybinds', 'settingsItem04'],
  ['Storage', 'settingsItem06'],
  ['Upload', 'settingsItem05'],
  ['About', 'settingsHelpAbout'],
];

export const Settings: React.FC<Props> = ({ userSettings, setUserSettings }) => {
  const { t } = useTranslation();

  function updateSettings() {
    postMessage('UpdateSettings', userSettings);
    let newSettings = Object.assign({}, userSettings);
    setUserSettings(newSettings);
  }
  return (
    <Router>
      <div className='flex h-full flex-col gap-4'>
        <h1 className='page-title'>{t('settingsTitle')}</h1>
        {/* the sections are beside the page, or in a row over it when the window is narrow */}
        <div className='flex min-h-0 flex-1 flex-col gap-4 md:flex-row md:gap-8'>
          <nav
            aria-label={t('settingsTitle')}
            className='flex flex-none flex-wrap gap-0.5 md:w-44 md:flex-col md:flex-nowrap md:overflow-y-auto'
          >
            {PAGES.map(([page, name]) => (
              <NavLink key={page} to={`/settings/${page}`} className='section-link'>
                {t(name)}
              </NavLink>
            ))}
          </nav>
          <div className='min-h-0 min-w-0 flex-1 overflow-y-auto pr-2'>
            <Switch>
              <Route exact path='/settings/general'>
                <General updateSettings={updateSettings} settings={userSettings?.generalSettings} />
              </Route>
              <Route exact path='/settings/capture'>
                <Capture
                  updateSettings={updateSettings}
                  settings={userSettings?.captureSettings}
                  device={userSettings?.generalSettings?.device}
                />
                <ProfilePanel userSettings={userSettings} updateSettings={updateSettings} />
              </Route>
              <Route exact path='/settings/clip'>
                <Clip
                  updateSettings={updateSettings}
                  settings={userSettings?.clipSettings}
                  device={userSettings?.generalSettings?.device}
                />
              </Route>
              <Route exact path='/settings/highlights'>
                <Highlights
                  updateSettings={updateSettings}
                  settings={userSettings?.highlightSettings}
                  captureSettings={userSettings?.captureSettings}
                />
              </Route>
              <Route exact path='/settings/detection'>
                <Detection
                  updateSettings={updateSettings}
                  settings={userSettings?.detectionSettings}
                />
              </Route>
              <Route exact path='/settings/keybinds'>
                <KeyBind updateSettings={updateSettings} userSettings={userSettings} />
              </Route>
              <Route exact path='/settings/upload'>
                <Upload updateSettings={updateSettings} settings={userSettings?.uploadSettings} />
              </Route>
              <Route exact path='/settings/storage'>
                <Storage updateSettings={updateSettings} settings={userSettings?.storageSettings} />
              </Route>
              <Route exact path='/settings/about'>
                <About />
              </Route>
              <Redirect from='/settings/help' to='/settings/About' />
            </Switch>
          </div>
        </div>
      </div>
    </Router>
  );
};

export default Settings;
