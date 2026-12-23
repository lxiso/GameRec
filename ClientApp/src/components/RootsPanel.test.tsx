import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import enFile from '../internationalization/locales/en.json';
import ptFile from '../internationalization/locales/pt.json';

const en = enFile.translation as Record<string, string>;
const pt = ptFile.translation as Record<string, string>;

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
  useTranslation: () => ({ t: (key: string, opts?: any) => (opts ? `${key} ${JSON.stringify(opts)}` : key), i18n: { language: 'en', exists: (key: string) => key in en } }),
}));

import RootsPanel from './RootsPanel';
import { POLL_MS, REQUEST_TIMEOUT_MS, cleanFolder, draftProblem, upsertMessage } from '../helpers/libraryRoots';

const tell = (message: string, body: any) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: typeof body === 'string' ? body : JSON.stringify(body) } } as unknown as Event));
  });

const root = (over: any = {}) => ({
  id: 'r1',
  kind: 'watched',
  label: null,
  path: 'D:\\Capturas\\OBS',
  state: 'online',
  enabled: true,
  recursive: true,
  gameFrom: 'parentFolder',
  fixedGame: null,
  stableSeconds: 5,
  watcher: 'active',
  lastScanUtc: '2026-12-20T10:00:00Z',
  lastScanComplete: true,
  scanQueued: false,
  scans: 3,
  items: 7,
  references: 5,
  missing: 0,
  ...over,
});
const status = (over: any = {}) => ({
  running: true,
  functional: true,
  paused: false,
  intervalMinutes: 5,
  waiting: 0,
  ready: 0,
  imported: 0,
  relinked: 0,
  touched: 0,
  duplicates: 0,
  gaveUp: 0,
  referenceRootsTotal: 0,
  roots: [root()],
  ...over,
});
const last = (message: string) => posted.filter((p) => p.message === message).at(-1);
// the id of the request that went out last: the host echoes it, and only that answer settles the request
const lastRequestId = () => posted.filter((p) => p.data && typeof p.data === 'object' && p.data.requestId).at(-1)?.data.requestId;
const answer = (request: any, over: any = {}) => tell('RootsState', status({ request: { requestId: lastRequestId(), ...request }, ...over }));
const notice = (code: string) => tell('RootsNotice', { code, requestId: lastRequestId() });
const count = (message: string) => posted.filter((p) => p.message === message).length;
const type = (label: RegExp | string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
});
afterEach(() => {
  vi.restoreAllMocks();
  vi.useRealTimers();
});

const open = (over: any = {}) => {
  render(<RootsPanel />);
  tell('RootsState', status(over));
};

describe('the watched folders panel: showing the state', () => {
  it('asks for the state when it is shown and says it is loading until the host answers', () => {
    render(<RootsPanel />);
    expect(count('RootsList')).toBe(1);
    expect(screen.getByText('rootsLoading')).toBeInTheDocument();
    expect(screen.getByText('rootsAdd')).toBeDisabled();
  });

  it('lists the watched folders with their state and counts, and never lists a reference folder as watched', () => {
    open({
      referenceRootsTotal: 2,
      roots: [root({ label: 'OBS' }), root({ id: 'r2', path: 'E:\\Antigas', state: 'offline' }), root({ id: 'ref', kind: 'reference', path: null })],
    });
    const items = within(screen.getByRole('list', { name: 'rootsListLabel' })).getAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(screen.getByText('OBS')).toBeInTheDocument();
    expect(screen.getByTestId('root-state-r1')).toHaveTextContent('rootsState_online');
    expect(screen.getByTestId('root-state-r2')).toHaveTextContent('rootsState_offline');
    expect(screen.getByText(/rootsReferenceNote/)).toHaveTextContent('"count":2');
  });

  it('says that nothing is watched, and that dragging is not available', () => {
    open({ roots: [] });
    expect(screen.getByText('rootsEmpty')).toBeInTheDocument();
    expect(screen.getByText('rootsNoDragNote')).toBeInTheDocument();
    expect(screen.queryByTestId('import-dropzone')).toBeNull();
  });

  it('says why a folder is not watched, with the host detail', () => {
    open({ roots: [root({ state: 'rejected', rejection: 'OverlapsRecordings', detail: 'inside the library' })] });
    expect(screen.getByRole('alert')).toHaveTextContent('rootsRejectionOverlapsRecordings');
    expect(screen.getByRole('alert')).toHaveTextContent('inside the library');
    expect(screen.getByLabelText(/rootsRescanAria/)).toBeDisabled();
  });

  it('falls back to the code when a rejection has no text', () => {
    open({ roots: [root({ state: 'rejected', rejection: 'SomethingNew' })] });
    expect(screen.getByRole('alert')).toHaveTextContent('rootsErrorUnknown');
    expect(screen.getByRole('alert')).toHaveTextContent('SomethingNew');
  });

  it('says that the monitoring is paused by a recording, and is not running', () => {
    open({ paused: true, waiting: 2 });
    expect(screen.getByText(/rootsPausedRecording/)).toBeInTheDocument();
    expect(screen.getByText(/rootsWaiting/)).toHaveTextContent('"count":2');
  });

  it('keeps the folders and says so while the monitoring has not started or does not work', () => {
    open({ running: false, functional: false });
    expect(screen.getByText('rootsNotStarted')).toBeInTheDocument();
    expect(screen.getByText('D:\\Capturas\\OBS')).toBeInTheDocument();
    tell('RootsState', status({ running: true, functional: false }));
    expect(screen.getByText('rootsNotWorking')).toBeInTheDocument();
    tell('RootsState', status());
    expect(screen.queryByText('rootsNotWorking')).toBeNull();
  });

  it('shows incomplete scans, watchers that are not available and the last error', () => {
    open({ roots: [root({ lastScanComplete: false, watcher: 'unavailable', lastError: 'IOException: x' })] });
    expect(screen.getByText('rootsScanIncomplete')).toBeInTheDocument();
    expect(screen.getByText('rootsWatcherUnavailable')).toBeInTheDocument();
    expect(screen.getByText(/rootsLastError/)).toHaveTextContent('IOException: x');
  });

  it('ignores a state that is not one', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    open();
    tell('RootsState', { roots: 'no' });
    tell('RootsState', 'not json');
    tell('RootsState', 'null');
    expect(screen.getByTestId('root-state-r1')).toBeInTheDocument();
  });
});

