import { act, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const listeners: ((e: Event) => void)[] = [];
vi.mock('./helpers/messenger', () => ({
  postMessage: () => {},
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
vi.mock('./components/Modal', () => ({ default: () => null }));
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

const open = () => {
  render(<App />);
  // it listens once it has initialized
  act(() => void vi.advanceTimersByTime(1100));
  send('UserSettings', {
    generalSettings: { language: 'en', theme: 'Light' },
    captureSettings: { rateControlCache: [], fileFormatsCache: [] },
  });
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
});
