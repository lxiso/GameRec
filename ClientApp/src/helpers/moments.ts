import { BookmarkType } from './bookmarkType';

export interface Moment {
  type: BookmarkType;
  // where it is in the video, from 0 to 100
  at: number;
}

const NAMES: Record<string, BookmarkType> = {
  manual: BookmarkType.Manual,
  kill: BookmarkType.Kill,
  death: BookmarkType.Death,
  assist: BookmarkType.Assist,
};

// the marks of a video, as places in its line. The type comes as a number or by its name
export function momentsOf(
  bookmarks: { type: unknown; time: number }[] | null | undefined,
  duration: number,
): Moment[] {
  if (!bookmarks || !(duration > 0)) return [];
  return bookmarks
    .filter((b) => Number.isFinite(b.time) && b.time >= 0 && b.time <= duration)
    .map((b) => ({
      type:
        typeof b.type === 'number'
          ? b.type
          : NAMES[String(b.type).toLowerCase()] ?? BookmarkType.Manual,
      at: (b.time / duration) * 100,
    }));
}

export interface Tally {
  kills: number;
  deaths: number;
  marks: number;
}

// what is said of a match under its line: the score the game gave, or what was marked when it gave none
export function tallyOf(
  score: { kills?: number | null; deaths?: number | null },
  moments: Moment[],
): Tally {
  const count = (type: BookmarkType) => moments.filter((m) => m.type === type).length;
  return {
    kills: score.kills ?? count(BookmarkType.Kill),
    deaths: score.deaths ?? count(BookmarkType.Death),
    marks: count(BookmarkType.Manual),
  };
}
