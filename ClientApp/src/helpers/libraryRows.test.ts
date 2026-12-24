import { describe, expect, it } from 'vitest';
import { buildRows, columnsFor, daysAgo, isByDay } from './libraryRows';

const at = (...dates: string[]) => dates.map((date) => ({ date }));
const shape = (rows: ReturnType<typeof buildRows>) =>
  rows.map((r) => (r.kind === 'day' ? r.date.getDate() : [r.start, r.end]));

describe('the rows of the library', () => {
  it('puts a day over its videos and starts a new row at each day', () => {
    const videos = at(
      '2026-12-23T18:00:00',
      '2026-12-23T12:00:00',
      '2026-12-23T00:10:00',
      '2026-12-22T23:50:00',
    );
    expect(shape(buildRows(videos, 2, true))).toEqual([23, [0, 2], [2, 3], 22, [3, 4]]);
  });

  it('fills the rows without days when the order is not of time', () => {
    const videos = at('2026-12-23T18:00:00', '2026-12-20T12:00:00', '2026-12-23T00:10:00');
    expect(shape(buildRows(videos, 2, false))).toEqual([
      [0, 2],
      [2, 3],
    ]);
    expect(isByDay('Largest')).toBe(false);
    expect(isByDay('Oldest')).toBe(true);
  });

  it('shows every video once, a date it cannot read too, with keys that do not repeat', () => {
    const videos = at('2026-12-23T18:00:00', 'nothing', 'nothing', '2026-12-23T10:00:00');
    const rows = buildRows(videos, 3, true);
    expect(shape(rows)).toEqual([23, [0, 1], [1, 3], 23, [3, 4]]);
    expect(new Set(rows.map((r) => r.key)).size).toBe(rows.length);
    expect(buildRows([], 3, true)).toEqual([]);
  });

  it('has as many columns as fit, and never none', () => {
    expect(columnsFor(0)).toBe(1);
    expect(columnsFor(579)).toBe(1);
    expect(columnsFor(580)).toBe(2);
    expect(columnsFor(1144)).toBe(3);
  });

  it('counts the days by the calendar', () => {
    expect(daysAgo(new Date(2026, 11, 22, 23, 59), new Date(2026, 11, 23, 0, 1))).toBe(1);
    expect(daysAgo(new Date(2026, 11, 23, 0, 1), new Date(2026, 11, 23, 23, 59))).toBe(0);
    expect(daysAgo(new Date(2025, 11, 31), new Date(2026, 0, 1))).toBe(1);
  });
});
