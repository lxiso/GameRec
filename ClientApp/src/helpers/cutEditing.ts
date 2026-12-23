import type { DraftSegment } from './libraryDraft';

// The cuts of the Player's editor, in seconds, and the rules that keep them valid. Everything here is pure: a function takes the
// list and gives a new one (or null when the edit is not possible), so nothing of React's state is ever changed in place.
//
// What holds for a list the editor builds: sorted by start, each cut inside [0, duration], at least MIN_CUT long, no two cuts
// overlapping (touching is allowed: that is what a split makes), the id of a cut never changes while it is moved or resized.

export interface Cut {
  id: number;
  start: number;
  end: number;
}

export const MIN_CUT = 0.1;
export const DEFAULT_CUT = 10;
export const NUDGE = 0.1;
export const NUDGE_BIG = 1;
export const HISTORY_LIMIT = 100;

let lastId = 0;
export const nextCutId = () => ++lastId;

// the precision of the editor: a millisecond
export const round3 = (n: number) => Math.round(n * 1000) / 1000;

const valid = (n: number) => typeof n === 'number' && isFinite(n);

export function minCut(duration: number) {
  return Math.min(MIN_CUT, duration);
}

// the draft's segments on the editor: the ones outside the video are cut to it, the ones that are empty or not numbers are left
// out. The order is by start; overlaps are not merged (nothing is changed just by showing it)
export function segmentsToCuts(segments: DraftSegment[], duration: number): Cut[] {
  if (!valid(duration) || duration <= 0) return [];
  const out: Cut[] = [];
  for (const s of segments) {
    if (!s || !valid(s.start) || !valid(s.end)) continue;
    const start = Math.max(0, s.start);
    const end = Math.min(duration, s.end);
    if (end > start) out.push({ id: nextCutId(), start, end });
  }
  return out.sort((a, b) => a.start - b.start || a.end - b.end);
}

// the cuts the way the host takes them: in seconds, inside the video, start before end
export function cutsToSegments(cuts: Cut[], duration: number): DraftSegment[] {
  if (!valid(duration) || duration <= 0) return [];
  const out: DraftSegment[] = [];
  for (const c of cuts) {
    if (!valid(c.start) || !valid(c.end)) continue;
    const start = Math.max(0, c.start);
    const end = Math.min(duration, c.end);
    if (end > start) out.push({ start, end });
  }
  return out;
}

// the old drafts (the percentages of a duration, in the browser) on the editor
export function percentClipsToCuts(clips: { start: number; duration: number }[], duration: number): Cut[] {
  if (!Array.isArray(clips)) return [];
  return segmentsToCuts(
    clips.map((c) => ({ start: (c.start / 100) * duration, end: ((c.start + c.duration) / 100) * duration })),
    duration,
  );
}

export function cutsToPercentClips(cuts: Cut[], duration: number): { id: number; start: number; duration: number }[] {
  if (!valid(duration) || duration <= 0) return [];
  return cuts.map((c) => ({ id: c.id, start: (c.start / duration) * 100, duration: ((c.end - c.start) / duration) * 100 }));
}

export function sameCuts(a: Cut[], b: Cut[]): boolean {
  return a.length === b.length && a.every((c, i) => c.id === b[i].id && c.start === b[i].start && c.end === b[i].end);
}

export function totalLength(cuts: Cut[]): number {
  return cuts.reduce((sum, c) => sum + (c.end - c.start), 0);
}

// the room a cut has: it cannot go over the neighbours (in the order of the list) nor outside the video
function room(cuts: Cut[], index: number, duration: number) {
  const before = index > 0 ? cuts[index - 1].end : 0;
  const after = index < cuts.length - 1 ? cuts[index + 1].start : duration;
  return { lo: Math.max(0, before), hi: Math.min(duration, after) };
}

export interface Placed {
  cut: Cut;
  // the wish went past a limit (the video, a neighbour, the shortest a cut can be) and was held there
  limited: boolean;
}

