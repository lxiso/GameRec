import { describe, expect, it } from 'vitest';
import { MIN_CLIP_SEC, MontageClip, addClips, applyEdit, clock, duplicateClip, locate, makeClip, moveClip, newHistory, redo, removeClip, splitClip, startOf, totalOf, trimClip, undo } from './montage';

const clip = (key: string, start: number, end: number, mediaId = key): MontageClip => ({ key, mediaId, start, end });
const abc = [clip('a', 0, 4), clip('b', 10, 12), clip('c', 1, 2)];
const order = (clips: MontageClip[]) => clips.map((c) => c.key).join('');

describe('the excerpts of a montage', () => {
  it('finds a moment of the montage in its excerpt', () => {
    expect(totalOf(abc)).toBe(7);
    expect(startOf(abc, 2)).toBe(6);
    expect(locate(abc, 0)).toEqual({ index: 0, at: 0 });
    expect(locate(abc, 4)).toEqual({ index: 1, at: 10 });
    expect(locate(abc, 5.5)).toEqual({ index: 1, at: 11.5 });
    expect(locate(abc, 99)).toEqual({ index: 2, at: 2 });
    expect(locate([], 1)).toBeNull();
  });

  it('moves to the place asked for, in both directions, and stays inside the list', () => {
    expect(order(moveClip(abc, 'a', 2))).toBe('bca');
    expect(order(moveClip(abc, 'c', 0))).toBe('cab');
    expect(order(moveClip(abc, 'a', 9))).toBe('bca');
    expect(moveClip(abc, 'a', 0)).toBe(abc);
    expect(moveClip(abc, 'zz', 1)).toBe(abc);
  });

  it('trims inside the video and never to nothing', () => {
    expect(trimClip(abc, 'b', 'start', 11.12345, 20)[1].start).toBe(11.123);
    expect(trimClip(abc, 'b', 'start', 50, 20)[1].start).toBeCloseTo(12 - MIN_CLIP_SEC);
    expect(trimClip(abc, 'b', 'start', -5, 20)[1].start).toBe(0);
    expect(trimClip(abc, 'b', 'end', 50, 20.00099)[1].end).toBe(20);
    expect(trimClip(abc, 'b', 'end', 0, 20)[1].end).toBeCloseTo(10 + MIN_CLIP_SEC);
    expect(trimClip(abc, 'b', 'end', NaN, 20)).toBe(abc);
  });

  it('splits into two that together are the same piece', () => {
    const split = splitClip(abc, 'a', 1.5);
    expect(split.map((c) => [c.start, c.end])).toEqual([[0, 1.5], [1.5, 4], [10, 12], [1, 2]]);
    expect(new Set(split.map((c) => c.key)).size).toBe(4);
    expect(totalOf(split)).toBe(totalOf(abc));
    expect(splitClip(abc, 'a', 0.01)).toBe(abc);
    expect(splitClip(abc, 'a', 4)).toBe(abc);
  });

  it('duplicates beside the original, removes one, and stops at the limit', () => {
    const twice = duplicateClip(abc, 'a');
    expect(twice.map((c) => c.mediaId).join('')).toBe('aabc');
    expect(twice[1].key).not.toBe('a');
    expect(order(removeClip(twice, 'a'))).toBe(`${twice[1].key}bc`);
    expect(addClips(abc, Array.from({ length: 300 }, (_, i) => clip(`n${i}`, 0, 1)))).toHaveLength(200);
    expect(makeClip('m', 0)).toBeNull();
    expect(makeClip('m', 3.99999)!.end).toBe(3.999);
  });

  it('undoes the drag of a slider at once, and an edit after an undo drops what was undone', () => {
    let h = newHistory({ name: 'n', height: 1080, clips: abc });
    for (const v of [1, 1.5, 2]) h = applyEdit(h, { clips: trimClip(h.present.clips, 'a', 'start', v, 20) }, 'trim:a');
    h = applyEdit(h, { name: 'm' });
    expect(undo(h).present.clips[0].start).toBe(2);
    expect(undo(undo(h)).present.clips).toBe(abc);
    expect(undo(undo(undo(h))).present.clips).toBe(abc);
    expect(redo(redo(undo(undo(h)))).present).toEqual(h.present);
    expect(applyEdit(undo(h), { height: 720 }).future).toEqual([]);
    expect(applyEdit(h, { name: 'm' })).toBe(h);
  });

  it('writes the time', () => {
    expect([clock(0), clock(65.9), clock(3725), clock(65.95, true), clock(9.3, true)]).toEqual(['0:00', '1:05', '1:02:05', '1:05.9', '0:09.3']);
  });
});
