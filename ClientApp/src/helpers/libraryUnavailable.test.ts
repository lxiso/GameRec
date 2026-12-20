import { describe, expect, it } from 'vitest';
import { isScreenshot, itemToVideo, videoTab, withUnavailable } from './library';

const v = (id: string, over: Partial<Video> = {}): Video =>
  ({ game: 'G', fileName: `${id}.mp4`, size: 1, date: '2026-01-01T00:00:00', thumbnail: '', folder: '', metadata: { duration: 1 }, id, ...over }) as Video;

describe('the unavailable that come by pages', () => {
  const there = [v('a', { date: '2026-01-05T00:00:00' }), v('b', { date: '2026-01-01T00:00:00' })];
  const off = [v('c', { date: '2026-01-04T00:00:00', state: 'offline' }), v('d', { date: '2026-01-03T00:00:00', state: 'offline' })];

  it('ends the list at the last unavailable one loaded while there are more pages of them, and shows it whole after', () => {
    expect(withUnavailable(there, off, 'Latest', false).map((x) => x.id)).toEqual(['a', 'c', 'd']);
    expect(withUnavailable(there, off, 'Latest', true).map((x) => x.id)).toEqual(['a', 'c', 'd', 'b']);
    expect(withUnavailable(there, off, 'Latest').map((x) => x.id)).toEqual(['a', 'c', 'd', 'b']);
  });
});

describe('what kind of card an item is', () => {
  it('draws by what the item is when the library said, and by the tab when it did not', () => {
    expect(isScreenshot({ kind: 'Screenshot' }, 'Sessions')).toBe(true);
    expect(isScreenshot({ kind: 'Clip' }, 'Screenshots')).toBe(false);
    expect(isScreenshot({}, 'Screenshots')).toBe(true);
    expect(isScreenshot({}, 'Clips')).toBe(false);
    expect(videoTab({ kind: 'Session' }, 'Clips')).toBe('Sessions');
    expect(videoTab({ kind: 'Import' }, 'Sessions')).toBe('Clips');
    expect(videoTab({}, 'Sessions')).toBe('Sessions');
  });

  it('carries the kind of the item', () => {
    const base = { id: 'a', kind: 'Screenshot', game: 'G', fileName: 'a.png', capturedAt: '2026-01-01T00:00:00Z', size: 1, favorite: false, tags: [], rootId: 'r', external: false, origin: 'recorded', inAlbums: 0, badges: [], state: 'missing' };
    expect(itemToVideo(base).kind).toBe('Screenshot');
  });
});
