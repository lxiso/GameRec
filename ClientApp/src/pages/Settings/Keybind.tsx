import { useState } from 'react';
import { useTranslation } from 'react-i18next';

import KeybindSelector from '../../components/KeybindSelector';
import { Block, Group, Notice, Row, SettingsPage, Toggle } from '../../components/SettingsParts';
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
    <SettingsPage>
      {capabilities && !capabilities.hook.running && (
        <Notice>
          {t('stage2HookDown')} {capabilities.hook.error}
        </Notice>
      )}

      <Group title={t('stage2Scope')} note={isGame ? t('stage2GameScopeHelp') : undefined}>
        <Block>
          <div className='flex flex-wrap items-center gap-2'>
            <select
              id='keybind-scope'
              aria-label={t('stage2Scope')}
              className='field mr-auto max-w-full'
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
              className='field w-48'
              value={newGame}
              onChange={(e) => setNewGame(e.target.value)}
              onKeyDown={(e) => e.key === 'Enter' && addGame()}
            />
            <button type='button' className='btn' disabled={!newGame.trim()} onClick={addGame}>
              {t('stage2AddGameProfile')}
            </button>
          </div>
        </Block>
      </Group>

      <Group title={t('settingsKeybindsItem01')} note={t('stage2KeysReachGame')}>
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
      </Group>

      <Group title={t('stage2ClipShortcuts')} note={t('stage2ClipShortcutsHelp')}>
        {isGame && (
          <Toggle
            label={t('stage2OwnClipList')}
            checked={clipListIsOwn}
            onChange={(own) => {
              if (!userSettings) return;
              const { overrides } = userSettings.gameProfiles![scope];
              if (own) overrides.clipHotkeys = clipList.map((c) => ({ ...c, keys: [...c.keys] }));
              else delete overrides.clipHotkeys;
              updateSettings();
            }}
          />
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
                <div className='flex items-center gap-2 text-[13px] text-muted'>
                  <label htmlFor={`secs-${clip.id}`}>{t('stage2Seconds')}</label>
                  <input
                    id={`secs-${clip.id}`}
                    type='number'
                    min={0}
                    className='field w-24 py-1'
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
          <Row as='div' label={<label htmlFor='new-clip-seconds'>{t('stage2Seconds')}</label>}>
            <span className='flex items-center gap-2'>
              <input
                id='new-clip-seconds'
                type='number'
                min={0}
                className='field w-24'
                value={newSeconds}
                onChange={(e) => setNewSeconds(Math.max(0, parseInt(e.target.value) || 0))}
              />
              <button
                type='button'
                className='btn'
                onClick={() => mutateClips((list) => [...list, newClipHotkey(list, newSeconds)])}
              >
                {t('stage2AddClipShortcut')}
              </button>
            </span>
          </Row>
        )}
        {capabilities &&
          !capabilities.buffer.promisesLongestClip &&
          clipList.some((c) => !c.disabled && c.keys.length > 0) && (
            <div role='status' className='py-3 text-warn' data-testid='capacity-warning'>
              {capabilities.buffer.uncertain
                ? t('stage2CapacityUncertain')
                : t('stage2CapacityShort', { seconds: Math.floor(capabilities.buffer.capacitySec) })}
            </div>
          )}
      </Group>
    </SettingsPage>
  );
};

export default Keybind;
