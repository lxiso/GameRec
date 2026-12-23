import { useState } from 'react';
import { useTranslation } from 'react-i18next';

import { Capabilities, optionLabel, useCapabilities, visibleOptions } from '../helpers/capabilities';

interface Props {
  userSettings: UserSettings | undefined;
  updateSettings: () => void;
}

type FieldKind = 'bool' | 'number' | 'select';
interface Field {
  key: keyof ProfileOverrides;
  label: string;
  kind: FieldKind;
  // what takes effect: now (while recording) or on the next recording. Shown so the user is not surprised
  live?: boolean;
  options?: (c: Capabilities | undefined, effective: CaptureSettings) => { value: string; label: string; disabled?: boolean }[];
  needs?: (c: Capabilities | undefined) => boolean;
}

const MODES = ['automatic', 'whitelist', 'manual', 'off'];

function fields(t: (key: string) => string, settings: CaptureSettings): Field[] {
  return [
    {
      key: 'recordingMode',
      label: t('stage2FieldRecordingMode'),
      kind: 'select',
      live: true,
      options: () => MODES.map((m) => ({ value: m, label: m })),
    },
    { key: 'useReplayBuffer', label: t('settingsCaptureItem32') + ' (' + t('settingsCaptureItem30') + ')', kind: 'bool' },
    { key: 'replayBufferDuration', label: t('settingsCaptureItem33') + ' (s)', kind: 'number' },
    {
      key: 'replayBufferSizeMode',
      label: t('stage2FieldBufferSizeMode'),
      kind: 'select',
      options: () => [
        { value: 'manual', label: t('stage2SizeManual') },
        { value: 'auto', label: t('stage2SizeAuto') },
      ],
    },
    { key: 'replayBufferSize', label: t('settingsCaptureItem34') + ' (MB)', kind: 'number' },
    {
      key: 'resolution',
      label: t('settingsCaptureItem12'),
      kind: 'select',
      options: (c, eff) => visibleOptions(c?.resolutions, eff.resolution).map((o) => ({ value: String(o.value), label: optionLabel(o, t) + 'p', disabled: !o.selectable })),
    },
    {
      key: 'frameRate',
      label: t('settingsCaptureItem13'),
      kind: 'select',
      options: (c, eff) => visibleOptions(c?.frameRates, eff.frameRate).map((o) => ({ value: String(o.value), label: optionLabel(o, t) + ' FPS', disabled: !o.selectable })),
    },
    { key: 'bitRate', label: t('settingsCaptureItem14'), kind: 'number' },
    {
      key: 'encoder',
      label: t('settingsCaptureItem15'),
      kind: 'select',
      options: () => settings.encodersCache.map((e) => ({ value: e, label: e })),
    },
    { key: 'captureGameAudio', label: t('settingsCaptureItem37'), kind: 'bool' },
    {
      key: 'sourceMode',
      label: t('stage2FieldSourceMode'),
      kind: 'select',
      options: (c) => (c?.sourceModes ?? []).map((m) => ({ value: m.mode, label: m.selectable ? m.mode : `${m.mode} (${t('stage2Unavailable')})`, disabled: !m.selectable })),
    },
    { key: 'bookmarkSavesClip', label: t('stage2FieldBookmarkSavesClip'), kind: 'bool', live: true },
    {
      key: 'focusLossPolicy',
      label: t('stage2FieldFocusLoss'),
      kind: 'select',
      live: true,
      needs: (c) => c?.features.sceneSwitch === true,
      options: () => [
        { value: 'keep', label: 'keep' },
        { value: 'monitor', label: 'monitor' },
      ],
    },
  ];
}

