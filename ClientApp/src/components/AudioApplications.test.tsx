import { act, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
const listeners: ((e: Event) => void)[] = [];
vi.mock('../helpers/messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data }),
  addEventListener: (_: string, handler: (e: Event) => void) => listeners.push(handler),
  removeEventListener: (_: string, handler: (e: Event) => void) => {
    const i = listeners.indexOf(handler);
    if (i >= 0) listeners.splice(i, 1);
  },
}));
vi.mock('react-i18next', () => ({ useTranslation: () => ({ t: (key: string) => key }) }));

import AudioApplications, { APPLICATIONS_TIMEOUT_MS } from './AudioApplications';

const app = (name: string) => ({ name, title: `${name} window`, windowClassNameId: `${name}:C:${name}.exe` });
const reply = (body: any) => act(() => listeners.slice().forEach((l) => l({ data: { message: 'AudioApplications', data: JSON.stringify(body) } } as unknown as Event)));
let settings: CaptureSettings;
let update: ReturnType<typeof vi.fn>;
let view: ReturnType<typeof render>;
const draw = () => <AudioApplications settings={settings} updateSettings={update} />;
const ask = () => {
  fireEvent.click(screen.getByTestId('audio-apps-add'));
  return posted.at(-1)!.data.requestId as string;
};

beforeEach(() => {
  vi.useFakeTimers();
  posted.length = 0;
  listeners.length = 0;
  settings = { outputDevices: [{}], inputDevices: [{}], audioApplications: [] } as unknown as CaptureSettings;
  update = vi.fn(() => view.rerender(draw()));
  view = render(draw());
});
afterEach(() => {
  view.unmount();
  vi.useRealTimers();
});

describe('the applications recorded on their own track', () => {
  it('lists what the host sends, keeps the one picked and does not offer it again', () => {
    expect(posted).toHaveLength(0);
    const requestId = ask();
    reply({ requestId: 'other', ok: true, applications: [app('Wrong')] });
    expect(screen.queryByTestId('audio-app-pick-Wrong')).toBeNull();
    reply({ requestId, ok: true, applications: [app('Discord'), app('Spotify'), { name: 'Broken' }, null] });
    expect(screen.queryByTestId('audio-app-pick-Broken')).toBeNull();
    fireEvent.click(screen.getByTestId('audio-app-pick-Discord'));
    expect(settings.audioApplications).toEqual([{ name: 'Discord', windowClassNameId: 'Discord:C:Discord.exe', applicationVolume: 100 }]);
    expect(update).toHaveBeenCalledTimes(1);
    reply({ requestId: ask(), ok: true, applications: [app('Discord'), app('Spotify')] });
    expect(screen.queryByTestId('audio-app-pick-Discord')).toBeNull();
    expect(screen.getByTestId('audio-app-pick-Spotify')).toBeTruthy();
  });

  it('changes the volume within its limits and removes', () => {
    settings.audioApplications = [{ name: 'A', windowClassNameId: 'w', applicationVolume: 100 }];
    view.rerender(draw());
    const volume = screen.getByLabelText('audioAppsVolume');
    fireEvent.change(volume, { target: { value: '900' } });
    fireEvent.blur(volume);
    expect(settings.audioApplications[0].applicationVolume).toBe(200);
    fireEvent.change(volume, { target: { value: '' } });
    fireEvent.blur(volume);
    expect(settings.audioApplications[0].applicationVolume).toBe(200);
    fireEvent.click(screen.getByLabelText('audioAppsRemoveNamed'));
    expect(settings.audioApplications).toEqual([]);
  });

  it('says when there are more sources than tracks', () => {
    expect(screen.queryByTestId('audio-apps-limit')).toBeNull();
    settings.audioApplications = ['a', 'b', 'c', 'd'].map((name) => ({ name, windowClassNameId: name, applicationVolume: 100 }));
    view.rerender(draw());
    expect(screen.getByTestId('audio-apps-limit')).toBeTruthy();
  });

  it('says when the host refuses or does not answer', () => {
    reply({ requestId: ask(), ok: false, applications: [] });
    expect(screen.getByRole('alert')).toBeTruthy();
    ask();
    expect(screen.queryByRole('alert')).toBeNull();
    act(() => {
      vi.advanceTimersByTime(APPLICATIONS_TIMEOUT_MS + 1);
    });
    expect(screen.getByRole('alert')).toBeTruthy();
  });
});