// moves the cut keeping its length: `start` is where the user wants it to begin
export function moveCut(cuts: Cut[], id: number, start: number, duration: number): Placed | null {
  const index = cuts.findIndex((c) => c.id === id);
  if (index < 0 || !valid(start) || !valid(duration) || duration <= 0) return null;
  const cut = cuts[index];
  const length = cut.end - cut.start;
  const { lo, hi } = room(cuts, index, duration);
  // with no room for it (a list from an old draft that overlaps) it stays where it is
  if (hi - lo < length) return { cut, limited: true };
  const wanted = round3(start);
  const clamped = Math.min(Math.max(wanted, lo), hi - length);
  const begin = round3(clamped);
  // a rounded value must not leave the room
  const safe = Math.min(Math.max(begin, lo), hi - length);
  return { cut: { id, start: safe, end: safe + length }, limited: wanted < lo || wanted > hi - length };
}

// moves one edge. The cut keeps at least the shortest length and stays between its neighbours and the video
export function resizeCut(cuts: Cut[], id: number, edge: 'start' | 'end', value: number, duration: number): Placed | null {
  const index = cuts.findIndex((c) => c.id === id);
  if (index < 0 || !valid(value) || !valid(duration) || duration <= 0) return null;
  const cut = cuts[index];
  const { lo, hi } = room(cuts, index, duration);
  const min = minCut(duration);
  const wanted = round3(value);
  if (edge === 'start') {
    const top = cut.end - min;
    if (top < lo) return { cut, limited: true };
    const start = Math.min(Math.max(wanted, lo), top);
    return { cut: { id, start, end: cut.end }, limited: wanted < lo || wanted > top };
  }
  const bottom = cut.start + min;
  if (bottom > hi) return { cut, limited: true };
  const end = Math.min(Math.max(wanted, bottom), hi);
  return { cut: { id, start: cut.start, end }, limited: wanted < bottom || wanted > hi };
}

// start and end at once (the numbers typed in): null when it does not fit, so the editor can say so instead of bending it
export function setCutBounds(cuts: Cut[], id: number, start: number, end: number, duration: number): Cut[] | null {
  const index = cuts.findIndex((c) => c.id === id);
  if (index < 0 || !valid(start) || !valid(end) || !valid(duration) || duration <= 0) return null;
  const s = round3(start);
  const e = round3(end);
  const { lo, hi } = room(cuts, index, duration);
  if (s < lo || e > hi || e - s < minCut(duration) - 1e-9) return null;
  return replace(cuts, { id, start: s, end: e });
}

export function replace(cuts: Cut[], cut: Cut): Cut[] {
  return cuts.map((c) => (c.id === cut.id ? cut : c));
}

// a new cut at the playhead: in the free space that holds it (or comes after it), else in the nearest one before. null when
// the video has no free space of the shortest length
export function addCutAt(cuts: Cut[], at: number, duration: number): { cuts: Cut[]; id: number } | null {
  if (!valid(duration) || duration <= 0) return null;
  const min = minCut(duration);
  const time = valid(at) ? Math.min(Math.max(at, 0), duration) : 0;
  // the free gaps, from the cuts in order (an overlapping old list is swept with the furthest end seen so far)
  const gaps: { start: number; end: number }[] = [];
  let cursor = 0;
  for (const c of cuts) {
    if (c.start > cursor) gaps.push({ start: cursor, end: c.start });
    cursor = Math.max(cursor, c.end);
  }
  if (cursor < duration) gaps.push({ start: cursor, end: duration });

  let placed: { start: number; end: number } | null = null;
  for (const g of gaps) {
    const start = Math.max(g.start, time);
    if (g.end - start >= min - 1e-9) {
      placed = { start, end: Math.min(g.end, start + DEFAULT_CUT) };
      break;
    }
  }
  if (!placed) {
    for (let i = gaps.length - 1; i >= 0; i--) {
      const g = gaps[i];
      if (g.end - g.start >= min - 1e-9) {
        placed = { start: Math.max(g.start, g.end - DEFAULT_CUT), end: g.end };
        break;
      }
    }
  }
  if (!placed) return null;
  const cut: Cut = { id: nextCutId(), start: round3(placed.start), end: Math.min(duration, round3(placed.end)) };
  if (cut.end - cut.start < min - 1e-9) return null;
  const out = [...cuts, cut].sort((a, b) => a.start - b.start || a.end - b.end);
  return { cuts: out, id: cut.id };
}