describe('the watched folders panel: adding, editing, pausing', () => {
  it('adds a folder: checks the form, sends one clean upsert, and closes when the host accepts', () => {
    open({ roots: [] });
    fireEvent.click(screen.getByText('rootsAdd'));
    // nothing typed: the form says so and the host is not asked
    fireEvent.click(screen.getByText('rootsSave'));
    expect(screen.getByText('rootsProblemPath')).toBeInTheDocument();
    expect(count('RootsUpsert')).toBe(0);

    type('rootsFieldPath', '  "D:\\Gravações\\OBS"  ');
    type('rootsFieldLabel', ' Meu OBS ');
    fireEvent.change(screen.getByLabelText('rootsFieldGame'), { target: { value: 'fixed' } });
    fireEvent.click(screen.getByText('rootsSave'));
    expect(screen.getByText('rootsProblemFixedGame')).toBeInTheDocument();
    type('rootsFieldFixedGame', 'Valorant');
    type('rootsFieldStable', '12');
    fireEvent.click(screen.getByLabelText('rootsFieldRecursive'));
    fireEvent.click(screen.getByText('rootsSave'));

    expect(count('RootsUpsert')).toBe(1);
    expect(last('RootsUpsert')!.data).toEqual({
      root: { path: 'D:\\Gravações\\OBS', label: 'Meu OBS', enabled: true, recursive: false, gameFrom: 'fixed', fixedGame: 'Valorant', stableSeconds: 12 },
      requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/),
    });
    // waiting for the answer: the form cannot be sent twice
    expect(screen.getByText('rootsSave')).toBeDisabled();
    fireEvent.submit(screen.getByRole('form', { name: 'rootsAddTitle' }));
    expect(count('RootsUpsert')).toBe(1);

    answer({ op: 'upsert', ok: true, id: 'r9' }, { roots: [root({ id: 'r9' })] });
    expect(screen.queryByRole('form')).toBeNull();
    expect(screen.getByText('rootsSaved')).toBeInTheDocument();
  });

  it('does not send the fixed game of a mode that does not use it, nor an empty label', () => {
    expect(upsertMessage({ path: 'D:\\a', enabled: true, recursive: true, gameFrom: 'unassigned', fixedGame: 'Old', label: '  ', stableSeconds: 5 })).toEqual({
      root: { path: 'D:\\a', enabled: true, recursive: true, gameFrom: 'unassigned', stableSeconds: 5 },
    });
  });

  it('checks the stable seconds before asking', () => {
    expect(draftProblem({ path: 'a', enabled: true, recursive: true, gameFrom: 'parentFolder', stableSeconds: 0 })).toBe('stable');
    expect(draftProblem({ path: 'a', enabled: true, recursive: true, gameFrom: 'parentFolder', stableSeconds: 3601 })).toBe('stable');
    expect(draftProblem({ path: 'a', enabled: true, recursive: true, gameFrom: 'parentFolder', stableSeconds: 1.5 })).toBe('stable');
    expect(draftProblem({ path: 'a', enabled: true, recursive: true, gameFrom: 'parentFolder', stableSeconds: NaN })).toBe('stable');
    expect(draftProblem({ path: 'a', enabled: true, recursive: true, gameFrom: 'parentFolder', stableSeconds: 3600 })).toBeNull();
    expect(cleanFolder('"C:\\x y"')).toBe('C:\\x y');
    open({ roots: [] });
    fireEvent.click(screen.getByText('rootsAdd'));
    type('rootsFieldPath', 'D:\\a');
    type('rootsFieldStable', '0');
    fireEvent.click(screen.getByText('rootsSave'));
    expect(screen.getByText(/rootsProblemStable/)).toBeInTheDocument();
    expect(count('RootsUpsert')).toBe(0);
  });

  it('keeps the form and what was typed when the host refuses the folder, and says why', () => {
    open({ roots: [] });
    fireEvent.click(screen.getByText('rootsAdd'));
    type('rootsFieldPath', 'D:\\Plays\\Sub');
    fireEvent.click(screen.getByText('rootsSave'));
    answer({ op: 'upsert', ok: false, id: 'x', code: 'OverlapsRecordings', detail: 'inside the library' }, { roots: [] });
    expect(screen.getByRole('alert')).toHaveTextContent('rootsRejectionOverlapsRecordings');
    expect(screen.getByRole('alert')).toHaveTextContent('inside the library');
    expect(screen.getByLabelText('rootsFieldPath')).toHaveValue('D:\\Plays\\Sub');
    // and it can be sent again once it is fixed
    expect(screen.getByText('rootsSave')).not.toBeDisabled();
  });

  it('says when the folder was saved but is not there now', () => {
    open({ roots: [] });
    fireEvent.click(screen.getByText('rootsAdd'));
    type('rootsFieldPath', 'Z:\\Rede');
    fireEvent.click(screen.getByText('rootsSave'));
    answer({ op: 'upsert', ok: true, id: 'r5', offline: true }, { roots: [root({ id: 'r5', state: 'offline' })] });
    expect(screen.getByText('rootsSavedOffline')).toBeInTheDocument();
  });

  it('edits a folder: the path stays, the id goes with the settings', () => {
    open({ roots: [root({ label: 'OBS', gameFrom: 'fixed', fixedGame: 'CS2' })] });
    fireEvent.click(screen.getByLabelText(/rootsEditAria/));
    expect(screen.getByLabelText('rootsFieldPath')).toHaveAttribute('readonly');
    expect(screen.getByLabelText('rootsFieldPath')).toHaveValue('D:\\Capturas\\OBS');
    expect(screen.getByLabelText('rootsFieldFixedGame')).toHaveValue('CS2');
    type('rootsFieldStable', '30');
    fireEvent.click(screen.getByText('rootsSave'));
    expect(last('RootsUpsert')!.data.root).toMatchObject({ id: 'r1', path: 'D:\\Capturas\\OBS', stableSeconds: 30, gameFrom: 'fixed', fixedGame: 'CS2', label: 'OBS' });
    answer({ op: 'upsert', ok: true, id: 'r1' }, { roots: [root({ stableSeconds: 30 })] });
    expect(screen.queryByRole('form')).toBeNull();
  });

  it('cancels a form without sending anything', () => {
    open();
    fireEvent.click(screen.getByLabelText(/rootsEditAria/));
    fireEvent.click(screen.getByText('rootsCancel'));
    expect(screen.queryByRole('form')).toBeNull();
    expect(count('RootsUpsert')).toBe(0);
  });

  it('pauses and resumes a folder keeping every other field', () => {
    open({ roots: [root({ gameFrom: 'fixed', fixedGame: 'CS2', recursive: false, stableSeconds: 9, label: 'X' })] });
    fireEvent.click(screen.getByLabelText(/rootsPauseAria/));
    expect(last('RootsUpsert')!.data.root).toEqual({ id: 'r1', path: 'D:\\Capturas\\OBS', label: 'X', enabled: false, recursive: false, gameFrom: 'fixed', fixedGame: 'CS2', stableSeconds: 9 });
    answer({ op: 'upsert', ok: true, id: 'r1' }, { roots: [root({ enabled: false, state: 'disabled' })] });
    expect(screen.getByTestId('root-state-r1')).toHaveTextContent('rootsState_disabled');
    expect(screen.getByLabelText(/rootsRescanAria/)).toBeDisabled();
    fireEvent.click(screen.getByLabelText(/rootsResumeAria/));
    expect(last('RootsUpsert')!.data.root.enabled).toBe(true);
  });

  it('does not close a form being filled in when another folder is paused', () => {
    open({ roots: [root(), root({ id: 'r2', path: 'E:\\Outra' })] });
    fireEvent.click(screen.getByText('rootsAdd'));
    type('rootsFieldPath', 'F:\\Nova');
    fireEvent.click(screen.getAllByLabelText(/rootsPauseAria/)[1]);
    answer({ op: 'upsert', ok: true, id: 'r2' });
    expect(screen.getByLabelText('rootsFieldPath')).toHaveValue('F:\\Nova');
  });

  it('a folder that goes away while it is edited closes its form', () => {
    open();
    fireEvent.click(screen.getByLabelText(/rootsEditAria/));
    tell('RootsState', status({ roots: [] }));
    expect(screen.queryByRole('form')).toBeNull();
  });
});

