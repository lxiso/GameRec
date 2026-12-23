import { useCallback, useEffect, useRef, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';

// what the host (Classes/Library/ImportCoordinator.cs, ImportModel.cs) says about the import. The host checks every path
// again at the commit: what is here is only what the user is shown and edits

export type RowStatus = 'ready' | 'duplicate' | 'rejected';
export type ImportMode = 'reference' | 'copy';

export interface PlanRow {
  path: string;
  fileName: string;
  status: RowStatus;
  rejection: string;
  detail?: string | null;
  duplicate: string;
  duplicateOfId?: string | null;
  duplicateOfPath?: string | null;
  sizeBytes: number;
  suggestedGame?: string | null;
  suggestedTitle?: string | null;
  capturedAtUtc: string;
  needsConfirmation: boolean;
}

export interface ImportPlan {
  planId: string;
  defaultMode: ImportMode;
  rows: PlanRow[];
  truncated: boolean;
  unreadFolders: string[];
  ready: number;
  duplicates: number;
  rejected: number;
}

export interface ImportProgress {
  done: number;
  total: number;
  current?: string | null;
  phase: 'checking' | 'waiting' | 'probing' | 'copying' | 'registering';
  paused: boolean;
  bytesCopied: number;
  bytesTotal: number;
}

export interface ReportItem {
  path: string;
  outcome: 'imported' | 'skippedDuplicate' | 'failed' | 'cancelled';
  code?: string | null;
  message?: string | null;
  mediaId?: string | null;
  mode: ImportMode;
  offerReference: boolean;
  warning?: string | null;
}

export interface ImportReport {
  imported: number;
  duplicates: number;
  failed: number;
  cancelled: number;
  items: ReportItem[];
  refused?: string | null;
}

export interface ImportDone {
  mode: ImportMode;
  cancelled: boolean;
  report: ImportReport;
}

// what the host says this machine can do. A drop of files is shown only where the host confirms that it receives the
// paths (spike S4); the typed path always works
export interface LibraryCapabilities {
  picker: boolean;
  pathField: boolean;
  dragPaths: boolean;
  watcher: boolean;
  // a dialog that chooses a folder to watch (Windows); elsewhere the folder is typed
  folderPicker?: boolean;
  // the host answers "Locate..." for a missing video (LibraryRelink, LibraryRelinkPick)
  relink?: boolean;
  // the host offers a missing video the file that looks like its remux, to be confirmed by the user (LibraryRemuxSuggest, LibraryRemuxAccept)
  remux?: boolean;
}

// the reserved name the host gives to a video of no game; the interface shows it translated and edits it as empty
export const NO_GAME = 'Sem jogo';

// what is shown for a game: the group of the videos without one has a fixed name in the library, said in the language of the page
export const gameLabel = (t: (key: string) => string, game: string) => (game === NO_GAME ? t('importNoGame') : game);

// ---------------------------------------------------------------- the rows the user edits

export interface EditRow {
  // the identity of the row inside its plan (its position there): the same path can be twice in a plan, and each is its own row
  rowId: string;
  path: string;
  fileName: string;
  status: RowStatus;
  rejection: string;
  duplicate: string;
  duplicateOfPath?: string | null;
  needsConfirmation: boolean;
  sizeBytes: number;
  // ready rows: taken out of the batch by the user
  include: boolean;
  // duplicate rows: the user said yes to importing it anyway
  confirmed: boolean;
  game: string;
  title: string;
  suggestedGame: string;
  // the date the host suggested, and the one the user typed ('YYYY-MM-DDTHH:mm', local time) when they changed it
  capturedAtUtc: string;
  capturedEdit: string | null;
}

export function toEditRows(plan: ImportPlan): EditRow[] {
  return plan.rows.map((r, index) => {
    const suggested = r.suggestedGame && r.suggestedGame !== NO_GAME ? r.suggestedGame : '';
    return {
      rowId: `r${index}`,
      path: r.path,
      fileName: r.fileName,
      status: r.status,
      rejection: r.rejection,
      duplicate: r.duplicate,
      duplicateOfPath: r.duplicateOfPath,
      needsConfirmation: r.needsConfirmation,
      sizeBytes: r.sizeBytes,
      include: true,
      confirmed: false,
      game: suggested,
      title: r.suggestedTitle ?? '',
      suggestedGame: suggested,
      capturedAtUtc: r.capturedAtUtc,
      capturedEdit: null,
    };
  });
}

// the rows that go to the host. A ready row goes when it is included; a duplicate always goes (the report then says that it
// was left out, or imported when it was confirmed); a rejected one never goes
export function commitRows(rows: EditRow[]): EditRow[] {
  return rows.filter((r) => (r.status === 'ready' && r.include) || r.status === 'duplicate');
}

// what the user can actually import now: with nothing like that the button stays off
export function importableCount(rows: EditRow[]): number {
  return rows.filter((r) => (r.status === 'ready' && r.include) || (r.status === 'duplicate' && r.confirmed)).length;
}

// 'YYYY-MM-DDTHH:mm' in local time, for a datetime-local field
export function toLocalInput(utcIso: string): string {
  const d = new Date(utcIso);
  if (isNaN(d.getTime())) return '';
  const p = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}T${p(d.getHours())}:${p(d.getMinutes())}`;
}

// the date the host is told: the one the user typed, as UTC, and nothing at all when they did not change it (the host then
// keeps its own)
export function editedDate(row: EditRow): string | undefined {
  if (row.capturedEdit == null || row.capturedEdit === '') return undefined;
  const d = new Date(row.capturedEdit);
  return isNaN(d.getTime()) ? undefined : d.toISOString();
}

export function buildCommit(planId: string, mode: ImportMode, rows: EditRow[]) {
  return {
    planId,
    mode,
    rows: commitRows(rows).map((r) => ({
      path: r.path,
      game: r.game.trim(),
      title: r.title,
      capturedAtUtc: editedDate(r),
      // yes to a duplicate is said per row, by the user; a ready row has nothing to confirm
      importAnyway: r.status === 'duplicate' && r.confirmed,
    })),
  };
}

export type GameBulk = 'same' | 'parentFolder' | 'none';

// the bulk actions of the game: the same for every row, the name of the parent folder (what the host suggested), none
export function applyGame(rows: EditRow[], how: GameBulk, game = ''): EditRow[] {
  return rows.map((r) => {
    if (r.status === 'rejected') return r;
    if (how === 'same') return { ...r, game };
    if (how === 'parentFolder') return { ...r, game: r.suggestedGame };
    return { ...r, game: '' };
  });
}

// the rows a report says were not done and can be tried again: what failed and what was cancelled (a duplicate that was
// left out is not a failure)
// the rows a report item points at. The report keeps the order of the commit, so the n-th item of a path is the n-th row sent
// with that path: two rows of the same path are told apart by their place, not merged
// `rows` are the ones the last commit was made of
export function rowsOfReport(rows: EditRow[], report: ImportReport, only: (item: ReportItem) => boolean): EditRow[] {
  const sent = commitRows(rows);
  const seen = new Map<string, number>();
  const chosen: EditRow[] = [];
  for (const item of report.items) {
    const nth = seen.get(item.path) ?? 0;
    seen.set(item.path, nth + 1);
    if (!only(item)) continue;
    const row = sent.filter((r) => r.path === item.path)[nth];
    if (row) chosen.push(row);
  }
  return chosen;
}

export const retryable = (item: ReportItem) => item.outcome === 'failed' || item.outcome === 'cancelled';

export function retryPaths(report: ImportReport, only?: (item: ReportItem) => boolean): string[] {
  return report.items.filter((i) => (i.outcome === 'failed' || i.outcome === 'cancelled') && (only ? only(i) : true)).map((i) => i.path);
}

// the paths of what was dropped, from the text/uri-list the webview gives (only used where the host says it receives them)
export function pathsFromUriList(list: string): string[] {
  const paths: string[] = [];
  for (const line of list.split(/\r?\n/)) {
    const text = line.trim();
    if (text === '' || text.startsWith('#') || !/^file:\/\//i.test(text)) continue;
    let rest = text.slice('file://'.length);
    let host = '';
    const slash = rest.indexOf('/');
    if (slash > 0) {
      host = rest.slice(0, slash);
      rest = rest.slice(slash);
    }
    let decoded: string;
    try {
      decoded = decodeURIComponent(rest);
    } catch {
      continue;
    }
    if (/^\/[A-Za-z]:/.test(decoded)) decoded = decoded.slice(1);
    else if (host !== '' && host.toLowerCase() !== 'localhost') decoded = `//${host}${decoded}`;
    paths.push(decoded);
  }
  return paths;
}

