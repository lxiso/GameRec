import { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { addEventListener, postMessage, removeEventListener } from '../helpers/messenger';
import { newRequestId } from '../helpers/libraryRelink';

// The applications recorded on a track of their own (Windows, Classes/Services/AudioApplicationService.cs). The host lists the
// ones that have a window open now; what is kept in the settings is what it sent, never something typed here.
//
//   AudioApplications {requestId} -> AudioApplications {requestId, ok, applications: [{name, title, windowClassNameId}]}

// the combined track and these many sources is what a recording has room for
export const MAX_AUDIO_SOURCES = 5;
export const APPLICATIONS_TIMEOUT_MS = 10_000;

interface Choice {
  name: string;
  title: string;
  windowClassNameId: string;
}

export function parseApplications(raw: unknown): Choice[] | null {
  if (!Array.isArray(raw)) return null;
  const ok = (v: unknown): v is string => typeof v === 'string' && v !== '';
  return raw.filter((a) => ok(a?.name) && ok(a?.title) && ok(a?.windowClassNameId)).map(({ name, title, windowClassNameId }) => ({ name, title, windowClassNameId }));
}

interface Props {
  settings: CaptureSettings;
  updateSettings: () => void;
}

export const AudioApplications: React.FC<Props> = ({ settings, updateSettings }) => {
  const { t } = useTranslation();
  const [choices, setChoices] = useState<Choice[] | null>(null);
  const [status, setStatus] = useState<'closed' | 'loading' | 'open' | 'failed'>('closed');
  const pending = useRef<{ requestId: string; timer: ReturnType<typeof setTimeout> } | null>(null);
  const chosen = settings.audioApplications ?? [];
  const sources = settings.outputDevices.length + settings.inputDevices.length + chosen.length;

  useEffect(() => {
    const handler = (event: Event) => {
      const data = (event as Webview2Event).data;
      if (data?.message !== 'AudioApplications' || !pending.current) return;
      let body: any;
      try {
        body = JSON.parse(data.data);
      } catch {
        return;
      }
      if (body?.requestId !== pending.current.requestId) return;
      clearTimeout(pending.current.timer);
      pending.current = null;
      const list = body.ok === true ? parseApplications(body.applications) : null;
      setChoices(list);
      setStatus(list ? 'open' : 'failed');
    };
    addEventListener('message', handler);
    return () => {
      removeEventListener('message', handler);
      if (pending.current) clearTimeout(pending.current.timer);
      pending.current = null;
    };
  }, []);

  const ask = () => {
    if (pending.current) clearTimeout(pending.current.timer);
    const requestId = newRequestId();
    const timer = setTimeout(() => {
      pending.current = null;
      setStatus('failed');
    }, APPLICATIONS_TIMEOUT_MS);
    pending.current = { requestId, timer };
    setStatus('loading');
    postMessage('AudioApplications', { requestId });
  };
  const add = (choice: Choice) => {
    settings.audioApplications = [...chosen, { name: choice.name, windowClassNameId: choice.windowClassNameId, applicationVolume: 100 }];
    updateSettings();
    setStatus('closed');
  };
  const remove = (name: string) => {
    settings.audioApplications = chosen.filter((a) => a.name !== name);
    updateSettings();
  };
  const setVolume = (name: string, volume: number) => {
    if (!isFinite(volume)) return;
    settings.audioApplications = chosen.map((a) => (a.name === name ? { ...a, applicationVolume: Math.min(200, Math.max(0, Math.round(volume))) } : a));
    updateSettings();
  };
  const free = (choices ?? []).filter((c) => !chosen.some((a) => a.name === c.name));
  const button = 'rounded border border-gray-500 px-2 py-1 hover:bg-gray-200 dark:hover:bg-gray-700 disabled:opacity-50';

  return (
    <div data-testid='audio-applications' className='flex flex-col items-start gap-2'>
      <div>{t('audioAppsTitle')}</div>
      <p className='text-sm text-gray-500'>{t('audioAppsNote')}</p>
      {chosen.map((a) => (
        <div key={a.name} data-testid={`audio-app-${a.name}`} className='flex items-center gap-2'>
          <span>{a.name}</span>
          <input
            type='number'
            min={0}
            max={200}
            className='w-20 rounded border px-1 dark:bg-gray-900'
            aria-label={t('audioAppsVolume', { name: a.name })}
            defaultValue={a.applicationVolume}
            onBlur={(e) => setVolume(a.name, parseInt(e.target.value))}
          />
          %
          <button type='button' className={button} aria-label={t('audioAppsRemoveNamed', { name: a.name })} onClick={() => remove(a.name)}>
            {t('audioAppsRemove')}
          </button>
        </div>
      ))}
      {sources > MAX_AUDIO_SOURCES && (
        <p role='status' data-testid='audio-apps-limit' className='text-sm text-yellow-700 dark:text-yellow-400'>
          {t('audioAppsLimit', { max: MAX_AUDIO_SOURCES })}
        </p>
      )}
      <button type='button' data-testid='audio-apps-add' className={button} disabled={status === 'loading'} onClick={ask}>
        {status === 'loading' ? t('audioAppsLoading') : status === 'open' ? t('audioAppsRefresh') : t('audioAppsAdd')}
      </button>
      {status === 'failed' && <p role='alert'>{t('audioAppsFailed')}</p>}
      {status === 'open' && free.length === 0 && <p role='status'>{t('audioAppsNone')}</p>}
      {status === 'open' && free.length > 0 && (
        <ul className='max-h-60 w-full max-w-xl overflow-y-auto rounded border'>
          {free.map((c) => (
            <li key={c.name}>
              <button type='button' data-testid={`audio-app-pick-${c.name}`} className='w-full truncate px-2 py-1 text-left hover:bg-gray-200 dark:hover:bg-gray-700' onClick={() => add(c)}>
                {c.name} <span className='text-gray-500'>{c.title}</span>
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
};

export default AudioApplications;
