import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
const listeners: ((e: Event) => void)[] = [];
vi.mock('../helpers/messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data: JSON.parse(JSON.stringify(data ?? null)) }),
  addEventListener: (_: string, handler: (e: Event) => void) => listeners.push(handler),
  removeEventListener: (_: string, handler: (e: Event) => void) => {
    const i = listeners.indexOf(handler);
    if (i >= 0) listeners.splice(i, 1);
  },
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string, opts?: any) => (opts && Object.keys(opts).some((k) => k !== 'defaultValue') ? `${key} ${JSON.stringify(opts)}` : key), i18n: { language: 'en' } }),
}));

import ImportDialog from './ImportDialog';

const tell = (message: string, body: any) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });

const capabilities = (library: any) =>
  tell('Capabilities', { game: null, platform: 'windows', library: { picker: true, pathField: true, dragPaths: false, watcher: false, ...library } });

const row = (name: string, over: any = {}) => ({
  path: '/v/' + name,
  fileName: name,
  status: 'ready',
  rejection: 'none',
  duplicate: 'none',
  sizeBytes: 100,
  suggestedGame: 'Folder',
  suggestedTitle: name.replace(/\.[^.]+$/, ''),
  capturedAtUtc: '2026-02-03T20:00:01Z',
  needsConfirmation: false,
  ...over,
});

const plan = (rows: any[], over: any = {}) =>
  tell('ImportPlan', { planId: 'p_1', defaultMode: 'reference', truncated: false, unreadFolders: [], ready: 1, duplicates: 0, rejected: 0, rows, ...over });

const last = (message: string) => [...posted].reverse().find((p) => p.message === message);

const setup = (games: string[] = ['Valorant']) => {
  const onClose = vi.fn();
  render(<ImportDialog games={games} onClose={onClose} />);
  return onClose;
};

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
});

describe('choosing what to import', () => {
  it('asks the host for the capabilities and offers the picker only when it is confirmed', () => {
    setup();
    expect(posted.some((p) => p.message === 'GetCapabilities')).toBe(true);
    expect(screen.queryByText('importPick')).toBeNull();
    capabilities({ picker: true });
    fireEvent.click(screen.getByText('importPick'));
    expect(last('ImportPick')).toBeDefined();
    expect(screen.getByText('importReading')).toBeInTheDocument();
  });

  it('keeps the typed path where there is no dialog, and says that dragging is not available', () => {
    setup();
    capabilities({ picker: false });
    expect(screen.queryByText('importPick')).toBeNull();
    expect(screen.getByText('importNoDrop')).toBeInTheDocument();
    expect(screen.queryByTestId('import-dropzone')).toBeNull();
    fireEvent.change(screen.getByLabelText('importPathLabel'), { target: { value: ' /home/me/a.mp4 \n\n/home/me/Videos ' } });
    fireEvent.click(screen.getByLabelText('importSubfolders'));
    fireEvent.click(screen.getByText('importPreviewButton'));
    expect(last('ImportPreview')!.data).toEqual({ paths: ['/home/me/a.mp4', '/home/me/Videos'], includeSubfolders: true });
  });

  it('does not ask for a preview of an empty field', () => {
    setup();
    expect(screen.getByText('importPreviewButton')).toBeDisabled();
    expect(posted.some((p) => p.message === 'ImportPreview')).toBe(false);
  });

  it('shows the drop zone only where the host says it receives the paths, and previews what is dropped', () => {
    setup();
    capabilities({ dragPaths: true });
    const zone = screen.getByTestId('import-dropzone');
    fireEvent.drop(zone, { dataTransfer: { getData: (type: string) => (type === 'text/uri-list' ? 'file:///home/me/a.mp4\r\nfile:///home/me/b.mp4' : '') } });
    expect(last('ImportPreview')!.data.paths).toEqual(['/home/me/a.mp4', '/home/me/b.mp4']);
    expect(screen.queryByText('importNoDrop')).toBeNull();
  });

  it('tells the user a notice of the host and goes back to where it was', () => {
    setup();
    capabilities({ picker: true });
    fireEvent.click(screen.getByText('importPick'));
    tell('ImportNotice', { code: 'PickCancelled' });
    expect(screen.queryByText('importReading')).toBeNull();
    expect(screen.getByText('importPick')).not.toBeDisabled();
    fireEvent.change(screen.getByLabelText('importPathLabel'), { target: { value: '/x/a.mp4' } });
    fireEvent.click(screen.getByText('importPreviewButton'));
    tell('ImportNotice', { code: 'UnknownPlan' });
    expect(screen.getByRole('alert')).toHaveTextContent('importNoticeUnknownPlan');
  });

  it('can cancel a preview that is being read', () => {
    setup();
    fireEvent.change(screen.getByLabelText('importPathLabel'), { target: { value: '/x/a.mp4' } });
    fireEvent.click(screen.getByText('importPreviewButton'));
    fireEvent.click(screen.getByText('importCancel'));
    expect(last('ImportCancel')).toBeDefined();
  });
});