describe('the watched folders panel: stopping and rescanning', () => {
  it('says what stopping does, asks first, and sends the id only when confirmed', () => {
    open();
    fireEvent.click(screen.getByLabelText(/rootsStopAria/));
    expect(screen.getByRole('alertdialog')).toHaveTextContent('rootsStopConfirm');
    fireEvent.click(screen.getByText('rootsStopNo'));
    expect(screen.queryByRole('alertdialog')).toBeNull();
    expect(count('RootsRemove')).toBe(0);
    fireEvent.click(screen.getByLabelText(/rootsStopAria/));
    fireEvent.click(screen.getByText('rootsStopYes'));
    expect(last('RootsRemove')!.data).toEqual({ id: 'r1', requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/) });
    answer({ op: 'remove', ok: true, id: 'r1' }, { roots: [], referenceRootsTotal: 1 });
    expect(screen.getByText('rootsStopped')).toBeInTheDocument();
    expect(screen.getByText('rootsEmpty')).toBeInTheDocument();
    expect(screen.getByText(/rootsReferenceNote/)).toBeInTheDocument();
  });

  it('the english and portuguese texts say that the items stay and no file is deleted', () => {
    expect(en.rootsStop.toLowerCase()).toContain('stop monitoring');
    expect(en.rootsStopAria).toMatch(/existing library items remain/);
    expect(en.rootsStopConfirm).toMatch(/stay there/);
    expect(en.rootsStopConfirm).toMatch(/no file in the folder is deleted/);
    expect(pt.rootsStop).toMatch(/Parar de monitorar/);
    expect(pt.rootsStopConfirm).toMatch(/continuam lá/);
    expect(pt.rootsStopConfirm).toMatch(/nenhum arquivo da pasta é apagado/);
    // nothing promises dragging, and the stop button never says "remove" or "delete"
    expect(en.rootsNoDragNote).toMatch(/not available/);
    expect(en.rootsStop + pt.rootsStop).not.toMatch(/delete|remove|apagar|remover/i);
  });

  it('a refused removal is told and the list stays as the host says', () => {
    open();
    fireEvent.click(screen.getByLabelText(/rootsStopAria/));
    fireEvent.click(screen.getByText('rootsStopYes'));
    answer({ op: 'remove', ok: false, id: 'r1', code: 'SettingsFailed' });
    expect(screen.getByRole('alert')).toHaveTextContent('rootsRejectionSettingsFailed');
    expect(screen.getByTestId('root-state-r1')).toBeInTheDocument();
  });

  it('rescans one folder and all, and tells what the host refuses', () => {
    open({ roots: [root(), root({ id: 'r2', path: 'E:\\Outra' })] });
    fireEvent.click(screen.getAllByLabelText(/rootsRescanAria/)[1]);
    expect(last('RootsRescan')!.data).toEqual({ id: 'r2', requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/) });
    answer({ op: 'rescan', ok: true, id: 'r2' }, { roots: [root(), root({ id: 'r2', path: 'E:\\Outra', scanQueued: true })] });
    expect(screen.getByText('rootsRescanQueued')).toBeInTheDocument();
    expect(screen.getAllByLabelText(/rootsRescanAria/)[1]).toBeDisabled();
    fireEvent.click(screen.getByText('rootsRescanAll'));
    expect(last('RootsRescan')!.data).toEqual({ requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/) });
    answer({ op: 'rescan', ok: false, code: 'NotRunning' });
    expect(screen.getByRole('alert')).toHaveTextContent('rootsScanRefusedNotRunning');
  });

  it('an offline folder can still be rescanned and shows as unavailable', () => {
    open({ roots: [root({ state: 'offline' })] });
    expect(screen.getByTestId('root-state-r1')).toHaveTextContent('rootsState_offline');
    expect(screen.getByLabelText(/rootsRetryAria/)).not.toBeDisabled();
  });
});

