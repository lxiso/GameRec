import { render } from '@testing-library/react';
import { MemoryRouter, Route } from 'react-router-dom';
import { beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
vi.mock('../helpers/messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data }),
  addEventListener: () => {},
  removeEventListener: () => {},
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string) => key, i18n: { language: 'en' } }),
}));

import Player from './Player';

const video = (over: Partial<Video>): Video =>
  ({ game: 'G', fileName: 'x.mp4', size: 1, date: '2026-01-01T00:00:00', thumbnail: '', folder: 'http://srv/media/T', metadata: { duration: 10, fps: 30 }, ...over }) as Video;

const play = (url: string, videos: Video[]) =>
  render(
    <MemoryRouter initialEntries={[url]}>
      <Route exact path='/player/:game/:video/:videoType'>
        <Player videos={videos} />
      </Route>
    </MemoryRouter>,
  );

beforeEach(() => {
  posted.length = 0;
  Element.prototype.scrollIntoView = vi.fn();
});

describe('the player', () => {
  it('plays a recording from the folder it is in, as it always did', () => {
    play('/player/G/x.mp4/Clips', [video({ id: 'a' })]);
    expect(document.querySelector('video')!.getAttribute('src')).toBe('http://srv/media/T/G/x.mp4');
  });

  it('plays a reference from the address the host gave and finds it by id when two files have the same name', () => {
    const mine = video({ id: 'r1', external: true, imported: true, mediaUrl: 'http://srv/media/T/.ext/m/r1/x.mp4', folder: '' });
    const other = video({ id: 'r2', external: true, imported: true, mediaUrl: 'http://srv/media/T/.ext/m/r2/x.mp4', folder: '' });
    play('/player/G/x.mp4/Clips?id=r2', [mine, other]);
    expect(document.querySelector('video')!.getAttribute('src')).toBe('http://srv/media/T/.ext/m/r2/x.mp4');
  });

  it('does not offer to upload a reference and sends nothing about it to be written', () => {
    const reference = video({ id: 'r1', external: true, imported: true, mediaUrl: 'http://srv/media/T/.ext/m/r1/x.mp4', folder: '' });
    const { container, unmount } = play('/player/G/x.mp4/Clips?id=r1', [reference]);
    expect(container.querySelector('button[title="playerItem10"]')).toBeNull();
    unmount();
    const recording = play('/player/G/x.mp4/Clips?id=a', [video({ id: 'a' })]);
    expect(recording.container.querySelector('button[title="playerItem10"]')).not.toBeNull();
    // only the reads of the audio tracks: nothing is written
    expect(posted.map((p) => p.message)).toEqual(['MediaStreams', 'MediaStreams']);
  });
});
