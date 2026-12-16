import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { useState } from 'react';
import { HashRouter } from 'react-router-dom';
import { beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
const listeners: ((e: Event) => void)[] = [];
vi.mock('../../helpers/messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data: JSON.parse(JSON.stringify(data ?? null)) }),
  addEventListener: (_: string, handler: (e: Event) => void) => listeners.push(handler),
  removeEventListener: (_: string, handler: (e: Event) => void) => {
    const i = listeners.indexOf(handler);
    if (i >= 0) listeners.splice(i, 1);
  },
}));
vi.mock('../../internationalization/i18n', () => ({
  default: {},
  languages: [{ code: 'en', name: 'English' }],
  getLanguageName: () => 'English',
}));
vi.mock('react-i18next', () => ({
  // interpolation is visible in the key, so the tests can tell the values apart
  useTranslation: () => ({ t: (key: string, opts?: any) => (opts && !opts.defaultValue ? `${key} ${JSON.stringify(opts)}` : key) }),
}));

import Settings from '../Settings';

const baseCapabilities = {
  game: null,
  platform: 'windows',
  hook: { running: true },
  sourceModes: [
    { mode: 'game', selectable: true },
    { mode: 'window', selectable: false, reason: 'not verified' },
    { mode: 'monitor', selectable: true },
  ],
  resolutions: [
    { value: 720, state: 'Unverified', selectable: true },
    { value: 1080, state: 'Unverified', selectable: true },
    { value: 1440, state: 'Unverified', selectable: true },
    { value: 2160, state: 'NeedsProbe', selectable: false },
  ],
  frameRates: [
    { value: 30, state: 'Unverified', selectable: true },
    { value: 60, state: 'Unverified', selectable: true },
    { value: 120, state: 'NeedsProbe', selectable: false },
    { value: 144, state: 'NeedsProbe', selectable: false },
  ],
  presets: [
    { id: 'high', resolution: 1080, fps: 60, bitRate: 35, state: 'Unverified', selectable: true },
    { id: '1080p144', resolution: 1080, fps: 144, bitRate: 60, state: 'NeedsProbe', selectable: false },
  ],
  buffer: { maxTimeSec: 120, maxSizeMb: 4000, capacitySec: 120, uncertain: false, promisesLongestClip: true, warnings: [] },
  warnings: [],
  conflicts: [],
  fixedActions: ['StartStopRecording', 'CreateBookmark'],
  features: { clipHotkeys: true, screenshot: false, sceneSwitch: false, idleDesktop: false, windowCapture: false, backendSelection: false, hdr: false },
};

function persisted(): UserSettings {
  return {
    schemaVersion: 2,
    captureSettings: {
      useReplayBuffer: true,
      replayBufferDuration: 30,
      replayBufferSize: 500,
      replayBufferSizeMode: 'manual',
      resolution: 1080,
      frameRate: 144,
      bitRate: 35,
      encoder: 'Software (x264)',
      encodersCache: ['Software (x264)'],
      rateControlCache: ['VBR'],
      rateControl: 'VBR',
      sourceMode: 'game',
      fileFormat: { title: 'MP4', format: 'mp4', isReplayBufferCompatible: true },
      fileFormatsCache: [],
      inputDevicesCache: [],
      outputDevicesCache: [],
      inputDevices: [],
      outputDevices: [],
    },
    keybindSettings: {
      StartStopRecording: { disabled: false, keys: ['LeftControl', 'F9'] },
      CreateBookmark: { disabled: false, keys: ['F8'] },
    },
    clipHotkeys: [{ id: 'clip-30', label: '30 s', seconds: 30, keys: ['F10'], disabled: false }],
    gameProfiles: { 'Game A': { overrides: { frameRate: 30 } } },
  } as unknown as UserSettings;
}

function Harness({ initial }: { initial: UserSettings }) {
  // the page of the capture settings is only reached once the settings are loaded (the page itself does not
  // draw without them), so they are there from the first render
  const [userSettings, setUserSettings] = useState<UserSettings | undefined>(initial);
  return (
    <HashRouter>
      <Settings userSettings={userSettings} setUserSettings={setUserSettings} />
    </HashRouter>
  );
}

