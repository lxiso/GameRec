import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, Route } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
const listeners: ((event: Event) => void)[] = [];
vi.mock('../helpers/messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data }),
  addEventListener: (_: string, handler: (event: Event) => void) => listeners.push(handler),
  removeEventListener: (_: string, handler: (event: Event) => void) => {
    const i = listeners.indexOf(handler);
    if (i >= 0) listeners.splice(i, 1);
  },
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string) => key, i18n: { language: 'en' } }),
}));

import Player from './Player';
import { resetDraftsForTests } from '../helpers/libraryDraft';
import { resetExportsForTests } from '../helpers/libraryExport';

const segments = [{ start: 10, end: 30 }, { start: 50, end: 60 }];
const cuts = () => Array.from(document.querySelectorAll<HTMLElement>('[data-cut]'));
const stored = () => JSON.parse(localStorage.getItem('editDraftLocal')!)['r1'].segments;

function play() {
  localStorage.setItem('editDraftLocal', JSON.stringify({ r1: { version: 1, segments } }));
  const video = {
    id: 'r1', external: true, imported: true, game: 'G', fileName: 'x.mp4', size: 1,
    date: '2026-01-01T00:00:00', thumbnail: '', folder: '', mediaUrl: 'http://srv/media/r1/x.mp4',
    metadata: { duration: 100, fps: 30 },
  } as Video;
  const view = render(
    <MemoryRouter initialEntries={['/player/G/x.mp4/Clips?id=r1']}>
      <Route exact path='/player/:game/:video/:videoType'>
        <Player videos={[video]} />
      </Route>
    </MemoryRouter>,
  );
  fireEvent.loadedMetadata(document.querySelector('video')!);
  expect(cuts()).toHaveLength(2);
  return view;
}

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  resetDraftsForTests();
  resetExportsForTests();
  Element.prototype.scrollIntoView = vi.fn();
  Object.defineProperty(HTMLMediaElement.prototype, 'duration', { configurable: true, get: () => 100 });
  HTMLMediaElement.prototype.play = vi.fn(() => Promise.resolve());
  HTMLMediaElement.prototype.pause = vi.fn();
});
afterEach(() => {
  resetDraftsForTests();
  resetExportsForTests();
  localStorage.clear();
});

describe('the Player cut editor', () => {
  it('splits at the playhead, undoes and redoes one edit, then exports the current seconds', () => {
    play();
    const video = document.querySelector('video')!;
    video.currentTime = 20;
    fireEvent.timeUpdate(video);
    fireEvent.click(screen.getByRole('button', { name: 'cutSplit' }));
    expect(cuts()).toHaveLength(3);
    expect(stored()).toEqual([{ start: 10, end: 20 }, { start: 20, end: 30 }, { start: 50, end: 60 }]);

    fireEvent.click(screen.getByRole('button', { name: 'cutUndo' }));
    expect(cuts()).toHaveLength(2);
    fireEvent.click(screen.getByRole('button', { name: 'cutRedo' }));
    expect(cuts()).toHaveLength(3);

    fireEvent.click(document.querySelector('button[title^="playerItem08"]')!);
    expect(posted.find((p) => p.message === 'ExportStart')?.data.request.segments).toEqual(stored());
    expect(posted.some((p) => p.message === 'EditDraftSave')).toBe(false);
  });

  it('commits a drag once on release and does not cross the next cut', () => {
    play();
    const first = cuts()[0];
    first.parentElement!.getBoundingClientRect = () => ({ left: 0, top: 0, width: 100, height: 45, right: 100, bottom: 45, x: 0, y: 0, toJSON: () => ({}) });
    fireEvent.mouseDown(first, { button: 0, clientX: 15 });
    fireEvent.mouseMove(document, { clientX: 90 });
    expect(stored()).toEqual(segments);
    fireEvent.mouseUp(document, { clientX: 90 });
    expect(stored()).toEqual([{ start: 30, end: 50 }, { start: 50, end: 60 }]);
    expect(cuts()[0].style.left).toBe('30%');
    fireEvent.click(screen.getByRole('button', { name: 'cutUndo' }));
    expect(stored()).toEqual(segments);
  });

  it('resizes an edge within its neighbor and nudges the selected cut from the keyboard', () => {
    play();
    const first = cuts()[0];
    first.parentElement!.getBoundingClientRect = () => ({ left: 0, top: 0, width: 100, height: 45, right: 100, bottom: 45, x: 0, y: 0, toJSON: () => ({}) });
    fireEvent.mouseDown(first.querySelector('[data-handle="end"]')!, { button: 0, clientX: 30 });
    fireEvent.mouseMove(document, { clientX: 80 });
    fireEvent.mouseUp(document, { clientX: 80 });
    expect(stored()[0]).toEqual({ start: 10, end: 50 });

    fireEvent.focus(first);
    fireEvent.keyDown(first, { key: 'ArrowLeft' });
    expect(stored()[0]).toEqual({ start: 9.9, end: 49.9 });
  });

  it('accepts typed second bounds and keeps the old cut when they overlap a neighbor', () => {
    play();
    fireEvent.focus(cuts()[0]);
    const start = screen.getByTestId('cut-start') as HTMLInputElement;
    const end = screen.getByTestId('cut-end') as HTMLInputElement;
    fireEvent.change(start, { target: { value: '12.5' } });
    fireEvent.change(end, { target: { value: '35.5' } });
    fireEvent.keyDown(end, { key: 'Enter' });
    expect(stored()[0]).toEqual({ start: 12.5, end: 35.5 });

    fireEvent.change(end, { target: { value: '55' } });
    fireEvent.keyDown(end, { key: 'Enter' });
    expect(stored()[0]).toEqual({ start: 12.5, end: 35.5 });
    expect(end.getAttribute('aria-invalid')).toBe('true');
  });
});
