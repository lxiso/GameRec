import { act, fireEvent, render, screen } from '@testing-library/react';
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
vi.mock('react-i18next', () => ({ useTranslation: () => ({ t: (key: string) => key, i18n: { language: 'en' } }) }));

import Player from './Player';
import { resetDraftsForTests } from '../helpers/libraryDraft';
import { resetExportsForTests } from '../helpers/libraryExport';

function play(external = false) {
  const video = {
    id: external ? 'r1' : 'a', external, imported: external, game: 'G', fileName: 'x.mp4', size: 1,
    date: '2026-01-01T00:00:00', thumbnail: '', folder: external ? '' : 'http://srv/media',
    mediaUrl: external ? 'http://srv/media/r1/x.mp4' : undefined,
    metadata: { duration: 100, fps: 30, bookmarks: [
      { type: 0, time: 20, source: 'manual', eventId: 'one', label: 'First' },
      { type: 1, time: 60, source: 'auto', eventId: 'two', label: 'Second' },
    ] },
  } as Video;
  render(<MemoryRouter initialEntries={[`/player/G/x.mp4/Clips?id=${video.id}`]}>
    <Route exact path='/player/:game/:video/:videoType'><Player videos={[video]} /></Route>
  </MemoryRouter>);
  fireEvent.loadedMetadata(document.querySelector('video')!);
  return document.querySelector('video')!;
}

function answerDraft() {
  const request = posted.find((p) => p.message === 'EditDraftGet')!.data;
  act(() => listeners.slice().forEach((listener) => listener({ data: { message: 'EditDraft', data: JSON.stringify({ requestId: request.requestId, mediaId: 'a', ok: true, draft: null }) } } as unknown as Event)));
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

describe('editing and using markers', () => {
  it('saves a moved, relabeled marker while retaining its source and event id', () => {
    const video = play();
    fireEvent.mouseDown(screen.getByRole('button', { name: 'First' }), { button: 0 });
    expect(video.currentTime).toBe(20);
    fireEvent.change(screen.getByTestId('marker-label'), { target: { value: 'Opening' } });
    fireEvent.change(screen.getByTestId('marker-time'), { target: { value: '25' } });
    fireEvent.keyDown(screen.getByTestId('marker-time'), { key: 'Enter' });
    const message = posted.filter((p) => p.message === 'UpdateBookmarks').at(-1)!.data;
    expect(message.bookmarks[0]).toEqual({ type: 0, time: 25, source: 'manual', eventId: 'one', label: 'Opening' });
    expect(message.bookmarks[1]).toEqual({ type: 1, time: 60, source: 'auto', eventId: 'two', label: 'Second' });
    // the playhead stayed at 20, so the next marker is the one just moved
    fireEvent.click(screen.getByRole('button', { name: 'markerNext' }));
    expect(video.currentTime).toBe(25);
    fireEvent.click(screen.getByRole('button', { name: 'markerNext' }));
    expect(video.currentTime).toBe(60);
    fireEvent.click(screen.getByRole('button', { name: 'markerPrevious' }));
    expect(video.currentTime).toBe(25);
  });

  it('moves the focused marker with the arrow keys, keeping its source and event id', () => {
    play();
    const marker = screen.getByRole('button', { name: 'Second' });
    fireEvent.keyDown(marker, { key: 'ArrowRight' });
    fireEvent.keyDown(marker, { key: 'ArrowLeft', shiftKey: true });
    const last = posted.filter((p) => p.message === 'UpdateBookmarks').at(-1)!.data;
    expect(last.bookmarks[1].time).toBeCloseTo(59.1, 3);
    expect(last.bookmarks[1]).toMatchObject({ type: 1, source: 'auto', eventId: 'two', label: 'Second' });
  });

  it('creates a cut around the selected marker after the host draft loads', () => {
    play();
    answerDraft();
    fireEvent.mouseDown(screen.getByRole('button', { name: 'First' }), { button: 0 });
    fireEvent.click(screen.getByRole('button', { name: 'markerCutAround' }));
    expect(document.querySelectorAll('[data-cut]')).toHaveLength(1);
    expect((document.querySelector('[data-cut]') as HTMLElement).style.left).toBe('15%');
  });

  it('does not move a reference marker with the keyboard', () => {
    play(true);
    fireEvent.keyDown(screen.getByRole('button', { name: 'First' }), { key: 'ArrowRight' });
    expect(posted.some((p) => p.message === 'UpdateBookmarks')).toBe(false);
  });

  it('lets a reference navigate markers without offering to write them to its source', () => {
    const video = play(true);
    fireEvent.mouseDown(screen.getByRole('button', { name: 'First' }), { button: 0 });
    expect(video.currentTime).toBe(20);
    expect((screen.getByTestId('marker-label') as HTMLInputElement).disabled).toBe(true);
    expect((screen.getByTestId('marker-time') as HTMLInputElement).disabled).toBe(true);
    expect((document.querySelector('button[title="playerItem09"]') as HTMLButtonElement).disabled).toBe(true);
    expect(posted.some((p) => p.message === 'UpdateBookmarks')).toBe(false);
  });
});
