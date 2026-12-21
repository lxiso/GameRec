import { describe, expect, it } from 'vitest';
import {
  addCutAround, addCutAt, cutsToSegments, moveCut, record, redo, resizeCut, setCutBounds, splitCut, undo,
  type Cut, EMPTY_HISTORY,
} from './cutEditing';

const cuts: Cut[] = [
  { id: 1, start: 10, end: 30 },
  { id: 2, start: 50, end: 60 },
];

describe('editing cuts in seconds', () => {
  it('keeps a moved cut inside the video and outside its neighbor without changing the input', () => {
    expect(moveCut(cuts, 1, 45, 100)?.cut).toEqual({ id: 1, start: 30, end: 50 });
    expect(moveCut(cuts, 1, -40, 100)?.cut).toEqual({ id: 1, start: 0, end: 20 });
    expect(cuts[0]).toEqual({ id: 1, start: 10, end: 30 });
  });

  it('clamps each edge at its neighbor and at the minimum length', () => {
    expect(resizeCut(cuts, 1, 'end', 99, 100)?.cut.end).toBe(50);
    expect(resizeCut(cuts, 1, 'start', 30, 100)?.cut.start).toBeCloseTo(29.9);
    expect(resizeCut(cuts, 2, 'start', -1, 100)?.cut.start).toBe(30);
  });

  it('rejects typed bounds that overlap or reverse, and accepts exact seconds', () => {
    expect(setCutBounds(cuts, 1, 15, 51, 100)).toBeNull();
    expect(setCutBounds(cuts, 1, 20, 19, 100)).toBeNull();
    expect(setCutBounds(cuts, 1, 15.12345, 35.98765, 100)?.[0]).toEqual({ id: 1, start: 15.123, end: 35.988 });
  });

  it('splits only inside a cut and sends both parts to the host in seconds', () => {
    const split = splitCut(cuts, 1, 20, 100)!;
    expect(cutsToSegments(split.cuts, 100)).toEqual([
      { start: 10, end: 20 }, { start: 20, end: 30 }, { start: 50, end: 60 },
    ]);
    expect(splitCut(cuts, 1, 10.05, 100)).toBeNull();
    expect(splitCut(cuts, 1, 50, 100)).toBeNull();
  });

  it('adds a cut into a gap without overlapping either neighbor', () => {
    const added = addCutAt(cuts, 25, 100)!;
    const inserted = added.cuts.find((c) => c.id === added.id)!;
    expect(inserted.start).toBe(30);
    expect(inserted.end).toBe(40);
    expect(cuts).toHaveLength(2);
  });

  it('makes a cut around a marker only in the free space around it', () => {
    expect(cutsToSegments(addCutAround(cuts, 40, 100)!.cuts, 100)).toEqual([
      { start: 10, end: 30 }, { start: 35, end: 45 }, { start: 50, end: 60 },
    ]);
    expect(addCutAround(cuts, 20, 100)).toBeNull();
  });

  it('restores a whole edit with undo and redo', () => {
    const after = [{ id: 1, start: 12, end: 32 }, cuts[1]];
    const history = record(EMPTY_HISTORY, cuts);
    const back = undo(history, after)!;
    expect(back.cuts).toEqual(cuts);
    expect(redo(back.history, back.cuts)?.cuts).toEqual(after);
  });
});
