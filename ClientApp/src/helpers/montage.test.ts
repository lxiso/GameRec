import { describe, expect, it } from 'vitest';
import { MIN_CLIP_SEC, MontageClip, addClips, applyEdit, clock, duplicateClip, locate, makeClip, moveClip, newHistory, overlapOf, plain, previewIsPartial, previewVolume, redo, removeClip, setClip, setShape, titleIsOver, splitClip, startOf, totalOf, trimClip, undo } from './montage';

const clip = (key: string, start: number, end: number, mediaId = key): MontageClip => ({ key, mediaId, start, end, tracks: null, fade: 0, crop: null });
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

  it('a dissolve overlaps two excerpts, by no more than half of either', () => {
    const faded = setClip(setClip(abc, 'a', { fade: 0.5 }), 'b', { fade: 2 });
    expect([0, 1, 2].map((i) => overlapOf(faded, i))).toEqual([0.5, 0.5, 0]);
    expect([startOf(faded, 1), startOf(faded, 2), totalOf(faded)]).toEqual([3.5, 5, 6]);
    expect(locate(faded, 3.75)).toEqual({ index: 0, at: 3.75 });
    expect(locate(faded, 4)).toEqual({ index: 1, at: 10.5 });
    expect(locate(faded, 5.75)).toEqual({ index: 2, at: 1.75 });
    // the cut a split makes is a plain one, and the dissolve stays at the end
    expect(splitClip(faded, 'a', 2).map((c) => c.fade)).toEqual([0, 0.5, 2, 0]);
  });

  it('a vertical video is filled, except where the user chose the part, and a wide one is whole again', () => {
    const doc = { name: 'n', height: 1080, music: null, vertical: false, title: null, clips: setClip(abc, 'b', { crop: 0.1 }) };
    const tall = { ...doc, ...setShape(doc, true) };
    expect([tall.vertical, ...tall.clips.map((c) => c.crop)]).toEqual([true, 0.5, 0.1, 0.5]);
    expect(setShape(tall, true)).toEqual({});
    expect(setShape(tall, false).clips!.map((c) => c.crop)).toEqual([null, null, null]);
    expect(makeClip('x', 5, true)!.crop).toBe(0.5);
    expect(plain(tall).clips[1].crop).toBe(0.1);
  });

  it('the title is over the beginning, or over all of it', () => {
    const title = (seconds: number) => ({ text: 't', place: 'top' as const, seconds });
    expect([titleIsOver(null, 0), titleIsOver(title(2), 1.99), titleIsOver(title(2), 2), titleIsOver(title(0), 99)]).toEqual([false, true, false, true]);
  });

  it('knows what the preview can play, and sends only what was changed', () => {
    const with_ = (tracks: any) => setClip(abc, 'a', { tracks })[0];
    expect([null, [], [{ index: 0, volume: 0.4 }], [{ index: 0, volume: 1.5 }], [{ index: 1, volume: 0.5 }]].map((x) => previewVolume(with_(x)))).toEqual([1, 0, 0.4, 1, 1]);
    expect([null, [], [{ index: 0, volume: 0.4 }], [{ index: 0, volume: 1.5 }], [{ index: 1, volume: 0.5 }]].map((x) => previewIsPartial(with_(x)))).toEqual([false, false, false, true, true]);
    expect(plain({ name: 'n', height: 720, music: null, vertical: false, title: null, clips: abc }).clips[0]).toEqual({ mediaId: 'a', start: 0, end: 4 });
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
    let h = newHistory({ name: 'n', height: 1080, clips: abc, music: null, vertical: false, title: null });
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