export const ProfilePanel: React.FC<Props> = ({ userSettings, updateSettings }) => {
  const { t } = useTranslation();
  const [scope, setScope] = useState('');
  const [name, setName] = useState('');
  const games = Object.keys(userSettings?.gameProfiles ?? {});
  const capabilities = useCapabilities(scope || 'global', userSettings);
  const global = userSettings?.captureSettings;
  const overrides: ProfileOverrides | undefined = scope ? userSettings?.gameProfiles?.[scope]?.overrides : undefined;

  if (!userSettings || !global) return null;
  const all = fields(t, global).filter((f) => !f.needs || f.needs(capabilities));
  // what the game would start with: its overrides over the global settings. The options keep the value it has
  // even when the machine would not offer it today
  const effectiveSettings = { ...global, ...(overrides ?? {}) } as CaptureSettings;

  function addProfile() {
    const title = name.trim();
    if (!title || !userSettings) return;
    userSettings.gameProfiles ??= {};
    userSettings.gameProfiles[title] ??= { overrides: {} };
    setName('');
    setScope(title);
    updateSettings();
  }

  function removeProfile() {
    if (!userSettings?.gameProfiles || !scope) return;
    delete userSettings.gameProfiles[scope];
    setScope('');
    updateSettings();
  }

  function setOverride(key: keyof ProfileOverrides, value: unknown) {
    if (!overrides) return;
    (overrides as Record<string, unknown>)[key] = value;
    updateSettings();
  }

  function restore(key: keyof ProfileOverrides) {
    if (!overrides) return;
    delete (overrides as Record<string, unknown>)[key];
    updateSettings();
  }

  const effective = (key: keyof ProfileOverrides) => (overrides as Record<string, unknown> | undefined)?.[key] ?? (global as unknown as Record<string, unknown>)[key];

  return (
    <div className='flex flex-col gap-2 font-medium text-base pb-7 mt-6' data-testid='profile-panel'>
      <h1 className='font-semibold text-2xl'>{t('stage2GameProfiles')}</h1>
      <span className='font-normal text-sm text-gray-700 dark:text-gray-400'>{t('stage2GameProfilesHelp')}</span>

      <div className='flex flex-row items-center gap-2'>
        <label htmlFor='profile-scope'>{t('stage2Scope')}</label>
        <select
          id='profile-scope'
          className='px-2 py-1 text-sm bg-white text-gray-700 border border-gray-500 rounded-md'
          value={scope}
          onChange={(e) => setScope(e.target.value)}
        >
          <option value=''>{t('stage2Global')}</option>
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
          value={name}
          onChange={(e) => setName(e.target.value)}
        />
        <button type='button' className='px-3 py-1 text-sm border rounded-md border-gray-500' onClick={addProfile}>
          {t('stage2AddGameProfile')}
        </button>
        {scope && (
          <button type='button' className='px-3 py-1 text-sm border rounded-md border-gray-500' onClick={removeProfile}>
            {t('stage2RemoveProfile')}
          </button>
        )}
      </div>

      {scope === '' && <span className='font-normal text-sm'>{t('stage2PickAGame')}</span>}

      {scope !== '' && overrides && (
        <table className='text-sm font-normal'>
          <tbody>
            {all.map((f) => {
              const own = (overrides as Record<string, unknown>)[f.key] !== undefined;
              const value = effective(f.key);
              return (
                <tr key={f.key} className='align-middle'>
                  <td className='pr-4 py-1'>
                    <label className='inline-flex items-center'>
                      <input
                        type='checkbox'
                        className='h-4 w-4 mr-2'
                        aria-label={`${t('stage2Override')} ${f.label}`}
                        checked={own}
                        onChange={(e) => (e.target.checked ? setOverride(f.key, value ?? (f.kind === 'bool' ? false : f.kind === 'number' ? 0 : '')) : restore(f.key))}
                      />
                      {f.label}
                    </label>
                  </td>
                  <td className='pr-4 py-1'>
                    {f.kind === 'bool' && (
                      <input type='checkbox' className='h-4 w-4' aria-label={f.label} disabled={!own} checked={Boolean(value)} onChange={(e) => setOverride(f.key, e.target.checked)} />
                    )}
                    {f.kind === 'number' && (
                      <input
                        type='number'
                        aria-label={f.label}
                        disabled={!own}
                        className='w-24 px-2 py-1 bg-white text-gray-700 border border-gray-500 rounded-md'
                        defaultValue={Number(value)}
                        key={`${scope}-${f.key}-${own}`}
                        onBlur={(e) => setOverride(f.key, Math.max(1, parseInt(e.target.value) || 1))}
                      />
                    )}
                    {f.kind === 'select' && (
                      <select
                        aria-label={f.label}
                        disabled={!own}
                        className='px-2 py-1 bg-white text-gray-700 border border-gray-500 rounded-md'
                        value={String(value)}
                        onChange={(e) => setOverride(f.key, ['resolution', 'frameRate'].includes(f.key) ? parseInt(e.target.value) : e.target.value)}
                      >
                        {(f.options?.(capabilities, effectiveSettings) ?? []).map((o) => (
                          <option key={o.value} value={o.value} disabled={o.disabled}>
                            {o.label}
                          </option>
                        ))}
                      </select>
                    )}
                  </td>
                  <td className='py-1 text-gray-600'>
                    {own ? (
                      <button type='button' className='underline' onClick={() => restore(f.key)}>
                        {t('stage2RestoreInheritance')}
                      </button>
                    ) : (
                      t('stage2Inherited')
                    )}
                    {f.live === false || f.live === undefined ? ` · ${t('stage2NextRecording')}` : ''}
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      )}

      {capabilities && (
        <div className='text-sm font-normal' data-testid='buffer-capacity'>
          {t('stage2BufferCapacity', { seconds: Math.floor(capabilities.buffer.capacitySec), size: capabilities.buffer.maxSizeMb })}
          {capabilities.buffer.uncertain && <span className='text-yellow-600'> {t('stage2CapacityUncertain')}</span>}
          {capabilities.buffer.warnings.includes('size_limits_buffer') && <div className='text-yellow-600'>{t('stage2SizeLimitsBuffer')}</div>}
        </div>
      )}
      {capabilities?.warnings
        .filter((w) => w.code !== 'size_limits_buffer' && w.code !== 'capacity_uncertain' && !w.code.endsWith('exceeds_capacity'))
        .map((w, i) => (
          <div key={i} className='text-sm font-normal text-yellow-600'>
            {t(`stage2Warn_${w.code}`, { defaultValue: w.code })}
            {w.detail ? ` (${w.detail})` : ''}
          </div>
        ))}
    </div>
  );
};

export default ProfilePanel;
