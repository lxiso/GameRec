import React, { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Relink, errorKey } from '../helpers/libraryRelink';

// the sentence for what the host answered, in the language of the page
function useReason(relink: Relink): string | null {
  const { t } = useTranslation();
  const outcome = relink.outcome;
  if (!outcome || outcome.ok) return null;
  return t(errorKey(outcome.code));
}

interface DialogProps {
  relink: Relink;
}

// the field of the path of "Locate..." where the host has no dialog (Linux, until spike S5). The host checks the path again
// and says why it is turned down; the field stays open with what the user typed, to fix it
export const LocateDialog: React.FC<DialogProps> = ({ relink }) => {
  const { t } = useTranslation();
  const [path, setPath] = useState('');
  const input = useRef<HTMLInputElement>(null);
  const reason = useReason(relink);
  const busy = relink.busyId !== null;

  // a new video starts with an empty field
  useEffect(() => {
    setPath('');
  }, [relink.asking]);
  useEffect(() => {
    input.current?.focus();
  }, [relink.asking]);

  if (relink.asking === null) return null;

  return (
    <div className='fixed inset-0 flex items-center justify-center bg-black/60' style={{ zIndex: 9999 }}>
      <form
        role='dialog'
        aria-modal='true'
        aria-label={t('libraryRelinkTitle')}
        data-testid='locate-dialog'
        className='bg-panel text-ink border border-line rounded-lg p-6 shadow-xl w-11/12 max-w-lg flex flex-col gap-3'
        onSubmit={(e) => {
          e.preventDefault();
          relink.submit(path);
        }}
      >
        <h2 className='text-lg font-semibold'>{t('libraryRelinkTitle')}</h2>
        <p className='text-sm'>{t('libraryRelinkIntro')}</p>
        <label className='text-sm flex flex-col gap-1'>
          {t('libraryRelinkPathLabel')}
          <input
            ref={input}
            type='text'
            className='border border-line rounded px-2 py-1 text-ink'
            value={path}
            disabled={busy}
            spellCheck={false}
            autoComplete='off'
            onChange={(e) => setPath(e.target.value)}
          />
        </label>
        {busy && <p role='status' className='text-sm'>{t('libraryRelinkWorking')}</p>}
        {reason && (
          <p role='alert' className='text-sm text-danger'>
            {reason}
          </p>
        )}
        <div className='flex justify-end gap-2'>
          <button type='button' className='px-3 py-1 rounded border border-line' disabled={busy} onClick={() => relink.cancel()}>
            {t('libraryRelinkCancel')}
          </button>
          <button type='submit' className='px-3 py-1 rounded bg-accent text-on-accent' disabled={busy || path.trim() === ''}>
            {t('libraryRelinkSubmit')}
          </button>
        </div>
      </form>
    </div>
  );
};

// what came of the last "Locate..." when the field is not open (the dialog of the host): done, or why not
export const RelinkNotice: React.FC<DialogProps> = ({ relink }) => {
  const { t } = useTranslation();
  const reason = useReason(relink);
  const waiting = relink.asking === null && relink.busyId !== null && relink.outcome === null;
  if (relink.asking !== null) return null;
  if (waiting) {
    return (
      <div role='status' className='text-sm py-1' data-testid='relink-waiting'>
        {t('libraryRelinkWaiting')}
      </div>
    );
  }
  if (!relink.outcome) return null;
  const ok = relink.outcome.ok;
  return (
    <div role={ok ? 'status' : 'alert'} className={'text-sm py-1 flex items-center gap-2 ' + (ok ? '' : 'text-danger')} data-testid='relink-notice'>
      <span>{ok ? t('libraryRelinkDone') : reason}</span>
      <button type='button' className='underline' onClick={() => relink.dismiss()}>
        {t('libraryRelinkDismiss')}
      </button>
    </div>
  );
};
