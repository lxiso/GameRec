import { act, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const posted: string[] = [];
const listeners: ((e: Event) => void)[] = [];
vi.mock('./helpers/messenger', () => ({
  postMessage: (message: string) => posted.push(message),
  addEventListener: (_: string, handler: (e: Event) => void) => listeners.push(handler),
  removeEventListener: (_: string, handler: (e: Event) => void) => {
    const i = listeners.indexOf(handler);
    if (i >= 0) listeners.splice(i, 1);
  },
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string) => key, i18n: { language: 'en' } }),
}));
vi.mock('./internationalization/i18n', () => ({ default: { changeLanguage: () => {} } }));
vi.mock('./logo.svg?react', () => ({ default: () => null }));
vi.mock('./pages/Player', () => ({ default: () => null }));
vi.mock('./pages/Settings', () => ({ default: () => null }));
vi.mock('./pages/VideosPage', () => ({ default: () => null }));
vi.mock('./components/Modal', () => ({
  default: ({ open, onConfirm }: any) =>
    open ? <button onClick={onConfirm}>confirm</button> : null,
}));
vi.mock('./components/ContextMenu', () => ({ default: () => null }));
vi.mock('./components/Toast', () => ({
  default: ({ toastData }: any) => <div data-testid='toast'>{toastData.title}</div>,
}));

import App from './App';

const send = (message: string, body: unknown) =>
  act(() => {
    listeners
      .slice()
      .forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });
const toast = (id: string, title: string, progress = 0) => ({
  id,
  title,
  context: 'Deadlock',
  progress,
  progressMax: 0,
});
const toasts = () => screen.queryAllByTestId('toast').map((x) => x.textContent);

const settings = (theme: string) => ({
  generalSettings: { language: 'en', theme },
  captureSettings: { rateControlCache: [], fileFormatsCache: [] },
});

const open = (theme = 'Light') => {
  render(<App />);
  // it listens once it has initialized
  act(() => void vi.advanceTimersByTime(1100));
  send('UserSettings', settings(theme));
};

beforeEach(() => {
  listeners.length = 0;
  document.querySelectorAll('initialized').forEach((e) => e.remove());
  vi.useFakeTimers();
});
afterEach(() => vi.useRealTimers());

describe('the messages of the application', () => {
  it('shows the recording in the top bar, not as a message', () => {
    open();
    expect(screen.getByText('recordingIdle')).toBeTruthy();
    send('DisplayToast', toast('Recording', 'Recording', 61));
    expect(screen.getByText('Deadlock')).toBeTruthy();
    expect(screen.getByText('01:01')).toBeTruthy();
    expect(toasts()).toEqual([]);
    send('DestroyToast', { id: 'Recording' });
    expect(screen.getByText('recordingIdle')).toBeTruthy();
  });

  it('takes away only the message that ended', () => {
    open();
    send('DisplayToast', toast('a', 'first'));
    send('DisplayToast', toast('b', 'second'));
    send('DestroyToast', { id: 'a' });
    expect(toasts()).toEqual(['second']);
    send('DestroyToast', { id: 'unknown' });
    expect(toasts()).toEqual(['second']);
  });

  // by its icon: the title comes in the language of the user
  it.each([
    ['update', true],
    ['warning', false],
  ])('restarts only when the notice of the update is confirmed (%s)', (icon, restarts) => {
    open();
    posted.length = 0;
    send('DisplayModal', { title: 'Atualização', context: 'x', icon, progress: 0, progressMax: 0 });
    fireEvent.click(screen.getByText('confirm'));
    expect(posted.includes('Restart')).toBe(restarts);
  });

  it('puts the dark theme on the page, where the dialogs are drawn', () => {
    open('Dark');
    expect(document.documentElement.classList.contains('dark')).toBe(true);
    send('UserSettings', settings('Light'));
    expect(document.documentElement.classList.contains('dark')).toBe(false);
  });
});
