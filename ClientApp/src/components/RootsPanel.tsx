import React, { useEffect, useRef, useState } from 'react';
import type { i18n as I18n, TFunction } from 'i18next';
import { useTranslation } from 'react-i18next';
import { useCapabilities } from '../helpers/capabilities';
import {
  EMPTY_DRAFT,
  GameFrom,
  MAX_STABLE_SECONDS,
  MIN_STABLE_SECONDS,
  Outcome,
  RootDraft,
  WatchedRoot,
  draftOf,
  draftProblem,
  useWatchedRoots,
} from '../helpers/libraryRoots';

// the id that ties a label to its field (this React has no useId)
let formCount = 0;

// the name a folder goes by in the list: the label the user gave it, or the last part of the path
export function rootName(root: { label?: string | null; path?: string | null; id: string }): string {
  if (root.label) return root.label;
  const parts = (root.path ?? '').split(/[\\/]+/).filter(Boolean);
  return parts.length > 0 ? parts[parts.length - 1] : root.id;
}

// a code of the host that has no text of its own is still said, with its code, in the language of the page
export function codeText(t: TFunction, i18n: I18n, prefix: string, code: string): string {
  const key = `${prefix}${code}`;
  return i18n.exists(key) ? t(key) : t('rootsErrorUnknown', { code });
}

const FIELD = 'px-2 py-1 rounded border border-gray-400 bg-transparent';