describe('the preview', () => {
  const start = () => {
    const onClose = setup(['Valorant', 'Apex']);
    fireEvent.change(screen.getByLabelText('importPathLabel'), { target: { value: '/v' } });
    fireEvent.click(screen.getByText('importPreviewButton'));
    return onClose;
  };

  it('shows each row with its state: ready, duplicate with what it duplicates, rejected with why', () => {
    start();
    plan([
      row('a.mp4'),
      row('b.mp4', { status: 'duplicate', duplicate: 'exactContent', duplicateOfPath: '/lib/Old/b.mp4', needsConfirmation: true }),
      row('c.txt', { status: 'rejected', rejection: 'extension' }),
      row('d.mp4', { duplicate: 'removedBefore' }),
    ], { ready: 2, duplicates: 1, rejected: 1 });
    const items = screen.getAllByTestId('import-row');
    expect(items.map((i) => i.getAttribute('data-status'))).toEqual(['ready', 'duplicate', 'rejected', 'ready']);
    expect(within(items[1]).getByRole('note')).toHaveTextContent('importDuplicateExactContent');
    expect(within(items[1]).getByRole('note')).toHaveTextContent('/lib/Old/b.mp4');
    expect(within(items[2]).getByRole('note')).toHaveTextContent('importRejectionExtension');
    // nothing to edit on a refused row
    expect(within(items[2]).queryByRole('textbox')).toBeNull();
    // a path that was removed before is said, not blocked
    expect(within(items[3]).getByRole('note')).toHaveTextContent('importDuplicateRemovedBefore');
    expect(screen.getByRole('status')).toHaveTextContent('"ready":2');
  });

  it('imports the rows with the game, title and date the user edited, and the host gets the plan id', () => {
    start();
    plan([row('a.mp4'), row('b.mp4')]);
    fireEvent.change(screen.getByLabelText('importGameFor {"name":"a.mp4"}'), { target: { value: 'Apex' } });
    fireEvent.change(screen.getByLabelText('importTitleFor {"name":"a.mp4"}'), { target: { value: 'My clutch' } });
    fireEvent.change(screen.getByLabelText('importDateFor {"name":"a.mp4"}'), { target: { value: '2026-03-04T05:06' } });
    fireEvent.click(screen.getByLabelText('importIncludeFor {"name":"b.mp4"}'));
    fireEvent.click(screen.getByText('importConfirm {"count":1}'));
    const sent = last('ImportCommit')!.data;
    expect(sent.planId).toBe('p_1');
    expect(sent.mode).toBe('reference');
    expect(sent.rows).toEqual([{ path: '/v/a.mp4', game: 'Apex', title: 'My clutch', capturedAtUtc: new Date('2026-03-04T05:06').toISOString(), importAnyway: false }]);
    // the job is running: no second commit, no way out but the cancel
    expect(screen.getByLabelText('importClose')).toBeDisabled();
    expect(screen.queryByText(/importConfirm/)).toBeNull();
  });

  it('uses the mode of the settings and sends the one the user chose', () => {
    start();
    plan([row('a.mp4')], { defaultMode: 'copy' });
    expect(screen.getByLabelText('importModeCopy')).toBeChecked();
    expect(screen.getByText('importModeCopyHint')).toBeInTheDocument();
    fireEvent.click(screen.getByLabelText('importModeReference'));
    fireEvent.click(screen.getByText('importConfirm {"count":1}'));
    expect(last('ImportCommit')!.data.mode).toBe('reference');
  });

  it('makes the duplicate wait for the yes of that row, and says yes only to that row', () => {
    start();
    plan([
      row('a.mp4', { status: 'duplicate', duplicate: 'samePath', needsConfirmation: true }),
      row('b.mp4', { status: 'duplicate', duplicate: 'probableContent', needsConfirmation: true }),
    ], { ready: 0, duplicates: 2 });
    // nothing is confirmed: nothing to import
    expect(screen.getByText('importConfirm {"count":0}')).toBeDisabled();
    fireEvent.click(screen.getByLabelText('importAnywayFor {"name":"b.mp4"}'));
    const button = screen.getByText('importConfirm {"count":1}');
    expect(button).not.toBeDisabled();
    fireEvent.click(button);
    expect(last('ImportCommit')!.data.rows.map((r: any) => [r.path, r.importAnyway])).toEqual([
      ['/v/a.mp4', false],
      ['/v/b.mp4', true],
    ]);
  });

  it('applies the game to all, the parent folder, or none; no game does not block the import', () => {
    start();
    plan([row('a.mp4'), row('b.mp4', { suggestedGame: 'Sem jogo' })]);
    const games = () => screen.getAllByPlaceholderText('importNoGame').map((i) => (i as HTMLInputElement).value);
    expect(games()).toEqual(['Folder', '']);
    fireEvent.change(screen.getByLabelText('importBulkGame'), { target: { value: 'Apex' } });
    fireEvent.click(screen.getByText('importBulkSame'));
    expect(games()).toEqual(['Apex', 'Apex']);
    fireEvent.click(screen.getByText('importBulkParent'));
    expect(games()).toEqual(['Folder', '']);
    fireEvent.click(screen.getByText('importBulkNone'));
    expect(games()).toEqual(['', '']);
    expect(screen.getByText('importConfirm {"count":2}')).not.toBeDisabled();
  });

  it('closing drops the plan in the host and closes', () => {
    const onClose = start();
    plan([row('a.mp4')]);
    fireEvent.click(screen.getAllByText('importClose')[0]);
    expect(last('ImportCancel')).toBeDefined();
    expect(onClose).toHaveBeenCalled();
  });

  it('says that the list was cut or a folder could not be read', () => {
    start();
    plan([row('a.mp4')], { truncated: true, unreadFolders: ['/v/x'] });
    expect(screen.getByText('importTruncated')).toBeInTheDocument();
    expect(screen.getByText('importUnreadFolders {"count":1}')).toBeInTheDocument();
  });
});

