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

// what the game told of a match. The files have a zero where no game said anything, so a zero only counts as
// a score when something else came with it: who was played, how it ended or another number
export interface Score {
  kills?: number | null;
  assists?: number | null;
  deaths?: number | null;
  champion?: string | null;
  win?: boolean | null;
}
export const hasScore = (score: Score): boolean =>
  !!(score.kills || score.assists || score.deaths || score.champion) || score.win != null;

export interface Tally {
  // the game gave these numbers, they are not a count of marks
  scored: boolean;
  kills: number;
  deaths: number;
  marks: number;
}

// what is said of a match under its line: the score the game gave, or what was marked when it gave none
export function tallyOf(score: Score, moments: Moment[]): Tally {
  const scored = hasScore(score);
  const count = (type: BookmarkType) => moments.filter((m) => m.type === type).length;
  return {
    scored,
    kills: scored ? (score.kills ?? 0) : count(BookmarkType.Kill),
    deaths: scored ? (score.deaths ?? 0) : count(BookmarkType.Death),
    marks: count(BookmarkType.Manual),
  };
}