// what the backend answers to GetCapabilities
function sendCapabilities(patch: object = {}, game: string | null = null) {
  const data = JSON.stringify({ ...baseCapabilities, ...patch, game });
  act(() => {
    listeners.slice().forEach((l) => {
      const e = new Event('message');
      (e as any).data = { message: 'Capabilities', data };
      l(e);
    });
  });
}

const lastUpdate = () => [...posted].reverse().find((p) => p.message === 'UpdateSettings')!.data;

async function open(hash: string, initial = persisted()) {
  // what App keeps for the capture page when the settings arrive
  localStorage.setItem('availableRateControls', 'VBR,CBR');
  localStorage.setItem('availableFileFormats', JSON.stringify([{ title: 'MP4', format: 'mp4', isReplayBufferCompatible: true }]));
  window.location.hash = hash;
  await act(async () => {
    render(<Harness initial={initial} />);
  });
}

describe('Keybinds page', () => {
  beforeEach(() => {
    posted.length = 0;
    listeners.length = 0;
  });

  it('lists the fixed actions and the clip shortcuts with their keys', async () => {
    await open('#/settings/keybinds');
    sendCapabilities();
    expect(screen.getByText('F8')).toBeTruthy();
    expect(screen.getByText('LeftControl+F9')).toBeTruthy();
    expect(screen.getByText('F10')).toBeTruthy();
    expect(screen.getByDisplayValue('30 s')).toBeTruthy();
  });

  it('adds a clip shortcut without a key and saves the list', async () => {
    await open('#/settings/keybinds');
    sendCapabilities();
    fireEvent.change(screen.getByLabelText('stage2Seconds', { selector: '#new-clip-seconds' }), { target: { value: '60' } });
    fireEvent.click(screen.getByText('stage2AddClipShortcut'));
    const clips = lastUpdate().clipHotkeys;
    expect(clips).toHaveLength(2);
    expect(clips[1]).toMatchObject({ id: 'clip-60', seconds: 60, keys: [], disabled: false });
    // the global shortcuts the user already had are still there
    expect(lastUpdate().keybindSettings.CreateBookmark.keys).toEqual(['F8']);
  });

  it('shows a conflict at once when two shortcuts share a chord', async () => {
    const initial = persisted();
    initial.clipHotkeys![0].keys = ['F8'];
    await open('#/settings/keybinds', initial);
    sendCapabilities();
    const list = screen.getByTestId('conflicts-CreateBookmark');
    expect(within(list).getAllByText(/stage2ConflictBlock/).length).toBeGreaterThan(0);
  });

  it('says the shortcuts do not work when the global hook is down', async () => {
    await open('#/settings/keybinds');
    sendCapabilities({ hook: { running: false, error: 'no permission to read the input' } });
    expect(screen.getByRole('alert').textContent).toContain('no permission to read the input');
  });

  it('warns that the buffer cannot hold the longest shortcut', async () => {
    await open('#/settings/keybinds');
    sendCapabilities({ buffer: { ...baseCapabilities.buffer, capacitySec: 75, promisesLongestClip: false } });
    expect(screen.getByTestId('capacity-warning').textContent).toContain('75');
  });

  it('does not offer the actions of features that are off', async () => {
    await open('#/settings/keybinds');
    sendCapabilities();
    expect(screen.queryByText('settingsKeybindsScreenshot')).toBeNull();
    sendCapabilities({ fixedActions: ['StartStopRecording', 'CreateBookmark', 'TakeScreenshot'] });
    expect(screen.getByText('settingsKeybindsScreenshot')).toBeTruthy();
  });

  it('edits the shortcuts of a game as its own list, replacing the global one', async () => {
    await open('#/settings/keybinds');
    sendCapabilities();
    fireEvent.change(screen.getByLabelText('stage2Scope'), { target: { value: 'Game A' } });
    // inherits the global list until the game gets its own
    expect(screen.queryByDisplayValue('30 s')).toBeNull();
    fireEvent.click(screen.getByLabelText('stage2OwnClipList', { exact: false }) ?? screen.getByText('stage2OwnClipList'));
    const own = lastUpdate().gameProfiles['Game A'].overrides.clipHotkeys;
    expect(own).toHaveLength(1);
    expect(own[0].id).toBe('clip-30');
    // the global list is untouched
    expect(lastUpdate().clipHotkeys).toHaveLength(1);
  });
});