describe('the job and its report', () => {
  const running = (rows: any[] = [row('a.mp4'), row('b.mp4')]) => {
    setup();
    fireEvent.change(screen.getByLabelText('importPathLabel'), { target: { value: '/v' } });
    fireEvent.click(screen.getByText('importPreviewButton'));
    plan(rows);
    fireEvent.click(screen.getByText(`importConfirm {"count":${rows.length}}`));
  };

  const done = (report: any, over: any = {}) =>
    tell('ImportDone', { mode: 'reference', cancelled: false, report: { imported: 0, duplicates: 0, failed: 0, cancelled: 0, items: [], ...report }, ...over });

  it('follows the progress, the copy and the pause for a recording', () => {
    running();
    tell('ImportProgress', { done: 1, total: 2, current: '/v/b.mp4', phase: 'copying', paused: false, bytesCopied: 1024, bytesTotal: 4096 });
    expect(screen.getByRole('status')).toHaveTextContent('importProgress {"done":1,"total":2}');
    expect(screen.getByText('/v/b.mp4')).toBeInTheDocument();
    expect(screen.getByText(/importPhaseCopying/)).toHaveTextContent('1 KB / 4 KB');
    tell('ImportProgress', { done: 1, total: 2, current: '/v/b.mp4', phase: 'waiting', paused: true, bytesCopied: 0, bytesTotal: 0 });
    expect(screen.getByText('importPaused')).toBeInTheDocument();
  });

  it('cancels with one message, says it is cancelling, and shows the partial report', () => {
    running();
    fireEvent.click(screen.getByText('importCancel'));
    expect(last('ImportCancel')).toBeDefined();
    expect(screen.getByText('importCancelling')).toBeDisabled();
    done(
      { imported: 1, cancelled: 1, items: [
        { path: '/v/a.mp4', outcome: 'imported', mode: 'reference', offerReference: false },
        { path: '/v/b.mp4', outcome: 'cancelled', mode: 'reference', offerReference: false },
      ] },
      { cancelled: true },
    );
    expect(screen.getByRole('status')).toHaveTextContent('importReportCancelled');
    expect(screen.getByRole('status')).toHaveTextContent('"imported":1');
    // what was done is not listed as a problem; what was not done is
    const items = screen.getAllByTestId('report-item');
    expect(items).toHaveLength(1);
    expect(items[0]).toHaveAttribute('data-outcome', 'cancelled');
    expect(screen.getByLabelText('importClose')).not.toBeDisabled();
  });

  it('reports each failure and duplicate, with the reason, and offers a retry of what failed', () => {
    running();
    done({
      imported: 0, failed: 1, duplicates: 1,
      items: [
        { path: '/v/a.mp4', outcome: 'failed', code: 'NotPlayable', mode: 'reference', offerReference: false },
        { path: '/v/b.mp4', outcome: 'skippedDuplicate', code: 'SamePath', mode: 'reference', offerReference: false },
      ],
    });
    const items = screen.getAllByTestId('report-item');
    expect(items).toHaveLength(2);
    expect(items[0]).toHaveTextContent('importCodeNotPlayable');
    expect(items[1]).toHaveTextContent('importOutcomeSkippedDuplicate');
    // only the failure is tried again
    fireEvent.click(screen.getByText('importRetry {"count":1}'));
    expect(last('ImportCommit')!.data.rows.map((r: any) => r.path)).toEqual(['/v/a.mp4']);
    expect(last('ImportCommit')!.data.planId).toBe('p_1');
  });

  it('offers the reference when there is no room to copy, and adds only that row by reference', () => {
    running([row('a.mp4'), row('b.mp4')]);
    done(
      {
        imported: 1, failed: 1,
        items: [
          { path: '/v/a.mp4', outcome: 'imported', mode: 'copy', offerReference: false },
          { path: '/v/b.mp4', outcome: 'failed', code: 'InsufficientSpace', mode: 'copy', offerReference: true },
        ],
      },
      { mode: 'copy' },
    );
    expect(screen.getByTestId('report-item')).toHaveTextContent('importCodeInsufficientSpace');
    fireEvent.click(screen.getByText('importAddByReference'));
    const sent = last('ImportCommit')!.data;
    expect(sent.mode).toBe('reference');
    expect(sent.rows.map((r: any) => r.path)).toEqual(['/v/b.mp4']);
  });

  it('keeps the edits of the user when it goes back to the list after a report', () => {
    running();
    done({ imported: 2, items: [] });
    expect(screen.queryAllByTestId('report-item')).toHaveLength(0);
    fireEvent.click(screen.getByText('importBack'));
    expect(screen.getAllByTestId('import-row')).toHaveLength(2);
  });

  it('says when the host turned the whole import down', () => {
    running();
    done({ refused: 'Busy' });
    expect(screen.getByRole('alert')).toHaveTextContent('importRefused');
    expect(screen.getByRole('alert')).toHaveTextContent('importCodeBusy');
  });

  it('ignores progress and plans that arrive when nothing was asked', () => {
    setup();
    tell('ImportProgress', { done: 1, total: 2, phase: 'copying', paused: false, bytesCopied: 0, bytesTotal: 0 });
    plan([row('a.mp4')]);
    expect(screen.queryByTestId('import-row')).toBeNull();
  });

  it('does not break on a message that is not json', () => {
    setup();
    fireEvent.change(screen.getByLabelText('importPathLabel'), { target: { value: '/v' } });
    fireEvent.click(screen.getByText('importPreviewButton'));
    const spy = vi.spyOn(console, 'error').mockImplementation(() => {});
    act(() => {
      listeners.slice().forEach((l) => l({ data: { message: 'ImportPlan', data: '{not json' } } as unknown as Event));
    });
    spy.mockRestore();
    expect(screen.getByText('importReading')).toBeInTheDocument();
  });
});