// add a folder or change one. The folder of an existing entry is not edited: the host keeps the items of a folder by its place,
// so another folder is another entry (stop monitoring this one, add the new one)
export const RootForm: React.FC<{
  initial: RootDraft;
  editing: boolean;
  busy: boolean;
  canPick: boolean;
  picking: boolean;
  pickedPath?: { path: string; n: number } | null;
  onPick: () => void;
  onSave: (draft: RootDraft) => void;
  onCancel: () => void;
}> = ({ initial, editing, busy, canPick, picking, pickedPath, onPick, onSave, onCancel }) => {
  const { t } = useTranslation();
  const [uid] = useState(() => `root-form-${++formCount}`);
  const [draft, setDraft] = useState<RootDraft>(initial);
  const [tried, setTried] = useState(false);
  const patch = (change: Partial<RootDraft>) => setDraft((d) => ({ ...d, ...change }));

  // the folder the dialog chose goes to the field. Only one chosen while this form is open: an old choice is not put back
  const seen = useRef(pickedPath?.n);
  useEffect(() => {
    if (!editing && pickedPath && pickedPath.n !== seen.current) {
      seen.current = pickedPath.n;
      setDraft((d) => ({ ...d, path: pickedPath.path }));
    }
  }, [editing, pickedPath]);

  const problem = draftProblem(draft);
  const show = tried ? problem : null;

  return (
    <form
      noValidate
      className='flex flex-col gap-2 border rounded p-3'
      aria-label={editing ? t('rootsEditTitle') : t('rootsAddTitle')}
      onSubmit={(e) => {
        e.preventDefault();
        setTried(true);
        if (!problem && !busy) onSave(draft);
      }}
    >
      <span className='font-semibold'>{editing ? t('rootsEditTitle') : t('rootsAddTitle')}</span>
      <div className='flex flex-col'>
        <label htmlFor={`${uid}-path`} className='text-gray-700 dark:text-gray-400'>
          {t('rootsFieldPath')}
        </label>
        <div className='flex flex-row gap-2'>
          <input
            id={`${uid}-path`}
            type='text'
            className={`${FIELD} flex-1`}
            value={draft.path}
            readOnly={editing}
            placeholder={t('rootsPathPlaceholder')}
            aria-invalid={show === 'path'}
            aria-describedby={`${uid}-path-hint`}
            onChange={(e) => patch({ path: e.target.value })}
          />
          {canPick && !editing && (
            <button type='button' className='underline' disabled={picking || busy} onClick={onPick}>
              {picking ? t('rootsPicking') : t('rootsChoose')}
            </button>
          )}
        </div>
        <span id={`${uid}-path-hint`} className='text-sm font-normal'>
          {editing ? t('rootsPathFixedHint') : canPick ? t('rootsPathHint') : t('rootsPathTypedHint')}
        </span>
        {show === 'path' && (
          <span role='alert' className='text-sm text-red-600'>
            {t('rootsProblemPath')}
          </span>
        )}
      </div>
      <div className='flex flex-col'>
        <label htmlFor={`${uid}-label`} className='text-gray-700 dark:text-gray-400'>
          {t('rootsFieldLabel')}
        </label>
        <input id={`${uid}-label`} type='text' maxLength={60} className={FIELD} value={draft.label ?? ''} onChange={(e) => patch({ label: e.target.value })} />
      </div>
      <label className='inline-flex items-center'>
        <input type='checkbox' className='form-checkbox h-4 w-4' checked={draft.recursive} onChange={(e) => patch({ recursive: e.target.checked })} />
        <span className='ml-2 text-gray-700 dark:text-gray-400'>{t('rootsFieldRecursive')}</span>
      </label>
      <div className='flex flex-col'>
        <label htmlFor={`${uid}-game`} className='text-gray-700 dark:text-gray-400'>
          {t('rootsFieldGame')}
        </label>
        <select id={`${uid}-game`} className={FIELD} value={draft.gameFrom} onChange={(e) => patch({ gameFrom: e.target.value as GameFrom })}>
          <option value='parentFolder'>{t('rootsGameParentFolder')}</option>
          <option value='fixed'>{t('rootsGameFixed')}</option>
          <option value='unassigned'>{t('rootsGameUnassigned')}</option>
        </select>
      </div>
      {draft.gameFrom === 'fixed' && (
        <div className='flex flex-col'>
          <label htmlFor={`${uid}-fixed`} className='text-gray-700 dark:text-gray-400'>
            {t('rootsFieldFixedGame')}
          </label>
          <input
            id={`${uid}-fixed`}
            type='text'
            maxLength={200}
            className={FIELD}
            value={draft.fixedGame ?? ''}
            aria-invalid={show === 'fixedGame'}
            onChange={(e) => patch({ fixedGame: e.target.value })}
          />
          {show === 'fixedGame' && (
            <span role='alert' className='text-sm text-red-600'>
              {t('rootsProblemFixedGame')}
            </span>
          )}
        </div>
      )}
      <div className='flex flex-col'>
        <label htmlFor={`${uid}-stable`} className='text-gray-700 dark:text-gray-400'>
          {t('rootsFieldStable')}
        </label>
        <input
          id={`${uid}-stable`}
          type='number'
          min={MIN_STABLE_SECONDS}
          max={MAX_STABLE_SECONDS}
          className={`${FIELD} w-28`}
          value={Number.isNaN(draft.stableSeconds) ? '' : draft.stableSeconds}
          aria-invalid={show === 'stable'}
          aria-describedby={`${uid}-stable-hint`}
          onChange={(e) => patch({ stableSeconds: e.target.value === '' ? NaN : Number(e.target.value) })}
        />
        <span id={`${uid}-stable-hint`} className='text-sm font-normal'>
          {t('rootsStableHint', { min: MIN_STABLE_SECONDS, max: MAX_STABLE_SECONDS })}
        </span>
        {show === 'stable' && (
          <span role='alert' className='text-sm text-red-600'>
            {t('rootsProblemStable', { min: MIN_STABLE_SECONDS, max: MAX_STABLE_SECONDS })}
          </span>
        )}
      </div>
      <label className='inline-flex items-center'>
        <input type='checkbox' className='form-checkbox h-4 w-4' checked={draft.enabled} onChange={(e) => patch({ enabled: e.target.checked })} />
        <span className='ml-2 text-gray-700 dark:text-gray-400'>{t('rootsFieldEnabled')}</span>
      </label>
      <div className='flex flex-row gap-4'>
        <button type='submit' className='underline' disabled={busy}>
          {t('rootsSave')}
        </button>
        <button type='button' className='underline' onClick={onCancel}>
          {t('rootsCancel')}
        </button>
      </div>
    </form>
  );
};

function whenText(iso?: string | null): string | null {
  if (!iso) return null;
  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? null : date.toLocaleString();
}

