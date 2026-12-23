import { useTranslation } from 'react-i18next';

import { NavLink, Route, HashRouter as Router, Switch } from 'react-router-dom';
import About from './Settings/About';
import Storage from './Settings/Storage';
import Capture from './Settings/Capture';
import General from './Settings/General';
import Help from './Settings/Help';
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

export const Settings: React.FC<Props> = ({ userSettings, setUserSettings }) => {
  const { t } = useTranslation();

  function updateSettings() {
    postMessage('UpdateSettings', userSettings);
    let newSettings = Object.assign({}, userSettings);
    setUserSettings(newSettings);
  }
  return (
    <Router>
      <div className='flex flex-col h-full'>
        <h1 className='page-title' style={{ height: '50px' }}>
          {t('settingsTitle')}
        </h1>
        <div style={{ height: 'calc(100% - 50px)' }} className='flex flex-row'>
          <div className='flex h-full w-52 flex-none flex-col gap-0.5 overflow-y-auto pr-6'>
            <NavLink
              to='/settings/General'
              className='section-link'
            >
              {t('settingsItem01')}
            </NavLink>
            <NavLink
              to='/settings/Capture'
              className='section-link'
            >
              {t('settingsItem02')}
            </NavLink>
            <NavLink
              to='/settings/Clip'
              className='section-link'
            >
              {t('settingsItem09')}
            </NavLink>
            <NavLink
              to='/settings/Highlights'
              className='section-link'
            >
              {t('settingsItem10')}
            </NavLink>
            <NavLink
              to='/settings/Detection'
              className='section-link'
            >
              {t('settingsItem03')}
            </NavLink>
            <NavLink
              to='/settings/Keybinds'
              className='section-link'
            >
              {t('settingsItem04')}
            </NavLink>
            <NavLink
              to='/settings/Upload'
              className='section-link'
            >
              {t('settingsItem05')}
            </NavLink>
            <NavLink
              to='/settings/Storage'
              className='section-link'
            >
              {t('settingsItem06')}
            </NavLink>
            <NavLink
              to='/settings/Help'
              className='section-link'
            >
              {t('settingsItem07')}
            </NavLink>
            <NavLink
              to='/settings/About'
              className='section-link'
            >
              {t('settingsItem08')}
            </NavLink>
          </div>
          <div className='flex-auto overflow-auto h-full w-full p-7 pt-0 pb-0'>
            <Switch>
              <Route exact path='/settings/general'>
                <General updateSettings={updateSettings} settings={userSettings?.generalSettings} />
              </Route>
              <Route exact path='/settings/capture'>
                <Capture updateSettings={updateSettings} settings={userSettings?.captureSettings} device={userSettings?.generalSettings?.device} />
                <ProfilePanel userSettings={userSettings} updateSettings={updateSettings} />
              </Route>
              <Route exact path='/settings/clip'>
                <Clip updateSettings={updateSettings} settings={userSettings?.clipSettings} device={userSettings?.generalSettings?.device}/>
              </Route>
              <Route exact path='/settings/highlights'>
                <Highlights updateSettings={updateSettings} settings={userSettings?.highlightSettings} captureSettings={userSettings?.captureSettings} />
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
              <Route exact path='/settings/help'>
                <Help />
              </Route>
              <Route exact path='/settings/about'>
                <About />
              </Route>
            </Switch>
          </div>
        </div>
      </div>
    </Router>
  );
};

export default Settings;
