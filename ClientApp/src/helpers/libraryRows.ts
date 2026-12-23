// the library as it is drawn: rows of cards, under the day they were recorded when the list is in the order of time

export type LibraryRow =
  | { kind: 'day'; key: string; date: Date }
  // the videos of the list from `start` up to `end`, which is not in it
  | { kind: 'cards'; key: string; start: number; end: number };

export const CARD_MIN_WIDTH = 280;
export const CARD_GAP = 20;

export function columnsFor(width: number): number {
  return Math.max(1, Math.floor((width + CARD_GAP) / (CARD_MIN_WIDTH + CARD_GAP)));
}

export function isByDay(sortBy: string): boolean {
  return sortBy !== 'Smallest' && sortBy !== 'Largest';
}

const dayKey = (date: Date) => `${date.getFullYear()}-${date.getMonth() + 1}-${date.getDate()}`;

export function buildRows(
  videos: { date: string }[],
  columns: number,
  byDay: boolean,
): LibraryRow[] {
  const rows: LibraryRow[] = [];
  let day: string | null = null;
  for (let i = 0; i < videos.length; i++) {
    const last = rows[rows.length - 1];
    if (byDay) {
      const date = new Date(videos[i].date);
      const key = dayKey(date);
      if (key !== day) {
        day = key;
        if (!Number.isNaN(date.getTime())) rows.push({ kind: 'day', key: `day-${key}-${i}`, date });
        rows.push({ kind: 'cards', key: `cards-${i}`, start: i, end: i + 1 });
        continue;
      }
    }
    if (last?.kind === 'cards' && last.end - last.start < columns) last.end = i + 1;
    else rows.push({ kind: 'cards', key: `cards-${i}`, start: i, end: i + 1 });
  }
  return rows;
}

// how many days ago, by the calendar and not by the hours
export function daysAgo(date: Date, now: Date): number {
  const start = (d: Date) => Date.UTC(d.getFullYear(), d.getMonth(), d.getDate());
  return Math.round((start(now) - start(date)) / 86400000);
}