const RootRow: React.FC<{
  root: WatchedRoot;
  busy: boolean;
  onEdit: () => void;
  onTogglePause: () => void;
  onRescan: () => void;
  onStart: () => void;
  onStop: (forgetItems: boolean) => void;
}> = ({ root, busy, onEdit, onTogglePause, onRescan, onStart, onStop }) => {
  const { t, i18n } = useTranslation();
  const [confirming, setConfirming] = useState(false);
  const [starting, setStarting] = useState(false);
  // kept in the list without being monitored: nothing is added from it
  const unwatched = root.kind === 'unwatched';
  const name = rootName(root);
  const last = whenText(root.lastScanUtc);
  const rejected = root.state === 'rejected';
  // a folder that is not there: the same scan request, said as what the user wants to do (see if it is back)
  const offline = root.state === 'offline';
  const canAct = !busy && !!root.path;
  // a kept folder is only looked at when it holds videos
  const canRescan = unwatched ? root.items > 0 : root.enabled;
  // "stop and forget" takes out only the videos imported by reference; the other items of the folder stay in the library
  const references = root.references ?? 0;

  return (
    <li className='border rounded p-2 flex flex-col gap-1' aria-label={name}>
      <div className='flex flex-row flex-wrap gap-2 items-baseline'>
        <span className='font-semibold'>{name}</span>
        <span role='status' className='text-sm' data-testid={`root-state-${root.id}`}>
          {codeText(t, i18n, 'rootsState_', root.state)}
        </span>
      </div>
      {unwatched && <span className='text-sm'>{t('rootsUnwatchedNote')}</span>}
      {root.path && <span className='text-sm break-all text-gray-700 dark:text-gray-400'>{root.path}</span>}
      {rejected && (
        <span role='alert' className='text-sm text-red-600'>
          {codeText(t, i18n, 'rootsRejection', root.rejection ?? 'Unknown')}
          {root.detail ? ` (${root.detail})` : ''}
        </span>
      )}
      {!rejected && (
        <span className='text-sm'>
          {t('rootsCounts', { items: root.items })}
          {last ? ` · ${t('rootsLastScan', { when: last })}` : ` · ${t('rootsNeverScanned')}`}
          {root.scanQueued ? ` · ${t('rootsScanQueued')}` : ''}
        </span>
      )}
      {!rejected && root.lastScanComplete === false && last && <span className='text-sm'>{t('rootsScanIncomplete')}</span>}
      {!unwatched && root.state === 'online' && root.watcher === 'unavailable' && <span className='text-sm'>{t('rootsWatcherUnavailable')}</span>}
      {root.lastError && (
        <span role='alert' className='text-sm text-red-600'>
          {t('rootsLastError', { error: root.lastError })}
        </span>
      )}
      <div className='flex flex-row flex-wrap gap-4'>
        {unwatched ? (
          !starting && (
            <button type='button' className='underline' disabled={!canAct || rejected} aria-label={t('rootsStartAria', { name })} onClick={() => setStarting(true)}>
              {t('rootsStart')}
            </button>
          )
        ) : (
          <>
            <button type='button' className='underline' disabled={!canAct} aria-label={t('rootsEditAria', { name })} onClick={onEdit}>
              {t('rootsEdit')}
            </button>
            <button type='button' className='underline' disabled={!canAct} aria-label={t(root.enabled ? 'rootsPauseAria' : 'rootsResumeAria', { name })} onClick={onTogglePause}>
              {root.enabled ? t('rootsPause') : t('rootsResume')}
            </button>
          </>
        )}
        <button
          type='button'
          className='underline'
          disabled={busy || !canRescan || rejected || !!root.scanQueued}
          aria-label={t(offline ? 'rootsRetryAria' : 'rootsRescanAria', { name })}
          onClick={onRescan}
        >
          {t(offline ? 'rootsRetry' : 'rootsRescan')}
        </button>
        {!confirming && (
          <button type='button' className='underline' disabled={busy} aria-label={t('rootsStopAria', { name })} onClick={() => setConfirming(true)}>
            {t(unwatched ? 'rootsRemoveFromList' : 'rootsStop')}
          </button>
        )}
      </div>
      {starting && (
        <div role='alertdialog' aria-label={t('rootsStartTitle', { name })} className='flex flex-col gap-1 border border-yellow-600 rounded p-2'>
          <span>{t('rootsStartConfirm', { name })}</span>
          <div className='flex flex-row gap-4'>
            <button
              type='button'
              className='underline'
              disabled={busy}
              onClick={() => {
                setStarting(false);
                onStart();
              }}
            >
              {t('rootsStartYes')}
            </button>
            <button type='button' className='underline' onClick={() => setStarting(false)}>
              {t('rootsStartNo')}
            </button>
          </div>
        </div>
      )}
      {confirming && (
        <div role='alertdialog' aria-label={t('rootsStopTitle', { name })} className='flex flex-col gap-1 border border-yellow-600 rounded p-2'>
          <span>{t(unwatched ? 'rootsRemoveConfirm' : 'rootsStopConfirm', { name })}</span>
          <div className='flex flex-row flex-wrap gap-4'>
            <button
              type='button'
              className='underline'
              disabled={busy}
              onClick={() => {
                setConfirming(false);
                onStop(false);
              }}
            >
              {t(unwatched ? 'rootsRemoveYes' : 'rootsStopYes')}
            </button>
            {references > 0 && (
              <button
                type='button'
                className='underline'
                disabled={busy}
                aria-describedby={`root-forget-${root.id}`}
                onClick={() => {
                  setConfirming(false);
                  onStop(true);
                }}
              >
                {t('rootsStopForget', { count: references })}
              </button>
            )}
            <button type='button' className='underline' onClick={() => setConfirming(false)}>
              {t(unwatched ? 'rootsRemoveNo' : 'rootsStopNo')}
            </button>
          </div>
          {references > 0 && (
            <span id={`root-forget-${root.id}`} className='text-sm'>
              {t('rootsStopForgetNote', { count: references, total: root.items })}
            </span>
          )}
        </div>
      )}
    </li>
  );
};