describe('the watched folders panel: answers that arrive late, twice or never', () => {
  it('an answer to something else does not release the request that waits', () => {
    open();
    fireEvent.click(screen.getByLabelText(/rootsStopAria/));
    fireEvent.click(screen.getByText('rootsStopYes'));
    // the answer of an old upsert of another folder: the state is taken, the request still waits
    answer({ op: 'upsert', ok: true, id: 'other' });
    expect(screen.getByLabelText(/rootsRescanAria/)).toBeDisabled();
    expect(screen.queryByText('rootsSaved')).toBeNull();
    answer({ op: 'remove', ok: true, id: 'r1' }, { roots: [] });
    expect(screen.getByText('rootsStopped')).toBeInTheDocument();
  });

  it('the answer of an earlier request of the same kind about another folder does not release the one that waits', () => {
    open({ roots: [root(), root({ id: 'r2', path: 'E:\\Outra' })] });
    fireEvent.click(screen.getAllByLabelText(/rootsRescanAria/)[0]);
    answer({ op: 'rescan', ok: false, id: 'r2', code: 'UnknownRoot', requestId: 'de-outra-pergunta' });
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.getAllByLabelText(/rootsRescanAria/)[0]).toBeDisabled();
    answer({ op: 'rescan', ok: true, id: 'r1' });
    expect(screen.getByText('rootsRescanQueued')).toBeInTheDocument();
  });

  it('one request at a time: a second click while one waits sends nothing', () => {
    open({ roots: [root(), root({ id: 'r2', path: 'E:\\Outra' })] });
    fireEvent.click(screen.getAllByLabelText(/rootsRescanAria/)[0]);
    expect(screen.getAllByLabelText(/rootsRescanAria/)[1]).toBeDisabled();
    fireEvent.click(screen.getAllByLabelText(/rootsRescanAria/)[1]);
    expect(count('RootsRescan')).toBe(1);
  });

  it('a notice of the host (the request was not understood) ends the wait with its code', () => {
    open();
    fireEvent.click(screen.getByLabelText(/rootsPauseAria/));
    notice('TooLarge');
    expect(screen.getByRole('alert')).toHaveTextContent('rootsRejectionTooLarge');
    expect(screen.getByLabelText(/rootsPauseAria/)).not.toBeDisabled();
  });

  it('a notice that does not name the request that waits (or names another) does not end the wait', () => {
    open();
    fireEvent.click(screen.getByLabelText(/rootsPauseAria/));
    tell('RootsNotice', { code: 'BadRequest' });
    tell('RootsNotice', { code: 'BadRequest', requestId: 'outro' });
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.getByLabelText(/rootsPauseAria/)).toBeDisabled();
  });

  it('an answer without the id of the request that waits is a state only', () => {
    open();
    fireEvent.click(screen.getByLabelText(/rootsPauseAria/));
    tell('RootsState', status({ request: { op: 'upsert', ok: true, id: 'r1' } }));
    expect(screen.getByLabelText(/rootsPauseAria/)).toBeDisabled();
  });

  it('a notice with nothing waiting changes nothing', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    open();
    tell('RootsNotice', { code: 'BadRequest' });
    tell('RootsNotice', 'not json');
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('no answer in time: the wait ends with an error, and the late answer is only a state', () => {
    vi.useFakeTimers();
    open();
    fireEvent.click(screen.getByLabelText(/rootsPauseAria/));
    expect(screen.getByLabelText(/rootsPauseAria/)).toBeDisabled();
    act(() => {
      vi.advanceTimersByTime(REQUEST_TIMEOUT_MS + 1);
    });
    expect(screen.getByRole('alert')).toHaveTextContent('rootsRejectionNoAnswer');
    expect(screen.getByLabelText(/rootsPauseAria/)).not.toBeDisabled();
    answer({ op: 'upsert', ok: true, id: 'r1' }, { roots: [root({ enabled: false, state: 'disabled' })] });
    // the error stays until it is dismissed: the late answer does not pretend nothing happened
    expect(screen.getByRole('alert')).toHaveTextContent('rootsRejectionNoAnswer');
    expect(screen.getByTestId('root-state-r1')).toHaveTextContent('rootsState_disabled');
  });

  it('an offline folder has one action, "try again", that is the same scan request; an online one keeps "rescan"', () => {
    open({ roots: [root({ id: 'r1', state: 'offline' }), root({ id: 'r2', path: 'E:\\Outra' })] });
    expect(screen.getAllByLabelText(/rootsRetryAria/)).toHaveLength(1);
    expect(screen.getAllByLabelText(/rootsRescanAria/)).toHaveLength(1);
    expect(screen.getByText('rootsRetry')).toBeInTheDocument();
    fireEvent.click(screen.getByLabelText(/rootsRetryAria/));
    expect(last('RootsRescan')!.data).toEqual({ id: 'r1', requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/) });
    expect(screen.getByLabelText(/rootsRetryAria/)).toBeDisabled();
    // still not there: the state and the error the host says are shown, and the action is back
    answer({ op: 'rescan', ok: true, id: 'r1' }, { roots: [root({ id: 'r1', state: 'offline', lastError: 'gone' }), root({ id: 'r2', path: 'E:\\Outra' })] });
    expect(screen.getByText('rootsRescanQueued')).toBeInTheDocument();
    expect(screen.getByTestId('root-state-r1')).toHaveTextContent('rootsState_offline');
    expect(screen.getByRole('alert')).toHaveTextContent('rootsLastError');
    expect(screen.getByLabelText(/rootsRetryAria/)).not.toBeDisabled();
    // a push says it is back: the button is the usual one again
    tell('RootsState', status({ roots: [root({ id: 'r1', state: 'online' }), root({ id: 'r2', path: 'E:\\Outra' })] }));
    expect(screen.queryByLabelText(/rootsRetryAria/)).toBeNull();
    expect(screen.getAllByLabelText(/rootsRescanAria/)).toHaveLength(2);
  });

  it('time-out, the same operation sent again: the late answer of the first one does not settle the second', () => {
    vi.useFakeTimers();
    open();
    fireEvent.click(screen.getByLabelText(/rootsRescanAria/));
    const first = lastRequestId();
    act(() => {
      vi.advanceTimersByTime(REQUEST_TIMEOUT_MS + 1);
    });
    fireEvent.click(screen.getByLabelText(/rootsRescanAria/));
    const second = lastRequestId();
    expect(count('RootsRescan')).toBe(2);
    expect(second).not.toBe(first);
    // the answer to the first one (same op, same folder) comes late: the state is shown, the second request still waits
    tell('RootsState', status({ request: { op: 'rescan', ok: true, id: 'r1', requestId: first }, roots: [root({ state: 'scanning' })] }));
    expect(screen.getByTestId('root-state-r1')).toHaveTextContent('rootsState_scanning');
    expect(screen.getByLabelText(/rootsRescanAria/)).toBeDisabled();
    // a late notice of the first one is no more than that
    tell('RootsNotice', { code: 'Unexpected', requestId: first });
    expect(screen.getByLabelText(/rootsRescanAria/)).toBeDisabled();
    // the answer to the second one settles it
    tell('RootsState', status({ request: { op: 'rescan', ok: true, id: 'r1', requestId: second } }));
    expect(screen.getByLabelText(/rootsRescanAria/)).not.toBeDisabled();
  });

  it('asks again while the monitoring is not known to work, and stops when it does', () => {
    vi.useFakeTimers();
    render(<RootsPanel />);
    expect(count('RootsList')).toBe(1);
    act(() => {
      vi.advanceTimersByTime(POLL_MS);
    });
    expect(count('RootsList')).toBe(2);
    tell('RootsState', status({ running: true, functional: false }));
    act(() => {
      vi.advanceTimersByTime(POLL_MS);
    });
    expect(count('RootsList')).toBe(3);
    tell('RootsState', status());
    act(() => {
      vi.advanceTimersByTime(POLL_MS * 4);
    });
    expect(count('RootsList')).toBe(3);
    // and it starts again if the monitoring stops working
    tell('RootsState', status({ functional: false }));
    act(() => {
      vi.advanceTimersByTime(POLL_MS);
    });
    expect(count('RootsList')).toBe(4);
  });

  it('listens before it asks, listens once, and stops listening and polling when it is closed', () => {
    vi.useFakeTimers();
    const { unmount } = render(<RootsPanel />);
    // the capabilities hook listens too; the panel adds its own
    const open = listeners.length;
    expect(open).toBeGreaterThanOrEqual(2);
    expect(count('RootsList')).toBe(1);
    unmount();
    expect(listeners).toHaveLength(0);
    const before = posted.length;
    act(() => {
      vi.advanceTimersByTime(POLL_MS * 5);
    });
    expect(posted.length).toBe(before);
  });

  it('a pending request that is closed away does not fire its time-out nor set state afterwards', () => {
    vi.useFakeTimers();
    const spy = vi.spyOn(console, 'error').mockImplementation(() => {});
    open();
    fireEvent.click(screen.getByLabelText(/rootsRescanAria/));
    cleanup();
    act(() => {
      vi.advanceTimersByTime(REQUEST_TIMEOUT_MS * 2);
    });
    expect(spy).not.toHaveBeenCalled();
    spy.mockRestore();
  });

  it('a message that arrives after the panel was closed finds no listener', () => {
    const { unmount } = render(<RootsPanel />);
    unmount();
    expect(() => tell('RootsState', status())).not.toThrow();
  });

  it('a second panel (the page opened again) starts from nothing: no old state, its own request', () => {
    const first = render(<RootsPanel />);
    tell('RootsState', status());
    first.unmount();
    render(<RootsPanel />);
    expect(screen.getByText('rootsLoading')).toBeInTheDocument();
    expect(count('RootsList')).toBe(2);
  });
});

