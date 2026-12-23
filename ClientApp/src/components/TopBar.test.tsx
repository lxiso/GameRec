import { act, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const posted: string[] = [];
vi.mock('../helpers/messenger', () => ({ postMessage: (message: string) => posted.push(message) }));
vi.mock('react-i18next', () => ({ useTranslation: () => ({ t: (key: string) => key }) }));
vi.mock('../logo.svg?react', () => ({ default: () => null }));

import TopBar, { activeTab, type Recording } from './TopBar';

const bar = (recording: Recording | null, path = '/', showScreenshots = false) => (
  <MemoryRouter initialEntries={[path]}>
    <TopBar recording={recording} showScreenshots={showScreenshots} onRecentLinks={() => {}} />
  </MemoryRouter>
);
const stop = () => screen.getByRole('button', { name: 'recordingStop' }) as HTMLButtonElement;

beforeEach(() => {
  posted.length = 0;
  vi.useFakeTimers();
});
afterEach(() => vi.useRealTimers());

describe('the tab of a page', () => {
  it.each([
    ['/', '/'],
    ['/clips', '/clips'],
    ['/screenshots', '/screenshots'],
    ['/editor/p1', '/editor'],
    ['/settings/General', '/settings'],
    ['/player/Deadlock/a.mp4/Sessions', '/'],
    ['/player/Deadlock/a.mp4/Clips', '/clips'],
    ['/somewhere', null],
  ])('%s belongs to %s', (path, tab) => expect(activeTab(path)).toBe(tab));
});

describe('the top bar', () => {
  it('marks the open tab and shows the screenshots only when there are some', () => {
    const { unmount } = render(bar(null, '/clips'));
    expect(screen.getByRole('link', { current: 'page' }).textContent).toBe('menuItem02');
    expect(screen.queryByText('menuItemScreenshots')).toBeNull();
    unmount();
    render(bar(null, '/', true));
    expect(screen.getByText('menuItemScreenshots')).toBeTruthy();
  });

  it('offers no stop while nothing is recorded', () => {
    render(bar(null));
    expect(screen.getByText('recordingIdle')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'recordingStop' })).toBeNull();
  });

  it('shows what is recorded and asks for one stop at a time', () => {
    render(bar({ game: 'Deadlock', seconds: 61 }));
    expect(screen.getByText('Deadlock')).toBeTruthy();
    expect(screen.getByText('01:01')).toBeTruthy();
    fireEvent.click(stop());
    fireEvent.click(stop());
    expect(posted).toEqual(['StopRecording']);
    // it did not stop: the user can ask again
    act(() => void vi.advanceTimersByTime(10000));
    expect(stop().disabled).toBe(false);
  });

  it('can stop the next recording right away', () => {
    const { rerender } = render(bar({ game: 'Deadlock', seconds: 5 }));
    fireEvent.click(stop());
    rerender(bar(null));
    rerender(bar({ game: 'Unepic', seconds: 1 }));
    expect(stop().disabled).toBe(false);
  });
});