describe('Game profiles panel', () => {
  beforeEach(() => {
    posted.length = 0;
    listeners.length = 0;
  });

  it('overrides one field of a game and leaves the rest inherited', async () => {
    await open('#/settings/capture');
    sendCapabilities({}, 'Game A');
    fireEvent.change(screen.getByLabelText('stage2Scope', { selector: '#profile-scope' }), { target: { value: 'Game A' } });
    sendCapabilities({}, 'Game A');
    fireEvent.click(screen.getByLabelText('stage2Override settingsCaptureItem14'));
    const overrides = lastUpdate().gameProfiles['Game A'].overrides;
    expect(overrides.frameRate).toBe(30);
    expect(overrides.bitRate).toBe(35);
    expect(overrides.encoder).toBeUndefined();
  });

  it('restores the inheritance of a field by removing it from the profile', async () => {
    await open('#/settings/capture');
    fireEvent.change(screen.getByLabelText('stage2Scope', { selector: '#profile-scope' }), { target: { value: 'Game A' } });
    sendCapabilities({}, 'Game A');
    fireEvent.click(screen.getByLabelText('stage2Override settingsCaptureItem13'));
    expect(lastUpdate().gameProfiles['Game A'].overrides.frameRate).toBeUndefined();
  });

  it('only offers frame rates that the machine allows, but keeps the one the profile already has', async () => {
    await open('#/settings/capture');
    fireEvent.change(screen.getByLabelText('stage2Scope', { selector: '#profile-scope' }), { target: { value: 'Game A' } });
    sendCapabilities({}, 'Game A');
    const select = within(screen.getByTestId('profile-panel')).getByRole('combobox', { name: 'settingsCaptureItem13' }) as HTMLSelectElement;
    const values = Array.from(select.options).map((o) => o.value);
    // the effective fps of the game is 30 (its override): 120 and 144 are not offered
    expect(values).toEqual(['30', '60']);
  });

  it('shows the capacity of the buffer, and that it is limited by the size', async () => {
    await open('#/settings/capture');
    fireEvent.change(screen.getByLabelText('stage2Scope', { selector: '#profile-scope' }), { target: { value: 'Game A' } });
    sendCapabilities({ buffer: { ...baseCapabilities.buffer, capacitySec: 75, maxSizeMb: 500, warnings: ['size_limits_buffer'] } }, 'Game A');
    const text = screen.getByTestId('buffer-capacity').textContent!;
    expect(text).toContain('75');
    expect(text).toContain('stage2SizeLimitsBuffer');
  });
});

describe('Capture page', () => {
  beforeEach(() => {
    posted.length = 0;
    listeners.length = 0;
  });

  it('keeps the presets that are not verified out of reach and offers the ones that are', async () => {
    await open('#/settings/capture');
    sendCapabilities();
    const high = screen.getByDisplayValue('high') as HTMLInputElement;
    const fast = screen.getByDisplayValue('1080p144') as HTMLInputElement;
    expect(high.disabled).toBe(false);
    expect(fast.disabled).toBe(true);
    expect(fast.closest('label')!.textContent).toContain('stage2NeedsTest');
  });

  it('offers only the sources the platform can capture', async () => {
    await open('#/settings/capture');
    sendCapabilities();
    const select = screen.getByLabelText('stage2FieldSourceMode', { selector: 'select' }) as HTMLSelectElement;
    expect(Array.from(select.options).map((o) => o.value)).toEqual(['game', 'monitor']);
  });

  it('does not show the idle desktop option while the feature is off', async () => {
    await open('#/settings/capture');
    sendCapabilities();
    expect(screen.queryByText('stage2IdleDesktop')).toBeNull();
    sendCapabilities({ features: { ...baseCapabilities.features, idleDesktop: true } });
    expect(screen.getByText('stage2IdleDesktop')).toBeTruthy();
  });
});