export function outcomeText(t: TFunction, i18n: I18n, o: Outcome): string {
  if (o.ok) {
    if (o.op === 'upsert') return t(o.offline ? 'rootsSavedOffline' : 'rootsSaved');
    if (o.op === 'remove') {
      // the user asked for the videos to leave the library as well: say what was done, and what was not
      if (o.forgetCode) return `${t('rootsStopped')} ${codeText(t, i18n, 'rootsForget', o.forgetCode)}`;
      if (typeof o.forgotten === 'number') {
        const partial = (o.forgetFailed ?? 0) > 0 ? ` ${t('rootsForgetFailed', { count: o.forgetFailed ?? 0 })}` : '';
        const kept = (o.forgetKept ?? 0) > 0 ? ` ${t('rootsForgetKept', { count: o.forgetKept ?? 0 })}` : '';
        return `${t('rootsStoppedForgot', { count: o.forgotten })}${kept}${partial}`;
      }
      return t('rootsStopped');
    }
    return t('rootsRescanQueued');
  }
  const base = o.op === 'rescan' ? codeText(t, i18n, 'rootsScanRefused', o.code ?? 'Unknown') : codeText(t, i18n, 'rootsRejection', o.code ?? 'Unknown');
  return o.detail && o.op === 'upsert' ? `${base} (${o.detail})` : base;
}