describe('the watched folders panel: the folder dialog', () => {
  const capabilities = (folderPicker?: boolean) =>
    tell('Capabilities', { game: null, library: { picker: true, pathField: true, dragPaths: false, watcher: true, folderPicker } });

  it('offers the dialog only when the host confirms it, and asks to type otherwise', () => {
    open({ roots: [] });
    fireEvent.click(screen.getByText('rootsAdd'));
    expect(screen.queryByText('rootsChoose')).toBeNull();
    expect(screen.getByText('rootsPathTypedHint')).toBeInTheDocument();
    capabilities(false);
    expect(screen.queryByText('rootsChoose')).toBeNull();
    capabilities(true);
    expect(screen.getByText('rootsChoose')).toBeInTheDocument();
    expect(screen.getByText('rootsPathHint')).toBeInTheDocument();
  });

  it('the capabilities that arrive after the panel (startup race) turn the dialog on without losing what was typed', () => {
    open({ roots: [] });
    fireEvent.click(screen.getByText('rootsAdd'));
    type('rootsFieldPath', 'D:\\digitado');
    capabilities(true);
    expect(screen.getByLabelText('rootsFieldPath')).toHaveValue('D:\\digitado');
    expect(screen.getByText('rootsChoose')).toBeInTheDocument();
  });

  it('puts the chosen folder in the field, saves nothing by itself, and a cancelled dialog is silent', () => {
    open({ roots: [] });
    capabilities(true);
    fireEvent.click(screen.getByText('rootsAdd'));
    fireEvent.click(screen.getByText('rootsChoose'));
    expect(count('RootsPick')).toBe(1);
    expect(screen.getByText('rootsPicking')).toBeDisabled();
    tell('RootsNotice', { code: 'PickCancelled' });
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.getByText('rootsChoose')).not.toBeDisabled();
    fireEvent.click(screen.getByText('rootsChoose'));
    tell('RootsPicked', { path: 'D:\\Escolhida' });
    expect(screen.getByLabelText('rootsFieldPath')).toHaveValue('D:\\Escolhida');
    expect(count('RootsUpsert')).toBe(0);
    fireEvent.click(screen.getByText('rootsSave'));
    expect(last('RootsUpsert')!.data.root.path).toBe('D:\\Escolhida');
  });

  it('a dialog that fails is said, and the typed path still works', () => {
    open({ roots: [] });
    capabilities(true);
    fireEvent.click(screen.getByText('rootsAdd'));
    fireEvent.click(screen.getByText('rootsChoose'));
    tell('RootsNotice', { code: 'PickFailed' });
    expect(screen.getByRole('alert')).toHaveTextContent('rootsPickPickFailed');
    type('rootsFieldPath', 'D:\\digitado');
    expect(screen.getByLabelText('rootsFieldPath')).toHaveValue('D:\\digitado');
  });

  it('an old choice is not put back into a form opened later', () => {
    open({ roots: [] });
    capabilities(true);
    fireEvent.click(screen.getByText('rootsAdd'));
    fireEvent.click(screen.getByText('rootsChoose'));
    tell('RootsPicked', { path: 'D:\\Escolhida' });
    fireEvent.click(screen.getByText('rootsCancel'));
    fireEvent.click(screen.getByText('rootsAdd'));
    expect(screen.getByLabelText('rootsFieldPath')).toHaveValue('');
  });

  it('a path that arrives with no dialog being waited for is ignored by a closed form', () => {
    open({ roots: [] });
    capabilities(true);
    expect(() => tell('RootsPicked', { path: 'D:\\Sozinha' })).not.toThrow();
    fireEvent.click(screen.getByText('rootsAdd'));
    expect(screen.getByLabelText('rootsFieldPath')).toHaveValue('');
  });
});

