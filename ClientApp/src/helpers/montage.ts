// The editing of a montage, as plain functions: excerpts of the videos of the library, one after another, in any order and
// with repeats. Times are seconds of each video; the media are ids. The host keeps the project (Classes/Library/MontageProjects.cs)

export interface MontageClip {
  // only of this page: two excerpts may be the same piece of the same video
  key: string;
  mediaId: string;
  start: number;
  end: number;
}

export interface MontageDoc {
  name: string;
  height: number;
  clips: MontageClip[];
}

export const MAX_CLIPS = 200;
export const MIN_CLIP_SEC = 0.1;
export const MAX_HISTORY = 100;
export const HEIGHTS = [720, 1080, 1440, 2160];

let keys = 0;
export const newKey = () => `c${++keys}`;

// to the millisecond: finer than a frame, and the host gives back the same number it was sent
export const roundMs = (seconds: number) => Math.round(seconds * 1000) / 1000;

export const lengthOf = (clip: { start: number; end: number }) => Math.max(0, clip.end - clip.start);
export const totalOf = (clips: { start: number; end: number }[]) => clips.reduce((sum, c) => sum + lengthOf(c), 0);
export const startOf = (clips: MontageClip[], index: number) => totalOf(clips.slice(0, index));

// a moment of the montage as an excerpt and a moment of its video. The end of the montage is the end of its last excerpt
export function locate(clips: MontageClip[], time: number): { index: number; at: number } | null {
  if (clips.length === 0) return null;
  let left = Math.max(0, time);
  for (let index = 0; index < clips.length; index++) {
    const length = lengthOf(clips[index]);
    if (left < length) return { index, at: clips[index].start + left };
    left -= length;
  }
  return { index: clips.length - 1, at: clips[clips.length - 1].end };
}

export const makeClip = (mediaId: string, durationSec: number): MontageClip | null =>
  mediaId && isFinite(durationSec) && durationSec >= MIN_CLIP_SEC ? { key: newKey(), mediaId, start: 0, end: Math.floor(durationSec * 1000) / 1000 } : null;

export const addClips = (clips: MontageClip[], added: MontageClip[], at = clips.length): MontageClip[] =>
  [...clips.slice(0, at), ...added, ...clips.slice(at)].slice(0, MAX_CLIPS);

export const removeClip = (clips: MontageClip[], key: string) => clips.filter((c) => c.key !== key);

export function duplicateClip(clips: MontageClip[], key: string): MontageClip[] {
  const at = clips.findIndex((c) => c.key === key);
  return at < 0 ? clips : addClips(clips, [{ ...clips[at], key: newKey() }], at + 1);
}

// puts the excerpt at a position of the list as it is without it
export function moveClip(clips: MontageClip[], key: string, to: number): MontageClip[] {
  const from = clips.findIndex((c) => c.key === key);
  const target = Math.max(0, Math.min(clips.length - 1, to));
  if (from < 0 || from === target) return clips;
  const rest = clips.filter((c) => c.key !== key);
  return [...rest.slice(0, target), clips[from], ...rest.slice(target)];
}

// one end of an excerpt, kept inside the video and at least MIN_CLIP_SEC away from the other
export function trimClip(clips: MontageClip[], key: string, edge: 'start' | 'end', value: number, durationSec: number): MontageClip[] {
  if (!isFinite(value)) return clips;
  return clips.map((c) => {
    if (c.key !== key) return c;
    const max = isFinite(durationSec) && durationSec > 0 ? Math.floor(durationSec * 1000) / 1000 : Math.max(c.end, value);
    const next = edge === 'start' ? Math.max(0, Math.min(value, c.end - MIN_CLIP_SEC)) : Math.min(max, Math.max(value, c.start + MIN_CLIP_SEC));
    const rounded = roundMs(next);
    return rounded === c[edge] ? c : { ...c, [edge]: rounded };
  });
}

// two excerpts from one, at a moment of its video; nothing when a side would be too short
export function splitClip(clips: MontageClip[], key: string, at: number): MontageClip[] {
  const index = clips.findIndex((c) => c.key === key);
  const cut = roundMs(at);
  if (index < 0 || clips.length >= MAX_CLIPS) return clips;
  const clip = clips[index];
  if (cut - clip.start < MIN_CLIP_SEC || clip.end - cut < MIN_CLIP_SEC) return clips;
  return [...clips.slice(0, index), { ...clip, end: cut }, { ...clip, key: newKey(), start: cut }, ...clips.slice(index + 1)];
}

export interface MontageHistory {
  past: MontageDoc[];
  present: MontageDoc;
  future: MontageDoc[];
  // edits in a row with the same tag (the drag of one slider) are undone at once
  tag: string | null;
}

export const newHistory = (present: MontageDoc): MontageHistory => ({ past: [], present, future: [], tag: null });

export function applyEdit(h: MontageHistory, patch: Partial<MontageDoc>, tag: string | null = null): MontageHistory {
  const present = { ...h.present, ...patch };
  if ((Object.keys(patch) as (keyof MontageDoc)[]).every((k) => present[k] === h.present[k])) return h;
  const same = tag !== null && tag === h.tag;
  return { past: same ? h.past : [...h.past, h.present].slice(-MAX_HISTORY), present, future: [], tag };
}

export function undo(h: MontageHistory): MontageHistory {
  if (h.past.length === 0) return h;
  return { past: h.past.slice(0, -1), present: h.past[h.past.length - 1], future: [h.present, ...h.future], tag: null };
}

export function redo(h: MontageHistory): MontageHistory {
  if (h.future.length === 0) return h;
  return { past: [...h.past, h.present], present: h.future[0], future: h.future.slice(1), tag: null };
}

export const sameDoc = (a: MontageDoc, b: MontageDoc) =>
  a.name === b.name && a.height === b.height && a.clips.length === b.clips.length &&
  a.clips.every((c, i) => c.mediaId === b.clips[i].mediaId && c.start === b.clips[i].start && c.end === b.clips[i].end);

export function clock(seconds: number, tenths = false): string {
  const whole = Math.max(0, tenths ? Math.floor(seconds * 10 + 1e-6) / 10 : Math.floor(seconds + 1e-6));
  const h = Math.floor(whole / 3600);
  const m = Math.floor((whole % 3600) / 60);
  const s = whole % 60;
  const text = tenths ? s.toFixed(1).padStart(4, '0') : String(Math.floor(s)).padStart(2, '0');
  return h > 0 ? `${h}:${String(m).padStart(2, '0')}:${text}` : `${m}:${text}`;
}
