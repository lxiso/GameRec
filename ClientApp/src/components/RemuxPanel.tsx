import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Remux, remuxErrorKey } from '../helpers/libraryRemux';

interface Props {
  remux: Remux;
  // the file name of each video that is missing, by id
  names: Record<string, string>;
}

// What the host offers for a video that is missing: the file that looks like its remux. It is only an offer. The video is
// not changed until the user confirms in the second step, which says what will and will not happen
export const RemuxPanel: React.FC<Props> = ({ remux, names }) => {
  const { t } = useTranslation();
  const [confirming, setConfirming] = useState<string | null>(null);
  const busy = remux.accepting !== null;
  const ids = Object.keys(remux.suggestions);
  const outcome = remux.outcome;

  if (ids.length === 0 && !outcome) return null;
  return (
    <div className='flex flex-col gap-2 py-1' data-testid='remux-panel'>
      {outcome && (
        <div role={outcome.ok ? 'status' : 'alert'} className={'text-sm flex items-center gap-2 ' + (outcome.ok ? '' : 'text-red-600')} data-testid='remux-outcome'>
          <span>{outcome.ok ? t('libraryRemuxDone') : t(remuxErrorKey(outcome.code))}</span>
          <button type='button' className='underline' onClick={() => remux.dismissOutcome()}>
            {t('libraryRelinkDismiss')}
          </button>
        </div>
      )}
      {ids.map((id) => {
        const s = remux.suggestions[id];
        const c = s.candidate;
        const asking = confirming === id;
        return (
          <div key={id} className='text-sm border border-gray-500 rounded p-2 flex flex-col gap-1' data-testid={`remux-${id}`}>
            <span>{t('libraryRemuxOffer', { original: names[id] ?? '', file: c.fileName })}</span>
            <span className='text-xs'>{t('libraryRemuxLengths', { original: c.originalDurationSec.toFixed(1), file: c.durationSec.toFixed(1) })}</span>
            {!s.ok && (
              <span role='note' className='text-xs text-red-600'>
                {t(remuxErrorKey(s.code))}
              </span>
            )}
            {s.ok && asking && (
              <span role='note' className='text-xs' data-testid='remux-explain'>
                {t(c.newMediaId ? 'libraryRemuxConfirmMerge' : 'libraryRemuxConfirm', { file: c.fileName })}
              </span>
            )}
            <div className='flex gap-2'>
              {s.ok && !asking && (
                <button type='button' className='px-2 py-1 rounded bg-blue-600 text-white' disabled={busy} onClick={() => setConfirming(id)}>
                  {t('libraryRemuxUse')}
                </button>
              )}
              {s.ok && asking && (
                <button
                  type='button'
                  className='px-2 py-1 rounded bg-blue-600 text-white'
                  disabled={busy}
                  onClick={() => {
                    setConfirming(null);
                    remux.accept(id);
                  }}
                >
                  {t('libraryRemuxConfirmButton')}
                </button>
              )}
              {asking && (
                <button type='button' className='px-2 py-1 rounded border border-gray-500' disabled={busy} onClick={() => setConfirming(null)}>
                  {t('libraryRelinkCancel')}
                </button>
              )}
              {!asking && (
                <button type='button' className='px-2 py-1 rounded border border-gray-500' disabled={busy} onClick={() => remux.dismiss(id)}>
                  {t('libraryRemuxIgnore')}
                </button>
              )}
            </div>
          </div>
        );
      })}
    </div>
  );
};