describe('a commit the host turns down', () => {
  const committed = (rows: any[] = [row('a.mp4')]) => {
    setup();
    fireEvent.change(screen.getByLabelText('importPathLabel'), { target: { value: '/v' } });
    fireEvent.click(screen.getByText('importPreviewButton'));
    plan(rows);
    fireEvent.click(screen.getByText(`importConfirm {"count":${rows.length}}`));
  };

  it.each(['Busy', 'NoRows', 'PathNotInPlan', 'BadMode', 'BadRequest'])('%s: shows the reason and goes back to the rows, which can be committed again', (code) => {
    committed();
    expect(screen.getByRole('status')).toHaveTextContent('importStarting');
    tell('ImportNotice', { code, scope: 'commit' });
    expect(screen.queryByText('importStarting')).toBeNull();
    expect(screen.getByRole('alert')).toHaveTextContent(`importNotice${code}`);
    expect(screen.getAllByTestId('import-row')).toHaveLength(1);
    expect(screen.getByLabelText('importClose')).not.toBeDisabled();
    posted.length = 0;
    fireEvent.click(screen.getByText('importConfirm {"count":1}'));
    expect(last('ImportCommit')).toBeDefined();
  });

  it('drops a plan the host no longer knows, and goes back to choosing', () => {
    committed();
    tell('ImportNotice', { code: 'UnknownPlan', scope: 'commit' });
    expect(screen.getByRole('alert')).toHaveTextContent('importNoticeUnknownPlan');
    expect(screen.queryByTestId('import-row')).toBeNull();
    expect(screen.getByLabelText('importPathLabel')).toBeInTheDocument();
  });

  it('unlocks also when the user had asked to cancel', () => {
    committed();
    fireEvent.click(screen.getByText('importCancel'));
    tell('ImportNotice', { code: 'Busy', scope: 'commit' });
    expect(screen.queryByText('importCancelling')).toBeNull();
    expect(screen.getByText('importConfirm {"count":1}')).toBeInTheDocument();
  });

  it('does not lose a legitimate job to a late notice of something else (a preview that was cancelled)', () => {
    committed();
    tell('ImportProgress', { done: 0, total: 1, current: '/v/a.mp4', phase: 'probing', paused: false, bytesCopied: 0, bytesTotal: 0 });
    fireEvent.click(screen.getByText('importCancel'));
    tell('ImportNotice', { code: 'PreviewCancelled' });
    tell('ImportNotice', { code: 'PickCancelled', scope: null });
    expect(screen.getByText('importCancelling')).toBeDisabled();
    tell('ImportDone', { mode: 'reference', cancelled: true, report: { imported: 0, duplicates: 0, failed: 0, cancelled: 1, items: [{ path: '/v/a.mp4', outcome: 'cancelled', mode: 'reference', offerReference: false }] } });
    expect(screen.getByRole('status')).toHaveTextContent('importReportCancelled');
  });
});