describe('the watched folders panel: videos that came in by themselves', () => {
  it('says how many came in since the page was opened, and not what was already counted', () => {
    open({ imported: 10, relinked: 1 });
    expect(screen.queryByText(/rootsArrived/)).toBeNull();
    tell('RootsState', status({ imported: 12, relinked: 1 }));
    expect(screen.getByText(/rootsArrivedImported/)).toHaveTextContent('"count":2');
    expect(screen.queryByText(/rootsArrivedRelinked/)).toBeNull();
    tell('RootsState', status({ imported: 12, relinked: 3 }));
    expect(screen.getByText(/rootsArrivedRelinked/)).toHaveTextContent('"count":2');
  });

  it('a dismissed note comes back only for what arrives later', () => {
    open({ imported: 0 });
    tell('RootsState', status({ imported: 2 }));
    fireEvent.click(within(screen.getByText(/rootsArrivedImported/).parentElement!).getByText('libraryDismiss'));
    expect(screen.queryByText(/rootsArrivedImported/)).toBeNull();
    tell('RootsState', status({ imported: 2 }));
    expect(screen.queryByText(/rootsArrivedImported/)).toBeNull();
    tell('RootsState', status({ imported: 3 }));
    expect(screen.getByText(/rootsArrivedImported/)).toHaveTextContent('"count":1');
  });

  it('counters that go down (the app was restarted) start again without a false note', () => {
    open({ imported: 5 });
    tell('RootsState', status({ imported: 0 }));
    expect(screen.queryByText(/rootsArrived/)).toBeNull();
    tell('RootsState', status({ imported: 1 }));
    expect(screen.getByText(/rootsArrivedImported/)).toHaveTextContent('"count":1');
  });
});