// Settings -> Storage: the folders the app watches for videos made by other recorders. They are only read: what is found is
// added to the library where it is (nothing is copied or moved), and no file of the folder is ever changed or deleted
export const RootsPanel: React.FC = () => {
  const { t, i18n } = useTranslation();
  const roots = useWatchedRoots();
  const capabilities = useCapabilities('global');
  // 'new' (the form for a folder), an id (the form of that folder) or nothing
  const [form, setForm] = useState<string | null>(null);
  const { state, outcome, busy } = roots;
  const canPick = capabilities?.library?.folderPicker === true;

  // a form that is saved closes when the host says so; a refused one stays open with what the user typed. A save made
  // elsewhere (pausing another folder) does not close a form being filled in
  const saving = useRef(false);
  const save = (draft: RootDraft) => {
    saving.current = roots.upsert(draft);
  };
  useEffect(() => {
    if (!outcome || outcome.op !== 'upsert' || !saving.current) return;
    saving.current = false;
    if (outcome.ok) setForm(null);
  }, [outcome]);

  // the folders of the settings: the ones that are monitored and the ones that are kept without being monitored
  const listed = (state?.roots ?? []).filter((r) => r.kind === 'watched' || r.kind === 'unwatched');
  const watched = listed.filter((r) => r.kind === 'watched');
  const editing = form && form !== 'new' ? watched.find((r) => r.id === form) : undefined;
  // the folder being edited went away (removed elsewhere): the form goes with it
  useEffect(() => {
    if (form && form !== 'new' && state && !editing) setForm(null);
  }, [form, state, editing]);

  const running = state?.functional === true;
  const when = state ? (running ? null : state.running ? 'rootsNotWorking' : 'rootsNotStarted') : 'rootsLoading';

  return (
    <section className='flex flex-col gap-2 pb-7' aria-labelledby='roots-title'>
      <h1 id='roots-title' className='font-semibold text-2xl'>
        {t('rootsTitle')}
      </h1>
      <span className='font-normal text-sm'>{t('rootsIntro')}</span>
      <span className='font-normal text-sm'>{t('rootsNoDragNote')}</span>
      {when && (
        <span role='status' className='text-sm'>
          {t(when)}
        </span>
      )}
      {state && running && (
        <span role='status' className='text-sm'>
          {state.paused ? t('rootsPausedRecording') : t('rootsInterval', { minutes: state.intervalMinutes })}
          {state.waiting > 0 ? ` · ${t('rootsWaiting', { count: state.waiting })}` : ''}
        </span>
      )}
      {(roots.arrived.imported > 0 || roots.arrived.relinked > 0) && (
        <div role='status' className='flex flex-row gap-3 items-center border rounded p-2 text-sm'>
          <span>
            {roots.arrived.imported > 0 && t('rootsArrivedImported', { count: roots.arrived.imported })}
            {roots.arrived.imported > 0 && roots.arrived.relinked > 0 ? ' ' : ''}
            {roots.arrived.relinked > 0 && t('rootsArrivedRelinked', { count: roots.arrived.relinked })}
          </span>
          <button type='button' className='underline' onClick={roots.dismissArrived}>
            {t('libraryDismiss')}
          </button>
        </div>
      )}
      {outcome && (
        <div role={outcome.ok ? 'status' : 'alert'} className={`flex flex-row gap-3 items-center text-sm ${outcome.ok ? '' : 'text-red-600'}`}>
          <span>{outcomeText(t, i18n, outcome)}</span>
          <button type='button' className='underline' onClick={roots.dismissOutcome}>
            {t('libraryDismiss')}
          </button>
        </div>
      )}
      {roots.pickNotice && (
        <span role='alert' className='text-sm text-red-600'>
          {codeText(t, i18n, 'rootsPick', roots.pickNotice)}
        </span>
      )}
      {state && listed.length === 0 && form !== 'new' && <span className='text-sm'>{t('rootsEmpty')}</span>}
      <ul className='flex flex-col gap-2' aria-label={t('rootsListLabel')}>
        {listed.map((root) =>
          form === root.id ? (
            <li key={root.id}>
              <RootForm
                initial={draftOf(root)}
                editing
                busy={busy !== null}
                canPick={false}
                picking={false}
                onPick={() => {}}
                onSave={save}
                onCancel={() => setForm(null)}
              />
            </li>
          ) : (
            <RootRow
              key={root.id}
              root={root}
              busy={busy !== null}
              onEdit={() => setForm(root.id)}
              onTogglePause={() => roots.upsert({ ...draftOf(root), enabled: !root.enabled })}
              onRescan={() => roots.rescan(root.id)}
              onStart={() => roots.upsert({ ...draftOf(root), watch: true })}
              onStop={(forgetItems) => roots.remove(root.id, forgetItems)}
            />
          ),
        )}
      </ul>
      {state && state.referenceRootsTotal > 0 && <span className='text-sm'>{t('rootsReferenceNote', { count: state.referenceRootsTotal })}</span>}
      {form === 'new' ? (
        <RootForm
          initial={EMPTY_DRAFT}
          editing={false}
          busy={busy !== null}
          canPick={canPick}
          picking={roots.picking}
          pickedPath={roots.picked}
          onPick={roots.pickFolder}
          onSave={save}
          onCancel={() => setForm(null)}
        />
      ) : (
        <div className='flex flex-row gap-4'>
          <button type='button' className='underline' disabled={!state || listed.length >= 32} onClick={() => setForm('new')}>
            {t('rootsAdd')}
          </button>
          {watched.some((r) => r.enabled && r.state !== 'rejected') && (
            <button type='button' className='underline' disabled={busy !== null} onClick={() => roots.rescan()}>
              {t('rootsRescanAll')}
            </button>
          )}
        </div>
      )}
    </section>
  );
};

export default RootsPanel;
