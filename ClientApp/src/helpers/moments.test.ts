import { describe, expect, it } from 'vitest';
import { BookmarkType } from './bookmarkType';
import { hasScore, momentsOf, tallyOf } from './moments';

describe('the moments of a match', () => {
  it('places each mark in the line, with its type by number or by name', () => {
    const marks = [
      { type: 1, time: 15 },
      { type: 'Death', time: 30 },
      { type: 'assist', time: 60 },
      { type: 'something new', time: 0 },
    ];
    expect(momentsOf(marks, 60)).toEqual([
      { type: BookmarkType.Kill, at: 25 },
      { type: BookmarkType.Death, at: 50 },
      { type: BookmarkType.Assist, at: 100 },
      { type: BookmarkType.Manual, at: 0 },
    ]);
  });

  it('leaves out what is not in the video, and has none without a duration', () => {
    expect(
      momentsOf(
        [
          { type: 1, time: 61 },
          { type: 1, time: -1 },
          { type: 1, time: NaN },
        ],
        60,
      ),
    ).toEqual([]);
    expect(momentsOf([{ type: 1, time: 1 }], 0)).toEqual([]);
    expect(momentsOf(undefined, 60)).toEqual([]);
  });

  it('believes the score of the game, and counts the marks when there is none', () => {
    const moments = momentsOf(
      [
        { type: 1, time: 1 },
        { type: 2, time: 2 },
        { type: 0, time: 3 },
      ],
      60,
    );
    expect(tallyOf({ kills: 7, deaths: 0 }, moments)).toEqual({ scored: true, kills: 7, deaths: 0, marks: 1 });
    const counted = { scored: false, kills: 1, deaths: 1, marks: 1 };
    expect(tallyOf({}, moments)).toEqual(counted);
    // what the files have when no game gave a score
    expect(
      tallyOf({ kills: 0, assists: 0, deaths: 0, champion: null, win: null }, moments),
    ).toEqual(counted);
  });

  it('takes zeros for a score when the game said something of the match', () => {
    expect(hasScore({ kills: 0, assists: 0, deaths: 0, champion: null, win: null })).toBe(false);
    expect(hasScore({ kills: 0, deaths: 0, champion: 'atlas' })).toBe(true);
    expect(hasScore({ kills: 0, deaths: 0, win: false })).toBe(true);
    expect(hasScore({ kills: 0, deaths: 0, assists: 3 })).toBe(true);
  });
});