describe('the watched folders panel: folders kept without monitoring (watch off)', () => {
  const kept = (over: any = {}) => root({ id: 'u1', kind: 'unwatched', state: 'unwatched', label: 'Antiga', path: 'D:\\Antiga', items: 0, lastScanUtc: null, watcher: 'off', ...over });

  it('lists a kept folder as not monitored, next to a monitored one, and offers no pause or edit for it', () => {
    open({ roots: [root({ label: 'OBS' }), kept()] });
    const rows = within(screen.getByRole('list', { name: 'rootsListLabel' })).getAllByRole('listitem');
    expect(rows).toHaveLength(2);
    expect(screen.getByTestId('root-state-u1')).toHaveTextContent('rootsState_unwatched');
    const row = screen.getByRole('listitem', { name: 'Antiga' });
    expect(within(row).getByText('rootsUnwatchedNote')).toBeInTheDocument();
    expect(within(row).queryByLabelText(/rootsEditAria/)).toBeNull();
    expect(within(row).queryByLabelText(/rootsPauseAria|rootsResumeAria/)).toBeNull();
    expect(within(row).getByLabelText(/rootsStartAria/)).toBeEnabled();
    // nothing to look at when it holds no video
    expect(within(row).getByLabelText(/rootsRescanAria/)).toBeDisabled();
    // the empty note is not said while a folder is kept
    expect(screen.queryByText('rootsEmpty')).toBeNull();
  });

  it('only a kept folder that holds videos can be rescanned (to say whether they are there)', () => {
    open({ roots: [kept({ items: 4 })] });
    fireEvent.click(screen.getByLabelText(/rootsRescanAria/));
    expect(last('RootsRescan')!.data).toEqual({ id: 'u1', requestId: expect.any(String) });
  });

  it('starting to monitor asks first, says that everything found will be added, and sends watch true with the rest as it was', () => {
    open({ roots: [kept({ gameFrom: 'fixed', fixedGame: 'Jogo X', stableSeconds: 9, recursive: false })] });
    fireEvent.click(screen.getByLabelText(/rootsStartAria/));
    expect(screen.getByRole('alertdialog')).toHaveTextContent('rootsStartConfirm');
    expect(count('RootsUpsert')).toBe(0);
    fireEvent.click(screen.getByText('rootsStartNo'));
    expect(screen.queryByRole('alertdialog')).toBeNull();
    expect(count('RootsUpsert')).toBe(0);
    fireEvent.click(screen.getByLabelText(/rootsStartAria/));
    fireEvent.click(screen.getByText('rootsStartYes'));
    const sent = last('RootsUpsert')!.data;
    expect(sent.root).toEqual({ id: 'u1', path: 'D:\\Antiga', label: 'Antiga', enabled: true, recursive: false, gameFrom: 'fixed', fixedGame: 'Jogo X', stableSeconds: 9, watch: true });
    answer({ op: 'upsert', ok: true, id: 'u1', promoted: true }, { roots: [root({ id: 'u1', label: 'Antiga', path: 'D:\\Antiga' })] });
    expect(screen.getByTestId('root-state-u1')).toHaveTextContent('rootsState_online');
    expect(screen.queryByLabelText(/rootsStartAria/)).toBeNull();
  });

  it('a folder that was refused is not offered to start', () => {
    open({ roots: [kept({ state: 'rejected', rejection: 'NotFound' })] });
    expect(screen.getByLabelText(/rootsStartAria/)).toBeDisabled();
  });

  it('removing a kept folder from the list keeps the videos by default and says so', () => {
    open({ roots: [kept({ items: 3 })] });
    fireEvent.click(screen.getByLabelText(/rootsStopAria/));
    const dialog = screen.getByRole('alertdialog');
    expect(dialog).toHaveTextContent('rootsRemoveConfirm');
    fireEvent.click(screen.getByText('rootsRemoveYes'));
    expect(last('RootsRemove')!.data).toEqual({ id: 'u1', requestId: expect.any(String) });
  });
});

