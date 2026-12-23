import { act, fireEvent, render, screen } from '@testing-library/react';
import { useEffect, useState } from 'react';
import { HashRouter } from 'react-router-dom';
import { beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
vi.mock('../../helpers/messenger', () => ({
  // a snapshot, like the real one that serialises the data when it is posted
  postMessage: (message: string, data?: any) => posted.push({ message, data: JSON.parse(JSON.stringify(data ?? null)) }),
  addEventListener: () => {},
  removeEventListener: () => {},
}));
vi.mock('../../internationalization/i18n', () => ({
  default: {},
  languages: [{ code: 'en', name: 'English' }],
  getLanguageName: () => 'English',
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string) => key }),
}));

import Settings from '../Settings';

function persisted(): UserSettings {
  return {
    captureSettings: { useReplayBuffer: true, replayBufferDuration: 30 },
    highlightSettings: {
      autoClipsEnabled: true,
      minClipSec: 7,
      safetyMarginSec: 4,
      games: {
        'Counter-Strike 2': { enabled: true, events: ['Kill', 'Death'], beforeSec: 8, afterSec: 4 },
      },
    },
  } as unknown as UserSettings;
}

// what App does: the settings come from the backend after the first render
function Harness({ initial }: { initial: UserSettings }) {
  const [userSettings, setUserSettings] = useState<UserSettings | undefined>(undefined);
  useEffect(() => setUserSettings(initial), [initial]);
  return (
    <HashRouter>
      <Settings userSettings={userSettings} setUserSettings={setUserSettings} />
    </HashRouter>
  );
}

const lastUpdate = () => [...posted].reverse().find((p) => p.message === 'UpdateSettings')!.data;
const checkboxes = () => screen.getAllByRole('checkbox') as HTMLInputElement[];
const numbers = () => screen.getAllByRole('spinbutton') as HTMLInputElement[];

describe('Highlights settings page', () => {
  beforeEach(() => {
    posted.length = 0;
    window.location.hash = '#/settings/highlights';
  });

  it('shows the persisted state even though it arrives after the first render', async () => {
    await act(async () => {
      render(<Harness initial={persisted()} />);
    });

    // master, game enabled, Kill, Assist, Death
    expect(checkboxes().map((c) => c.checked)).toEqual([true, true, true, false, true]);
    // before, after, minimum length, safety margin
    expect(numbers().map((n) => n.value)).toEqual(['8', '4', '7', '4']);
  });

  it('persists the master toggle, the game toggle, the events and the seconds', async () => {
    await act(async () => {
      render(<Harness initial={persisted()} />);
    });

    fireEvent.click(checkboxes()[0]);
    expect(lastUpdate().highlightSettings.autoClipsEnabled).toBe(false);
    expect(checkboxes()[0].checked).toBe(false);

    fireEvent.click(checkboxes()[1]);
    expect(lastUpdate().highlightSettings.games['Counter-Strike 2'].enabled).toBe(false);

    // Assist on, Kill off
    fireEvent.click(checkboxes()[3]);
    fireEvent.click(checkboxes()[2]);
    expect(lastUpdate().highlightSettings.games['Counter-Strike 2'].events.sort()).toEqual(['Assist', 'Death']);
    expect(checkboxes().map((c) => c.checked)).toEqual([false, false, false, true, true]);

    fireEvent.change(numbers()[0], { target: { value: '12' } });
    fireEvent.blur(numbers()[0]);
    expect(lastUpdate().highlightSettings.games['Counter-Strike 2'].beforeSec).toBe(12);
    expect(numbers()[0].value).toBe('12');

    fireEvent.change(numbers()[1], { target: { value: '9' } });
    fireEvent.blur(numbers()[1]);
    expect(lastUpdate().highlightSettings.games['Counter-Strike 2'].afterSec).toBe(9);

    fireEvent.change(numbers()[2], { target: { value: '0' } });
    fireEvent.blur(numbers()[2]);
    // the minimum length is at least one second
    expect(lastUpdate().highlightSettings.minClipSec).toBe(1);
    expect(numbers()[2].value).toBe('1');
  });

  it('follows a later change of the settings from the backend', async () => {
    const first = persisted();
    let setUser: (s: UserSettings) => void = () => {};
    function Live() {
      const [u, setU] = useState<UserSettings | undefined>(first);
      setUser = setU;
      return (
        <HashRouter>
          <Settings userSettings={u} setUserSettings={setU} />
        </HashRouter>
      );
    }
    await act(async () => {
      render(<Live />);
    });
    expect(numbers()[0].value).toBe('8');

    const next = persisted();
    next.highlightSettings.games['Counter-Strike 2'].beforeSec = 20;
    next.highlightSettings.autoClipsEnabled = false;
    await act(async () => setUser(next));

    expect(numbers()[0].value).toBe('20');
    expect(checkboxes()[0].checked).toBe(false);
  });

  it('warns when the window does not fit the replay buffer', async () => {
    const s = persisted();
    s.highlightSettings.games['Counter-Strike 2'].beforeSec = 40;
    await act(async () => {
      render(<Harness initial={s} />);
    });
    expect(screen.getByText('settingsHighlightsItem15')).toBeInTheDocument();
  });
});