// A marker can make a cut centered on its time, using only the free space around it.
export function addCutAround(cuts: Cut[], at: number, duration: number, radius = 5): { cuts: Cut[]; id: number } | null {
  if (!valid(at) || !valid(duration) || !valid(radius) || duration <= 0 || radius <= 0 || at < 0 || at > duration) return null;
  const sorted = [...cuts].sort((a, b) => a.start - b.start);
  let lo = 0;
  let hi = duration;
  for (const cut of sorted) {
    if (cut.start <= at && at <= cut.end) return null;
    if (cut.end <= at) lo = Math.max(lo, cut.end);
    if (cut.start >= at) { hi = Math.min(hi, cut.start); break; }
  }
  const start = round3(Math.max(lo, at - radius));
  const end = round3(Math.min(hi, at + radius));
  if (end - start < minCut(duration) - 1e-9) return null;
  const cut = { id: nextCutId(), start, end };
  return { cuts: [...cuts, cut].sort((a, b) => a.start - b.start || a.end - b.end), id: cut.id };
}

// which cut the playhead is in (the selected one first, for the ones that touch)
export function cutAt(cuts: Cut[], at: number, preferId?: number | null): Cut | null {
  const inside = cuts.filter((c) => at >= c.start && at <= c.end);
  return inside.find((c) => c.id === preferId) ?? inside[0] ?? null;
}

// splits the cut at the playhead in two: the first keeps the id (it is the same cut, shorter), the second is new. null when the
// playhead is not inside a cut, or either part would be shorter than the shortest cut
export function splitCut(cuts: Cut[], id: number, at: number, duration: number): { cuts: Cut[]; leftId: number; rightId: number } | null {
  const index = cuts.findIndex((c) => c.id === id);
  if (index < 0 || !valid(at) || !valid(duration)) return null;
  const cut = cuts[index];
  const point = round3(at);
  const min = minCut(duration);
  if (point - cut.start < min - 1e-9 || cut.end - point < min - 1e-9) return null;
  const right: Cut = { id: nextCutId(), start: point, end: cut.end };
  const out = [...cuts.slice(0, index), { id: cut.id, start: cut.start, end: point }, right, ...cuts.slice(index + 1)];
  return { cuts: out, leftId: cut.id, rightId: right.id };
}

export function removeCut(cuts: Cut[], id: number): Cut[] | null {
  return cuts.some((c) => c.id === id) ? cuts.filter((c) => c.id !== id) : null;
}

// ---- undo and redo ----
// The history holds whole lists (they are small, and never changed in place). A drag is one entry, not one per mouse move.

export interface History {
  past: Cut[][];
  future: Cut[][];
}

export const EMPTY_HISTORY: History = { past: [], future: [] };

export function record(history: History, before: Cut[], coalesce = false): History {
  // a run of the same kind of edit on the same cut (the arrow keys held down) is one step
  if (coalesce && history.past.length > 0) return { past: history.past, future: [] };
  return { past: [...history.past, before].slice(-HISTORY_LIMIT), future: [] };
}

export function undo(history: History, current: Cut[]): { history: History; cuts: Cut[] } | null {
  if (history.past.length === 0) return null;
  const cuts = history.past[history.past.length - 1];
  return { history: { past: history.past.slice(0, -1), future: [...history.future, current].slice(-HISTORY_LIMIT) }, cuts };
}

export function redo(history: History, current: Cut[]): { history: History; cuts: Cut[] } | null {
  if (history.future.length === 0) return null;
  const cuts = history.future[history.future.length - 1];
  return { history: { past: [...history.past, current].slice(-HISTORY_LIMIT), future: history.future.slice(0, -1) }, cuts };
}