describe('the watched folders panel: stopping and forgetting the videos', () => {
  const stopDialog = () => {
    fireEvent.click(screen.getByLabelText(/rootsStopAria/));
    return screen.getByRole('alertdialog');
  };

  it('offers the safe choice first, and the removal from the library only as an explicit second button with the count', () => {
    open();
    const dialog = stopDialog();
    const buttons = within(dialog).getAllByRole('button').map((b) => b.textContent);
    expect(buttons).toEqual(['rootsStopYes', expect.stringContaining('rootsStopForget'), 'rootsStopNo']);
    // the number is the references, not every item of the folder (7): the others stay in the library
    expect(buttons[1]).toContain('"count":5');
    expect(buttons[1]).not.toContain('"count":7');
    const note = within(dialog).getByText(/rootsStopForgetNote/);
    expect(note).toHaveTextContent('"count":5');
    expect(note).toHaveTextContent('"total":7');
    // the plain stop sends no forget flag at all
    fireEvent.click(within(dialog).getByText('rootsStopYes'));
    expect(last('RootsRemove')!.data).toEqual({ id: 'r1', requestId: expect.any(String) });
    expect(last('RootsRemove')!.data).not.toHaveProperty('forgetItems');
  });

  it('does not offer to forget a folder that holds no video', () => {
    open({ roots: [root({ items: 0, references: 0 })] });
    const dialog = stopDialog();
    expect(within(dialog).queryByText(/rootsStopForget/)).toBeNull();
  });

  it('does not offer to forget a folder whose videos are not references, or whose host does not say', () => {
    open({ roots: [root({ items: 4, references: 0 })] });
    expect(within(stopDialog()).queryByText(/rootsStopForget/)).toBeNull();
  });

  it('does not offer it when the host does not say how many are references', () => {
    open({ roots: [root({ items: 4, references: undefined })] });
    expect(within(stopDialog()).queryByText(/rootsStopForget/)).toBeNull();
  });

  it('sends forgetItems only after the explicit button, and tells how many left', () => {
    open();
    fireEvent.click(within(stopDialog()).getByText(/rootsStopForget/, { selector: 'button' }));
    expect(last('RootsRemove')!.data).toEqual({ id: 'r1', forgetItems: true, requestId: expect.any(String) });
    answer({ op: 'remove', ok: true, id: 'r1', forgotten: 7, forgetKept: 1, forgetFailed: 2 }, { roots: [] });
    const said = screen.getByText(/rootsStoppedForgot/);
    expect(said).toHaveTextContent('"count":7');
    expect(said).toHaveTextContent('rootsForgetKept');
    expect(said).toHaveTextContent('rootsForgetFailed');
  });

  it('says that the videos stayed when the host could not take them out, with the reason', () => {
    open();
    fireEvent.click(within(stopDialog()).getByText(/rootsStopForget/, { selector: 'button' }));
    answer({ op: 'remove', ok: true, id: 'r1', forgetCode: 'NotReady' }, { roots: [] });
    expect(screen.getByText(/rootsStopped/)).toHaveTextContent('rootsForgetNotReady');
  });

  it('cancelling the dialog sends nothing', () => {
    open();
    fireEvent.click(within(stopDialog()).getByText('rootsStopNo'));
    expect(count('RootsRemove')).toBe(0);
  });

  it('the texts say that only the library forgets, the files stay, and what is lost with the item', () => {
    expect(en.rootsStopForgetNote).toMatch(/files stay in the folder/);
    expect(en.rootsStopForgetNote).toMatch(/favorites/);
    expect(en.rootsStopForgetNote).toMatch(/not added again/);
    expect(pt.rootsStopForgetNote).toMatch(/arquivos continuam na pasta/);
    expect(pt.rootsStopForgetNote).toMatch(/favoritos/);
    // the button and the note say it is only the references, and the count is the references of the folder's items
    expect(en.rootsStopForget).toMatch(/imported by reference/);
    expect(pt.rootsStopForget).toMatch(/importados por referência/);
    expect(en.rootsStopForgetNote).toMatch(/\{\{count\}\} of the \{\{total\}\} items/);
    expect(en.rootsStopForgetNote).toMatch(/any other item .* stays in the library/);
    expect(pt.rootsStopForgetNote).toMatch(/\{\{count\}\} dos \{\{total\}\} itens/);
    expect(pt.rootsStopForgetNote).toMatch(/qualquer outro item .* continua na biblioteca/);
    expect(en.rootsStartConfirm).toMatch(/No file in the folder is changed or deleted/);
    expect(pt.rootsStartConfirm).toMatch(/Nenhum arquivo da pasta é alterado ou apagado/);
    expect(en.rootsUnwatchedNote).toMatch(/not added/);
    expect(pt.rootsUnwatchedNote).toMatch(/não são adicionados/);
  });
});

describe('the message of an upsert and the watch flag', () => {
  it('sends watch only when the draft carries it', () => {
    const base = { path: 'D:\\x', enabled: true, recursive: true, gameFrom: 'parentFolder' as const, stableSeconds: 5 };
    expect(upsertMessage(base).root).not.toHaveProperty('watch');
    expect(upsertMessage({ ...base, watch: true }).root).toHaveProperty('watch', true);
    expect(upsertMessage({ ...base, watch: false }).root).toHaveProperty('watch', false);
  });
});

describe('the texts', () => {
  const keys = (o: Record<string, string>) => Object.keys(o).filter((k) => k.startsWith('roots'));

  it('every text of the panel exists in english and in portuguese, with the same placeholders', () => {
    const base = (k: string) => k.replace(/_(one|other)$/, '');
    const en_ = new Set(keys(en).map(base));
    const pt_ = new Set(keys(pt).map(base));
    expect([...en_].filter((k) => !pt_.has(k))).toEqual([]);
    expect([...pt_].filter((k) => !en_.has(k))).toEqual([]);
    const placeholders = (s: string) => [...s.matchAll(/{{(\w+)}}/g)].map((m) => m[1]).sort().join(',');
    for (const k of keys(en)) expect(placeholders((pt as any)[k] ?? (pt as any)[k.replace('_one', '')] ?? ''), k).toBe(placeholders((en as any)[k]));
  });

  it('every rejection of the host has a text', () => {
    const codes = [
      'Empty', 'NotAbsolute', 'InvalidName', 'NotFound', 'NotADirectory', 'Link', 'TooBroad', 'OverlapsRecordings', 'OverlapsRoot', 'OverlapsReserved',
      'BadId', 'BadSettings', 'PathChanged', 'NotWatchable', 'Unreadable', 'TooManyRoots', 'SettingsFailed', 'UnknownRoot', 'BadRequest', 'TooLarge', 'PathTooLong', 'Unexpected', 'NoAnswer',
    ];
    for (const c of ['NotReady', 'StillWatched', 'NotFound', 'JournalFailed']) {
      expect((en as any)[`rootsForget${c}`], c).toBeTruthy();
      expect((pt as any)[`rootsForget${c}`], c).toBeTruthy();
    }
    for (const c of codes) {
      expect((en as any)[`rootsRejection${c}`], c).toBeTruthy();
      expect((pt as any)[`rootsRejection${c}`], c).toBeTruthy();
    }
    for (const c of ['UnknownRoot', 'NothingToScan', 'NotRunning', 'BadRequest', 'TooLarge', 'Unexpected', 'NoAnswer']) {
      expect((en as any)[`rootsScanRefused${c}`], c).toBeTruthy();
      expect((pt as any)[`rootsScanRefused${c}`], c).toBeTruthy();
    }
    for (const s of ['online', 'offline', 'disabled', 'scanning', 'rejected', 'unwatched']) expect((en as any)[`rootsState_${s}`], s).toBeTruthy();
  });
});

import { cleanup } from '@testing-library/react';
