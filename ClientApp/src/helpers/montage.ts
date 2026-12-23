// The editing of a montage, as plain functions: excerpts of the videos of the library, one after another, in any order and
// with repeats. Times are seconds of each video; the media are ids. The host keeps the project (Classes/Library/MontageProjects.cs)

export interface MontageClip {
  // only of this page: two excerpts may be the same piece of the same video
  key: string;
  mediaId: string;
  start: number;
  end: number;
  // the audio streams that are heard and how loud (1 is as recorded); null: the first one, as it is
  tracks: MontageTrack[] | null;
  // how long it dissolves into the next excerpt, in seconds; 0 is a plain cut
  fade: number;
  // null: the whole picture, with bars. Else it fills the frame, and this is the part that stays, from 0 (left, top) to 1
  crop: number | null;
}

// over the video from its beginning, for so many seconds (0: all of it)
export interface MontageTitle {
  text: string;
  place: 'top' | 'middle' | 'bottom';
  seconds: number;
}

export interface MontageTrack {
  index: number;
  volume: number;
}

export interface MontageMusic {
  id: string;
  volume: number;
}

export interface MontageDoc {
  name: string;
  // the shorter side of the video that comes out
  height: number;
  // 9:16 in place of 16:9
  vertical: boolean;
  title: MontageTitle | null;
  clips: MontageClip[];
  music: MontageMusic | null;
}

export const MAX_CLIPS = 200;
export const MIN_CLIP_SEC = 0.1;
export const MAX_VOLUME = 2;
export const MAX_FADE_SEC = 2;
export const MAX_HISTORY = 100;
export const HEIGHTS = [720, 1080, 1440, 2160];
export const MAX_TITLE_LENGTH = 120;
export const TITLE_PLACES: MontageTitle['place'][] = ['top', 'middle', 'bottom'];

export const frameOf = (height: number, vertical: boolean) => {
  const longer = (height * 16) / 9;
  return vertical ? { width: height, height: longer } : { width: longer, height };
};

let keys = 0;
export const newKey = () => `c${++keys}`;

// to the millisecond: finer than a frame, and the host gives back the same number it was sent
export const roundMs = (seconds: number) => Math.round(seconds * 1000) / 1000;

export const lengthOf = (clip: { start: number; end: number }) => Math.max(0, clip.end - clip.start);

// how long an excerpt and the next are seen together: what was asked for, but no more than half of either (the host has the same
// rule, MontageProjectStore.TotalSec)
export function overlapOf(clips: MontageClip[], index: number): number {
  const next = clips[index + 1];
  return next ? Math.min(clips[index].fade, lengthOf(clips[index]) / 2, lengthOf(next) / 2) : 0;
}

// when an excerpt begins in the montage: a dissolve begins before the one ahead of it has ended
export function startOf(clips: MontageClip[], index: number): number {
  let at = 0;
  for (let i = 0; i < index; i++) at += lengthOf(clips[i]) - overlapOf(clips, i);
  return at;
}
export const totalOf = (clips: MontageClip[]) => (clips.length ? startOf(clips, clips.length - 1) + lengthOf(clips[clips.length - 1]) : 0);

// a moment of the montage as an excerpt and a moment of its video (in a dissolve, the one that is ending). The end of the montage
// is the end of its last excerpt
export function locate(clips: MontageClip[], time: number): { index: number; at: number } | null {
  if (clips.length === 0) return null;
  const wanted = Math.max(0, time);
  for (let index = 0; index < clips.length; index++) {
    const into = wanted - startOf(clips, index);
    if (into < lengthOf(clips[index])) return { index, at: clips[index].start + Math.max(0, into) };
  }
  return { index: clips.length - 1, at: clips[clips.length - 1].end };
}

export const makeClip = (mediaId: string, durationSec: number, vertical = false): MontageClip | null =>
  mediaId && isFinite(durationSec) && durationSec >= MIN_CLIP_SEC ? { key: newKey(), mediaId, start: 0, end: Math.floor(durationSec * 1000) / 1000, tracks: null, fade: 0, crop: vertical ? 0.5 : null } : null;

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
  return [...clips.slice(0, index), { ...clip, end: cut, fade: 0 }, { ...clip, key: newKey(), start: cut }, ...clips.slice(index + 1)];
}

export const setClip = (clips: MontageClip[], key: string, change: Partial<Pick<MontageClip, 'tracks' | 'fade' | 'crop'>>) =>
  clips.map((c) => (c.key === key ? { ...c, ...change } : c));

// a wide picture in a vertical video would be a strip between two bars: it fills the frame, until the user says otherwise
export const setShape = (doc: MontageDoc, vertical: boolean): Partial<MontageDoc> =>
  vertical === doc.vertical ? {} : { vertical, clips: doc.clips.map((c) => ({ ...c, crop: vertical ? c.crop ?? 0.5 : null })) };

export const titleIsOver = (title: MontageTitle | null, position: number) => !!title && (title.seconds === 0 || position < title.seconds);

// the volume the preview gives the sound of an excerpt. The page can only play the first stream of a video, and no louder than it
// is: anything else is heard in the exported file
export function previewVolume(clip: MontageClip): number {
  if (!clip.tracks) return 1;
  if (clip.tracks.every((t) => t.volume === 0)) return 0;
  return clip.tracks.length === 1 && clip.tracks[0].index === 0 ? Math.min(1, clip.tracks[0].volume) : 1;
}
export const previewIsPartial = (clip: MontageClip) =>
  !!clip.tracks && clip.tracks.some((t) => t.volume > 0 && (t.index > 0 || t.volume > 1));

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
  JSON.stringify(plain(a)) === JSON.stringify(plain(b));

// the project as it is sent, without what is only of this page
export const plain = (doc: MontageDoc) => ({
  name: doc.name,
  height: doc.height,
  vertical: doc.vertical,
  title: doc.title && { text: doc.title.text, place: doc.title.place, seconds: doc.title.seconds },
  music: doc.music && { id: doc.music.id, volume: doc.music.volume },
  clips: doc.clips.map(plainClip),
});
export const plainClip = ({ mediaId, start, end, tracks, fade, crop }: MontageClip) => ({
  mediaId, start, end,
  ...(tracks && { tracks: tracks.map(({ index, volume }) => ({ index, volume })) }),
  ...(fade > 0 && { fade }),
  ...(crop !== null && { crop }),
});

export function clock(seconds: number, tenths = false): string {
  const whole = Math.max(0, tenths ? Math.floor(seconds * 10 + 1e-6) / 10 : Math.floor(seconds + 1e-6));
  const h = Math.floor(whole / 3600);
  const m = Math.floor((whole % 3600) / 60);
  const s = whole % 60;
  const text = tenths ? s.toFixed(1).padStart(4, '0') : String(Math.floor(s)).padStart(2, '0');
  return h > 0 ? `${h}:${String(m).padStart(2, '0')}:${text}` : `${m}:${text}`;
}