describe('the same path twice in a plan', () => {
  const twice = () => {
    setup();
    fireEvent.change(screen.getByLabelText('importPathLabel'), { target: { value: '/v' } });
    fireEvent.click(screen.getByText('importPreviewButton'));
    plan([row('a.mp4'), row('a.mp4', { status: 'duplicate', duplicate: 'samePath', needsConfirmation: true })], { ready: 1, duplicates: 1 });
  };

  it('edits and confirms each row on its own, with no repeated key', () => {
    const spy = vi.spyOn(console, 'error').mockImplementation(() => {});
    twice();
    const [first, second] = screen.getAllByTestId('import-row');
    fireEvent.change(within(first).getByLabelText('importTitleFor {"name":"a.mp4"}'), { target: { value: 'Primeiro' } });
    fireEvent.change(within(second).getByLabelText('importGameFor {"name":"a.mp4"}'), { target: { value: 'Apex' } });
    fireEvent.click(within(second).getByLabelText('importAnywayFor {"name":"a.mp4"}'));
    expect((within(first).getByLabelText('importTitleFor {"name":"a.mp4"}') as HTMLInputElement).value).toBe('Primeiro');
    expect((within(second).getByLabelText('importTitleFor {"name":"a.mp4"}') as HTMLInputElement).value).toBe('a');
    expect((within(first).getByLabelText('importGameFor {"name":"a.mp4"}') as HTMLInputElement).value).toBe('Folder');
    // taking the first out of the batch does not touch the confirmation of the second
    fireEvent.click(within(first).getByLabelText('importIncludeFor {"name":"a.mp4"}'));
    expect(within(second).getByLabelText('importAnywayFor {"name":"a.mp4"}')).toBeChecked();
    fireEvent.click(screen.getByText('importConfirm {"count":1}'));
    expect(last('ImportCommit')!.data.rows.map((r: any) => [r.title, r.game, r.importAnyway])).toEqual([['a', 'Apex', true]]);
    const keyWarnings = spy.mock.calls.filter((c) => String(c[0]).includes('same key'));
    spy.mockRestore();
    expect(keyWarnings).toHaveLength(0);
  });

  it('retries and offers the reference for the row the report points at, not for its twin', () => {
    twice();
    fireEvent.click(screen.getAllByLabelText('importAnywayFor {"name":"a.mp4"}')[0]);
    fireEvent.change(screen.getAllByLabelText('importTitleFor {"name":"a.mp4"}')[0], { target: { value: 'Um' } });
    fireEvent.change(screen.getAllByLabelText('importTitleFor {"name":"a.mp4"}')[1], { target: { value: 'Dois' } });
    fireEvent.click(screen.getByText('importConfirm {"count":2}'));
    expect(last('ImportCommit')!.data.rows.map((r: any) => r.title)).toEqual(['Um', 'Dois']);
    tell('ImportDone', {
      mode: 'copy',
      cancelled: false,
      report: {
        imported: 1, duplicates: 0, failed: 1, cancelled: 0,
        items: [
          { path: '/v/a.mp4', outcome: 'imported', mode: 'copy', offerReference: false },
          { path: '/v/a.mp4', outcome: 'failed', code: 'InsufficientSpace', mode: 'copy', offerReference: true },
        ],
      },
    });
    fireEvent.click(screen.getByText('importAddByReference'));
    expect(last('ImportCommit')!.data.rows.map((r: any) => [r.title, r.importAnyway])).toEqual([['Dois', true]]);
    tell('ImportDone', {
      mode: 'reference',
      cancelled: false,
      report: { imported: 0, duplicates: 0, failed: 1, cancelled: 0, items: [{ path: '/v/a.mp4', outcome: 'failed', code: 'NotPlayable', mode: 'reference', offerReference: false }] },
    });
    // the second report is of the one row that was sent again, so that is the row retried
    fireEvent.click(screen.getByText('importRetry {"count":1}'));
    expect(last('ImportCommit')!.data.rows.map((r: any) => r.title)).toEqual(['Dois']);
  });
});
