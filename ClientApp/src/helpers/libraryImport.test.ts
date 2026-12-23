import { describe, expect, it } from 'vitest';
import {
  EditRow,
  ImportPlan,
  ImportReport,
  applyGame,
  buildCommit,
  commitRows,
  editedDate,
  importableCount,
  pathsFromUriList,
  retryPaths,
  toEditRows,
  toLocalInput,
} from './libraryImport';

const plan = (rows: any[]): ImportPlan => ({
  planId: 'p_1',
  defaultMode: 'reference',
  truncated: false,
  unreadFolders: [],
  ready: 0,
  duplicates: 0,
  rejected: 0,
  rows: rows.map((r) => ({
    path: '/v/' + r.name,
    fileName: r.name,
    status: 'ready',
    rejection: 'none',
    duplicate: 'none',
    sizeBytes: 10,
    suggestedGame: 'Folder',
    suggestedTitle: r.name.replace(/\.[^.]+$/, ''),
    capturedAtUtc: '2026-02-03T20:00:01Z',
    needsConfirmation: false,
    ...r,
  })),
});

const rows = (): EditRow[] =>
  toEditRows(
    plan([
      { name: 'a.mp4' },
      { name: 'b.mp4', status: 'duplicate', duplicate: 'samePath', needsConfirmation: true },
      { name: 'c.txt', status: 'rejected', rejection: 'extension', suggestedGame: null },
      { name: 'd.mp4', suggestedGame: 'Sem jogo' },
    ]),
  );

describe('the rows of the preview', () => {
  it('start from what the host suggested, and the reserved no-game name is an empty field', () => {
    const r = rows();
    expect(r[0]).toMatchObject({ game: 'Folder', title: 'a', include: true, confirmed: false, capturedEdit: null });
    expect(r[3].game).toBe('');
  });

  it('send ready rows that are included, every duplicate and never a rejected row', () => {
    const r = rows();
    expect(commitRows(r).map((x) => x.fileName)).toEqual(['a.mp4', 'b.mp4', 'd.mp4']);
    r[0].include = false;
    expect(commitRows(r).map((x) => x.fileName)).toEqual(['b.mp4', 'd.mp4']);
  });

  it('count as importable only what the user confirmed: an unconfirmed duplicate is not', () => {
    const r = rows();
    expect(importableCount(r)).toBe(2);
    r[1].confirmed = true;
    expect(importableCount(r)).toBe(3);
    r[0].include = false;
    r[3].include = false;
    r[1].confirmed = false;
    expect(importableCount(r)).toBe(0);
  });

  it('say yes to a duplicate only for the rows the user confirmed', () => {
    const r = rows();
    let commit = buildCommit('p_1', 'reference', r);
    expect(commit.rows.map((x) => [x.path, x.importAnyway])).toEqual([
      ['/v/a.mp4', false],
      ['/v/b.mp4', false],
      ['/v/d.mp4', false],
    ]);
    r[1].confirmed = true;
    commit = buildCommit('p_1', 'copy', r);
    expect(commit.mode).toBe('copy');
    expect(commit.planId).toBe('p_1');
    expect(commit.rows.find((x) => x.path === '/v/b.mp4')!.importAnyway).toBe(true);
    // a ready row never carries a yes it was not asked
    expect(commit.rows.find((x) => x.path === '/v/a.mp4')!.importAnyway).toBe(false);
  });

  it('carry the edited game, title and date, and leave the date out when it was not changed', () => {
    const r = rows();
    r[0].game = '  Apex ';
    r[0].title = 'My clutch';
    r[0].capturedEdit = '2026-03-04T05:06';
    const commit = buildCommit('p_1', 'reference', r);
    expect(commit.rows[0]).toMatchObject({ game: 'Apex', title: 'My clutch' });
    expect(commit.rows[0].capturedAtUtc).toBe(new Date('2026-03-04T05:06').toISOString());
    expect(commit.rows[2].capturedAtUtc).toBeUndefined();
    // an empty or invalid date is not sent either
    r[0].capturedEdit = '';
    expect(editedDate(r[0])).toBeUndefined();
    r[0].capturedEdit = 'not a date';
    expect(editedDate(r[0])).toBeUndefined();
  });

  it('round-trip a date through the local field', () => {
    const iso = '2026-02-03T20:00:01Z';
    const local = toLocalInput(iso);
    expect(local).toMatch(/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}$/);
    expect(new Date(local).getTime()).toBe(Math.floor(new Date(iso).getTime() / 60000) * 60000);
    expect(toLocalInput('garbage')).toBe('');
  });
});

describe('the bulk actions of the game', () => {
  it('set the same game for every row that can be imported', () => {
    const out = applyGame(rows(), 'same', 'Apex');
    expect(out.map((r) => r.game)).toEqual(['Apex', 'Apex', '', 'Apex']);
  });

  it('use the parent folder the host suggested, or none', () => {
    const edited = applyGame(rows(), 'same', 'Apex');
    expect(applyGame(edited, 'parentFolder').map((r) => r.game)).toEqual(['Folder', 'Folder', '', '']);
    expect(applyGame(edited, 'none').map((r) => r.game)).toEqual(['', '', '', '']);
  });
});

describe('the report', () => {
  const report = (items: any[]): ImportReport => ({
    imported: 0,
    duplicates: 0,
    failed: 0,
    cancelled: 0,
    items: items.map((i, n) => ({ path: '/v/' + n, mode: 'copy', offerReference: false, ...i })),
  });

  it('offers to try again what failed or was cancelled, not what was left out as a duplicate', () => {
    const r = report([{ outcome: 'imported' }, { outcome: 'failed', code: 'CopyFailed' }, { outcome: 'skippedDuplicate' }, { outcome: 'cancelled' }]);
    expect(retryPaths(r)).toEqual(['/v/1', '/v/3']);
    expect(retryPaths(r, (i) => i.outcome === 'cancelled')).toEqual(['/v/3']);
  });
});

describe('a drop', () => {
  it('gives paths from a uri list, with the encoding, drives and servers', () => {
    const list = ['# comment', 'file:///home/me/My%20Videos/a.mp4', 'file:///C:/Users/me/b%C3%A9.mkv', 'file://server/share/c.mp4', 'file://localhost/tmp/d.mp4', 'https://x/e.mp4', '', 'file:///bad%ZZ.mp4'].join('\r\n');
    expect(pathsFromUriList(list)).toEqual(['/home/me/My Videos/a.mp4', 'C:/Users/me/bé.mkv', '//server/share/c.mp4', '/tmp/d.mp4']);
    expect(pathsFromUriList('')).toEqual([]);
  });
});