// ---------------------------------------------------------------- the conversation with the host

export type Phase = 'idle' | 'previewing' | 'plan' | 'running' | 'done';

function parse<T>(event: Event, message: string): T | null {
  const data = (event as Webview2Event).data;
  if (data?.message !== message) return null;
  try {
    return JSON.parse(data.data) as T;
  } catch (e) {
    console.error('bad import message', e);
    return null;
  }
}

// the import as the dialog drives it: asks the host, keeps the plan, the progress and the report. One job at a time: the
// buttons are off while it runs, and the host refuses a second one anyway
export function useLibraryImport() {
  const [phase, setPhase] = useState<Phase>('idle');
  const [plan, setPlan] = useState<ImportPlan | null>(null);
  const [progress, setProgress] = useState<ImportProgress | null>(null);
  const [done, setDone] = useState<ImportDone | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [cancelling, setCancelling] = useState(false);
  const phaseRef = useRef<Phase>('idle');
  const planRef = useRef<ImportPlan | null>(null);

  const go = (next: Phase) => {
    phaseRef.current = next;
    setPhase(next);
  };

  useEffect(() => {
    const handler = (event: Event) => {
      // nothing was asked (the dialog was closed meanwhile): what comes is old
      if (phaseRef.current === 'idle') return;
      const made = parse<ImportPlan>(event, 'ImportPlan');
      if (made) {
        planRef.current = made;
        setPlan(made);
        setNotice(null);
        setDone(null);
        go('plan');
        return;
      }
      const moved = parse<ImportProgress>(event, 'ImportProgress');
      if (moved) {
        if (phaseRef.current === 'running') setProgress(moved);
        return;
      }
      const ended = parse<ImportDone>(event, 'ImportDone');
      if (ended) {
        setDone(ended);
        setProgress(null);
        setCancelling(false);
        go('done');
        return;
      }
      const said = parse<{ code: string; scope?: string | null }>(event, 'ImportNotice');
      if (said) {
        setNotice(said.code);
        if (said.scope === 'commit') {
          // the host turned the commit down: no job started and no ImportDone will come, so the user goes back to the rows. A
          // plan the host no longer knows is dropped (nothing can be committed on it)
          if (phaseRef.current === 'running') {
            setProgress(null);
            setCancelling(false);
            if (said.code === 'UnknownPlan') {
              planRef.current = null;
              setPlan(null);
            }
            go(planRef.current ? 'plan' : 'idle');
          }
        } else if (phaseRef.current === 'previewing') {
          // a preview that came to nothing leaves the user where they were. Any other notice, a late one included, says nothing
          // about a job in hand: it goes on
          go(planRef.current ? 'plan' : 'idle');
        }
      }
    };
    addEventListener('message', handler);
    return () => removeEventListener('message', handler);
  }, []);

  const pick = useCallback(() => {
    setNotice(null);
    go('previewing');
    postMessage('ImportPick');
  }, []);

  const preview = useCallback((paths: string[], includeSubfolders: boolean) => {
    setNotice(null);
    go('previewing');
    postMessage('ImportPreview', { paths, includeSubfolders });
  }, []);

  const commit = useCallback((planId: string, mode: ImportMode, rows: EditRow[]) => {
    // a second commit before the render (a double click) is ignored here: the host would turn it down with a scoped Busy, and that
    // answer would take the screen out of the job that is running
    if (phaseRef.current === 'running') return;
    setNotice(null);
    setDone(null);
    setCancelling(false);
    setProgress(null);
    go('running');
    postMessage('ImportCommit', buildCommit(planId, mode, rows));
  }, []);

  // while a job runs this stops it (the host answers ImportDone with what was done); otherwise it drops the plan
  const cancel = useCallback(() => {
    if (phaseRef.current === 'running') setCancelling(true);
    postMessage('ImportCancel');
  }, []);

  // back to the rows of the plan after a report (to try again)
  const backToPlan = useCallback(() => {
    setDone(null);
    go(planRef.current ? 'plan' : 'idle');
  }, []);

  // the dialog is closed: the plan is dropped in the host
  const close = useCallback(() => {
    if (phaseRef.current !== 'running') postMessage('ImportCancel');
    planRef.current = null;
    setPlan(null);
    setDone(null);
    setProgress(null);
    setNotice(null);
    go('idle');
  }, []);

  return { phase, plan, progress, done, notice, cancelling, pick, preview, commit, cancel, backToPlan, close };
}
