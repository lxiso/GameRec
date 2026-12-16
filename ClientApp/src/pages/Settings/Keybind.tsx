import { useState } from 'react';
import { useTranslation } from 'react-i18next';

import KeybindSelector from '../../components/KeybindSelector';
import { useCapabilities } from '../../helpers/capabilities';
import { conflictsOf, findConflicts, HotkeyBinding, newClipHotkey } from '../../helpers/hotkeys';

interface Props {
  updateSettings: () => void;
  userSettings: UserSettings | undefined;
}

const FIXED_LABELS: { [id: string]: string } = {
  StartStopRecording: 'settingsKeybindsToggleRecording',
  CreateBookmark: 'settingsKeybindsCreateBookmark',
  TakeScreenshot: 'settingsKeybindsScreenshot',
  SwitchGame: 'settingsKeybindsSwitchGame',
};

const FIXED_DEFAULTS: { [id: string]: string[] } = {
  StartStopRecording: ['LeftControl', 'F9'],
  CreateBookmark: ['F8'],
  TakeScreenshot: [],
  SwitchGame: [],
};

export const Keybind: React.FC<Props> = ({ userSettings, updateSettings }) => {
  const { t } = useTranslation();
  const [scope, setScope] = useState('global');
  const [newGame, setNewGame] = useState('');
  const [newSeconds, setNewSeconds] = useState(30);
  // the capabilities say which actions exist in this build and with these settings; asked again whenever
  // the settings change, since the conflicts are those of what is saved
  const capabilities = useCapabilities('global', userSettings);

  const settings = userSettings?.keybindSettings;
  const profiles = userSettings?.gameProfiles ?? {};
  const games = Object.keys(profiles);
  const isGame = scope !== 'global';
  const overrides: ProfileOverrides | undefined = isGame ? profiles[scope]?.overrides : undefined;

  const fixedIds = capabilities?.fixedActions ?? ['StartStopRecording', 'CreateBookmark'];

  // what is live in the chosen scope: the game's own clip list replaces the global one, its keys replace the
  // action's
  const clipList: ClipHotkey[] = (isGame ? overrides?.clipHotkeys : undefined) ?? userSettings?.clipHotkeys ?? [];
  const clipListIsOwn = isGame && overrides?.clipHotkeys !== undefined;

  function fixedKeybind(id: string) {
    const own = isGame ? overrides?.keybinds?.[id] : undefined;
    const saved = settings?.[id];
    return own ?? saved ?? { keys: FIXED_DEFAULTS[id] ?? [], disabled: false };
  }

  const bindings: HotkeyBinding[] = [
    ...fixedIds.map((id) => ({ id, keys: fixedKeybind(id).keys, disabled: fixedKeybind(id).disabled })),
    ...clipList.map((c) => ({ id: c.id, keys: c.keys, disabled: c.disabled })),
  ];
  const conflicts = findConflicts(bindings);
  const editId = (id: string) => (isGame ? `${scope}::${id}` : id);

  function setFixedEnabled(id: string, enabled: boolean) {
    if (!userSettings) return;
    if (isGame) {
      const gp = (userSettings.gameProfiles ??= {});
      gp[scope].overrides.keybinds ??= {};
      gp[scope].overrides.keybinds![id] = { keys: fixedKeybind(id).keys, disabled: !enabled };
    } else {
      userSettings.keybindSettings[id] = { keys: fixedKeybind(id).keys, disabled: !enabled };
    }
    updateSettings();
  }

  function mutateClips(change: (list: ClipHotkey[]) => ClipHotkey[]) {
    if (!userSettings) return;
    const next = change(clipList.map((c) => ({ ...c })));
    if (isGame) userSettings.gameProfiles![scope].overrides.clipHotkeys = next;
    else userSettings.clipHotkeys = next;
    updateSettings();
  }

  function addGame() {
    const name = newGame.trim();
    if (!userSettings || name.length === 0) return;
    userSettings.gameProfiles ??= {};
    userSettings.gameProfiles[name] ??= { overrides: {} };
    setNewGame('');
    setScope(name);
    updateSettings();
  }

  return (
    <div className='flex flex-col gap-2 font-medium text-base pb-7'>
      <h1 className='font-semibold text-2xl'>{t('settingsKeybindsItem01')}</h1>

      {capabilities && !capabilities.hook.running && (
        <div role='alert' className='bg-red-600 text-white text-sm font-normal px-3 py-2'>
          {t('stage2HookDown')} {capabilities.hook.error}
        </div>
      )}
      <span className='font-normal text-sm text-gray-700 dark:text-gray-400'>{t('stage2KeysReachGame')}</span>

      <div className='flex flex-row items-center gap-2'>
        <label htmlFor='keybind-scope'>{t('stage2Scope')}</label>
        <select
          id='keybind-scope'
          className='px-2 py-1 text-sm bg-white text-gray-700 border border-gray-500 rounded-md'
          value={scope}
          onChange={(e) => setScope(e.target.value)}
        >
          <option value='global'>{t('stage2Global')}</option>
          {games.map((g) => (
            <option key={g} value={g}>
              {g}
            </option>
          ))}
        </select>
        <input
          type='text'
          aria-label={t('stage2GameName')}
          placeholder={t('stage2GameName')}
          className='px-2 py-1 text-sm bg-white text-gray-700 border border-gray-500 rounded-md'
          value={newGame}
          onChange={(e) => setNewGame(e.target.value)}
        />
        <button type='button' className='px-3 py-1 text-sm border rounded-md border-gray-500' onClick={addGame}>
          {t('stage2AddGameProfile')}
        </button>
      </div>
      {isGame && <span className='font-normal text-sm'>{t('stage2GameScopeHelp')}</span>}

      {fixedIds.map((id) => (
        <KeybindSelector
          key={`${scope}-${id}`}
          label={t(FIXED_LABELS[id] ?? id)}
          editId={editId(id)}
          keybind={fixedKeybind(id)}
          conflicts={conflictsOf(conflicts, id)}
          onToggleEnabled={(enabled) => setFixedEnabled(id, enabled)}
        />
      ))}

      <h2 className='font-semibold text-xl mt-4'>{t('stage2ClipShortcuts')}</h2>
      <span className='font-normal text-sm text-gray-700 dark:text-gray-400'>{t('stage2ClipShortcutsHelp')}</span>
      {isGame && (
        <label className='inline-flex items-center font-normal text-sm'>
          <input
            type='checkbox'
            className='h-4 w-4 mr-2'
            checked={clipListIsOwn}
            onChange={(e) => {
              if (!userSettings) return;
              if (e.target.checked) userSettings.gameProfiles![scope].overrides.clipHotkeys = clipList.map((c) => ({ ...c, keys: [...c.keys] }));
              else delete userSettings.gameProfiles![scope].overrides.clipHotkeys;
              updateSettings();
            }}
          />
          {t('stage2OwnClipList')}
        </label>
      )}
      {(!isGame || clipListIsOwn) &&
        clipList.map((clip, i) => (
          <KeybindSelector
            key={`${scope}-${clip.id}`}
            label={clip.label}
            editId={editId(clip.id)}
            keybind={{ keys: clip.keys, disabled: clip.disabled }}
            conflicts={conflictsOf(conflicts, clip.id)}
            onToggleEnabled={(enabled) => mutateClips((list) => ((list[i].disabled = !enabled), list))}
            onLabelChange={(label) => mutateClips((list) => ((list[i].label = label), list))}
            onRemove={() => mutateClips((list) => list.filter((_, j) => j !== i))}
            extra={
              <div className='pb-2 text-sm font-normal flex flex-row items-center gap-2'>
                <label htmlFor={`secs-${clip.id}`}>{t('stage2Seconds')}</label>
                <input
                  id={`secs-${clip.id}`}
                  type='number'
                  min={0}
                  className='w-24 px-2 py-1 bg-white text-gray-700 border border-gray-500 rounded-md'
                  defaultValue={clip.seconds}
                  onBlur={(e) => {
                    const v = Math.max(0, parseInt(e.target.value) || 0);
                    mutateClips((list) => ((list[i].seconds = v), list));
                  }}
                />
                <span>{clip.seconds === 0 ? t('stage2WholeBuffer') : ''}</span>
              </div>
            }
          />
        ))}
      {(!isGame || clipListIsOwn) && (
        <div className='flex flex-row items-center gap-2 text-sm font-normal'>
          <label htmlFor='new-clip-seconds'>{t('stage2Seconds')}</label>
          <input
            id='new-clip-seconds'
            type='number'
            min={0}
            className='w-24 px-2 py-1 bg-white text-gray-700 border border-gray-500 rounded-md'
            value={newSeconds}
            onChange={(e) => setNewSeconds(Math.max(0, parseInt(e.target.value) || 0))}
          />
          <button
            type='button'
            className='px-3 py-1 border rounded-md border-gray-500'
            onClick={() => mutateClips((list) => [...list, newClipHotkey(list, newSeconds)])}
          >
            {t('stage2AddClipShortcut')}
          </button>
        </div>
      )}

      {capabilities && !capabilities.buffer.promisesLongestClip && clipList.some((c) => !c.disabled && c.keys.length > 0) && (
        <div role='status' className='text-yellow-600 text-sm font-normal' data-testid='capacity-warning'>
          {capabilities.buffer.uncertain ? t('stage2CapacityUncertain') : t('stage2CapacityShort', { seconds: Math.floor(capabilities.buffer.capacitySec) })}
        </div>
      )}
    </div>
  );
};

export default Keybind;
