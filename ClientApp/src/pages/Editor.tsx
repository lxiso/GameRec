import React, { useCallback, useContext, useEffect, useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useHistory, useParams } from 'react-router-dom';
import { ModalContext } from '../Contexts';
import ExportStatus from '../components/ExportStatus';
import { LibraryItem, useLibraryQuery } from '../helpers/library';
import { isActive, startMontage, useExport } from '../helpers/libraryExport';
import {
  HEIGHTS, MAX_CLIPS, MIN_CLIP_SEC, MontageClip, addClips, clock, duplicateClip, lengthOf, makeClip, moveClip, removeClip, splitClip, trimClip,
} from '../helpers/montage';
import { MAX_FADE_SEC, MAX_TITLE_LENGTH, MAX_VOLUME, MontageTrack, TITLE_PLACES, previewIsPartial, setClip, setShape, titleIsOver } from '../helpers/montage';
import {
  createProject, editProject, mediaAddress, pickMusic, pictureAddress, redoProject, reloadProject, saveNow, undoProject, useMediaInfo, useMusic, useProject, useProjects,
} from '../helpers/montageSession';
import { AudioStream, trackName, useMediaStreams } from '../helpers/libraryStreams';
import { usePlayback } from '../helpers/montagePlayback';
import { useMusicPlayback } from '../helpers/montageMusic';
import { titleImage, useTitleCanvas } from '../helpers/montageTitle';
import { gameLabel } from '../helpers/libraryImport';

const BUTTON =
  'border border-gray-500 rounded-md px-3 py-1.5 text-sm font-medium whitespace-nowrap hover:bg-gray-900 hover:text-white disabled:opacity-40 disabled:pointer-events-none dark:border-gray-400 dark:text-gray-300';
const FIELD = 'px-2 py-1 rounded border border-gray-400 bg-transparent text-sm font-normal';

const KNOWN_CODES = ['invalid_music', 'too_long', 'too_many_clips', 'too_many_projects', 'unknown_project', 'unreadable', 'newer_version', 'write_failed', 'no_answer', 'revision_conflict'];
export const montageErrorKey = (code: string | null) => `editorError_${code && KNOWN_CODES.includes(code) ? code : 'other'}`;

const nameOf = (item: LibraryItem | undefined) => item?.title || item?.fileName || '';

// ---- the list of projects

export const EditorProjects: React.FC = () => {
  const { t } = useTranslation();
  const history = useHistory();
  const modal = useContext(ModalContext);
  const { rows, code, remove } = useProjects();
  const [failed, setFailed] = useState<string | null>(null);

  const create = () =>
    createProject(t('editorNewName', { date: new Date().toLocaleDateString() }), [], (id, why) => (id ? history.push(`/editor/${id}`) : setFailed(why)));

  const askRemove = (id: string, name: string) => {
    modal?.setData({ title: t('editorDelete'), context: t('editorDeleteAsk', { name }), icon: 'question', cancel: true });
    modal?.setConfirm(() => remove(id));
    modal?.setOpen(true);
  };

  return (
    <div className='flex flex-col h-full gap-4 text-base font-normal'>
      <div className='flex items-center justify-between'>
        <h1 className='text-2xl font-semibold'>{t('menuItemEditor')}</h1>
        <button type='button' className={BUTTON} onClick={create}>
          {t('editorNew')}
        </button>
      </div>
      {(failed || code) && <div role='alert'>{t(montageErrorKey(failed ?? code))}</div>}
      {rows?.length === 0 && !code && <p>{t('editorEmpty')}</p>}
      <ul className='flex flex-col gap-2 overflow-y-auto'>
        {rows?.map((row) => {
          const readable = row.state === 'ok' || row.state === 'recovered';
          const name = row.name || t('editorUnnamed');
          return (
            <li key={row.id} className='flex items-center gap-4 rounded-md border border-gray-500 px-4 py-3'>
              <button type='button' className='flex-1 text-left disabled:opacity-60' disabled={!readable} onClick={() => history.push(`/editor/${row.id}`)}>
                <div className='font-semibold'>{name}</div>
                <div className='text-sm'>
                  {readable
                    ? `${t('editorClipCount', { count: row.clips })} · ${clock(row.totalSec)}${row.updatedAt ? ` · ${new Date(row.updatedAt).toLocaleString()}` : ''}`
                    : t(row.state === 'newer' ? 'editorError_newer_version' : 'editorUnreadable')}
                </div>
              </button>
              <button type='button' className={BUTTON} onClick={() => askRemove(row.id, name)}>
                {t('editorDelete')}
              </button>
            </li>
          );
        })}
      </ul>
    </div>
  );
};

// ---- choosing videos of the library

const VideoPicker: React.FC<{ onPick: (item: LibraryItem) => void; onClose: () => void; refreshKey: unknown; full: boolean }> = ({ onPick, onClose, refreshKey, full }) => {
  const { t } = useTranslation();
  const [tab, setTab] = useState('Sessions');
  const [text, setText] = useState('');
  const query = useLibraryQuery({ tab, game: 'All Games', sortBy: 'Latest', text, favoritesOnly: false, month: null }, refreshKey, 60, { states: ['ok'], idPrefix: 'e' });
  return (
    <section aria-label={t('editorAdd')} className='flex w-72 flex-none flex-col gap-2 rounded-md border border-gray-500 p-3'>
      <div className='flex items-center gap-2'>
        {[['Sessions', 'menuItem01'], ['Clips', 'menuItem02']].map(([value, label]) => (
          <button key={value} type='button' aria-pressed={tab === value} className={`${BUTTON} ${tab === value ? 'bg-gray-900 text-white' : ''}`} onClick={() => setTab(value)}>
            {t(label)}
          </button>
        ))}
        <button type='button' className='ml-auto px-2 text-lg' aria-label={t('editorClose')} onClick={onClose}>
          ×
        </button>
      </div>
      <input aria-label={t('editorSearch')} placeholder={t('editorSearch')} className={FIELD} value={text} onChange={(e) => setText(e.target.value)} />
      <ul className='flex flex-1 flex-col gap-2 overflow-y-auto'>
        {query.items.map((item) => (
          <li key={item.id}>
            <button type='button' className='flex w-full items-center gap-2 text-left disabled:opacity-40' disabled={full || !((item.durationSec ?? 0) >= MIN_CLIP_SEC)} onClick={() => onPick(item)}>
              <img alt='' className='h-12 w-20 flex-none rounded bg-black object-cover' src={pictureAddress(item)} />
              <span className='min-w-0 text-xs'>
                <span className='block truncate font-semibold'>{nameOf(item)}</span>
                <span className='block truncate'>{`${gameLabel(t, item.game ?? '')} · ${clock(item.durationSec ?? 0)}`}</span>
              </span>
            </button>
          </li>
        ))}
        {!query.loading && query.items.length === 0 && <li className='text-sm'>{t('editorNoVideos')}</li>}
        {query.items.length < query.total && (
          <li>
            <button type='button' className={BUTTON} onClick={query.loadMore}>
              {t('editorMore')}
            </button>
          </li>
        )}
      </ul>
    </section>
  );
};

// ---- one end of the selected excerpt: a slider over the whole video, and the number for what the slider cannot reach

const Edge: React.FC<{ label: string; value: number; max: number; onChange: (value: number) => void }> = ({ label, value, max, onChange }) => {
  const [typed, setTyped] = useState<string | null>(null);
  const commit = () => {
    if (typed !== null && typed.trim() !== '' && isFinite(Number(typed))) onChange(Number(typed));
    setTyped(null);
  };
  return (
    <div className='flex items-center gap-3 text-sm'>
      <span className='w-14'>{label}</span>
      <input type='range' aria-label={label} className='flex-1' min={0} max={max} step={0.1} value={value} onChange={(e) => onChange(Number(e.target.value))} />
      <input
        type='number'
        aria-label={`${label} (s)`}
        className={`${FIELD} w-24`}
        min={0}
        max={max}
        step={0.1}
        value={typed ?? value.toFixed(2)}
        onChange={(e) => setTyped(e.target.value)}
        onBlur={commit}
        onKeyDown={(e) => e.key === 'Enter' && commit()}
      />
      <span className='w-16 text-right tabular-nums'>{clock(value, true)}</span>
    </div>
  );
};

const Slider: React.FC<{ label: string; value: number; max: number; step: number; text: string; disabled?: boolean; onChange: (value: number) => void }> = ({ label, value, max, step, text, disabled, onChange }) => (
  <label className='flex items-center gap-3 text-sm'>
    <span className='w-40 truncate' title={label}>{label}</span>
    <input type='range' aria-label={label} className='w-40' min={0} max={max} step={step} value={value} disabled={disabled} onChange={(e) => onChange(Number(e.target.value))} />
    <span className='w-12 text-right tabular-nums'>{text}</span>
  </label>
);
const percent = (volume: number) => `${Math.round(volume * 100)}%`;

// ---- what is heard of the selected excerpt: the first stream of the video, or each of the others at its own volume

// known: what was already asked, by media. The host opens the file to answer, and the preview goes back and forth between excerpts.
// recorded: the application made the video
const ClipSound: React.FC<{ clip: MontageClip; recorded: boolean; known: Map<string, AudioStream[]>; onChange: (tracks: MontageTrack[], tag: string | null) => void }> = ({ clip, recorded, known, onChange }) => {
  const { t } = useTranslation();
  const asked = useMediaStreams(known.has(clip.mediaId) ? undefined : clip.mediaId);
  if (asked.status === 'ready') known.set(clip.mediaId, asked.streams);
  const streams = known.get(clip.mediaId) ?? [];
  // a recording has all of its sounds together in the first stream, and then each one alone, whether or not it says so
  const mixed = streams[0]?.kind === 'combined' || (recorded && streams.length > 1 && !streams[0].kind);
  const others = mixed ? streams.slice(1) : streams;
  const alone = others.length > 1 ? others : [];
  const separate = alone.length > 0 && !!clip.tracks && (clip.tracks.length !== 1 || clip.tracks[0].index !== 0);
  const volumeOf = (index: number) => clip.tracks?.find((x) => x.index === index)?.volume ?? (clip.tracks ? 0 : index === 0 ? 1 : 0);
  return (
    <div className='flex flex-col gap-1'>
      {alone.length > 0 && (
        <div className='flex gap-2'>
          {[false, true].map((each) => (
            <button key={String(each)} type='button' aria-pressed={separate === each} className={`${BUTTON} ${separate === each ? 'bg-gray-900 text-white' : ''}`}
              onClick={() => separate !== each && onChange(each ? alone.map((s) => ({ index: s.index, volume: 1 })) : [{ index: 0, volume: 1 }], null)}>
              {t(each ? 'editorSeparate' : 'editorTogether')}
            </button>
          ))}
        </div>
      )}
      {separate
        ? alone.map((s) => (
            <Slider key={s.index} label={trackName(s, t)} value={volumeOf(s.index)} max={MAX_VOLUME} step={0.05} text={percent(volumeOf(s.index))}
              onChange={(volume) => onChange(alone.map((x) => ({ index: x.index, volume: x.index === s.index ? volume : volumeOf(x.index) })), `track:${clip.key}:${s.index}`)} />
          ))
        : <Slider label={t('editorSound')} value={volumeOf(0)} max={MAX_VOLUME} step={0.05} text={percent(volumeOf(0))} onChange={(volume) => onChange([{ index: 0, volume }], `track:${clip.key}:0`)} />}
      {previewIsPartial(clip) && <p className='text-xs'>{t('editorSoundPartial')}</p>}
    </div>
  );
};

// ---- the editor of one project

export const Editor: React.FC<{ revision?: number }> = ({ revision = 0 }) => {
  const { t } = useTranslation();
  const { id } = useParams<{ id: string }>();
  const history = useHistory();
  const project = useProject(id);
  const doc = project?.history?.present;
  const clips = useMemo(() => doc?.clips ?? [], [doc?.clips]);
  const media = useMediaInfo(clips.map((c) => c.mediaId), revision);
  const exporting = useExport(id);
  const [picking, setPicking] = useState(false);
  const [wantExport, setWantExport] = useState(false);
  const [dragged, setDragged] = useState<string | null>(null);
  const [name, setName] = useState<string | null>(null);
  const [known] = useState(() => new Map<string, AudioStream[]>());
  const [musicCode, setMusicCode] = useState<string | null>(null);
  const music = useMusic(doc?.music?.id);

  const there = useCallback((clip: MontageClip) => media?.get(clip.mediaId)?.state === 'ok', [media]);
  const addressOf = useCallback(
    (clip: MontageClip) => {
      const item = media?.get(clip.mediaId);
      return item?.state === 'ok' ? mediaAddress(item) : null;
    },
    [media],
  );
  const preview = usePlayback(clips, addressOf);
  useMusicPlayback(music?.url ?? null, doc?.music?.volume ?? 1, preview);
  const title = doc?.title ?? null;
  const titleCanvas = useTitleCanvas(title, doc?.height ?? 1080, doc?.vertical ?? false);
  const selected = clips[preview.index];
  const durationOf = (clip: MontageClip) => media?.get(clip.mediaId)?.durationSec ?? 0;
  const missing = media ? clips.filter((c) => !there(c)).length : 0;
  const locked = project?.save === 'conflict';

  const edit = (change: (clips: MontageClip[]) => MontageClip[], tag?: string) => editProject(id, (d) => ({ clips: change(d.clips) }), tag);

  const trim = (edge: 'start' | 'end', value: number) => {
    if (!selected) return;
    const next = trimClip(clips, selected.key, edge, value, durationOf(selected)).find((c) => c.key === selected.key)!;
    edit((list) => trimClip(list, selected.key, edge, value, durationOf(selected)), `trim:${selected.key}:${edge}`);
    // the picture follows the end that is being moved
    preview.stop();
    setPendingShow({ key: selected.key, at: next[edge] });
  };
  // shown once the list has the new times
  const [pendingShow, setPendingShow] = useState<{ key: string; at: number } | null>(null);
  useEffect(() => {
    if (!pendingShow) return;
    preview.show(pendingShow.key, pendingShow.at);
    setPendingShow(null);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [pendingShow]);

  const add = (item: LibraryItem) => {
    const clip = makeClip(item.id, item.durationSec ?? 0, doc?.vertical);
    if (clip) edit((list) => addClips(list, [clip]));
  };

  // the host exports what it has kept: what is not saved yet is saved first
  useEffect(() => {
    if (!wantExport || !project) return;
    if (project.save === 'saved') {
      setWantExport(false);
      const now = project.history!.present;
      startMontage(id, project.revision, now.title && titleImage(now.title, now.height, now.vertical));
    } else if (project.save === 'failed' || project.save === 'conflict') setWantExport(false);
  }, [wantExport, project, id]);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      const target = e.target as HTMLElement | null;
      if (target?.closest?.('input:not([type=range]), textarea, select')) return;
      const command = e.ctrlKey || e.metaKey;
      const key = e.key.toLowerCase();
      if (command && key === 'z' && !e.shiftKey) undoProject(id);
      else if (command && (key === 'y' || (key === 'z' && e.shiftKey))) redoProject(id);
      else if (key === ' ' && !target?.closest?.('button')) preview.toggle();
      else return;
      e.preventDefault();
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, [id, preview.toggle]);

  if (!project || project.status === 'loading') return <div role='status'>{t('editorLoading')}</div>;
  if (project.status === 'failed' || !doc) {
    return (
      <div className='flex flex-col items-start gap-4 text-base font-normal'>
        <div role='alert'>{t(montageErrorKey(project.code))}</div>
        <button type='button' className={BUTTON} onClick={() => history.push('/editor')}>
          {t('editorBack')}
        </button>
      </div>
    );
  }

  return (
    <div className='flex h-full flex-col gap-3 overflow-y-auto pr-2 text-base font-normal'>
      <div className='flex flex-wrap items-center gap-2'>
        <button type='button' className={BUTTON} onClick={() => history.push('/editor')}>
          {t('editorBack')}
        </button>
        <input
          aria-label={t('editorName')}
          className={`${FIELD} w-64 font-semibold`}
          maxLength={100}
          disabled={locked}
          value={name ?? doc.name}
          onChange={(e) => setName(e.target.value)}
          onBlur={() => {
            const clean = name?.trim();
            if (clean) editProject(id, () => ({ name: clean }));
            setName(null);
          }}
          onKeyDown={(e) => e.key === 'Enter' && (e.target as HTMLInputElement).blur()}
        />
        <button type='button' className={BUTTON} disabled={locked || project.history!.past.length === 0} onClick={() => undoProject(id)}>
          {t('editorUndo')}
        </button>
        <button type='button' className={BUTTON} disabled={locked || project.history!.future.length === 0} onClick={() => redoProject(id)}>
          {t('editorRedo')}
        </button>
        <span className='text-sm' role='status' data-testid='save-state'>
          {t(`editorSave_${project.save}`)}
        </span>
        <div className='ml-auto flex items-center gap-2'>
          <select aria-label={t('editorShape')} className={`${FIELD} dark:bg-gray-800`} disabled={locked} value={doc.vertical ? '9:16' : '16:9'} onChange={(e) => editProject(id, (d) => setShape(d, e.target.value === '9:16'))}>
            <option value='16:9'>16:9</option>
            <option value='9:16'>9:16</option>
          </select>
          <select aria-label={t('editorHeight')} className={`${FIELD} dark:bg-gray-800`} disabled={locked} value={doc.height} onChange={(e) => editProject(id, () => ({ height: Number(e.target.value) }))}>
            {HEIGHTS.map((h) => (
              <option key={h} value={h}>{`${h}p`}</option>
            ))}
          </select>
          <button type='button' className={BUTTON} aria-pressed={picking} disabled={locked} onClick={() => setPicking(!picking)}>
            {t('editorAdd')}
          </button>
          <button
            type='button'
            className={`${BUTTON} bg-blue-600 text-white dark:text-white`}
            disabled={clips.length === 0 || missing > 0 || music?.state === 'missing' || !media || locked || wantExport || isActive(exporting.state)}
            onClick={() => {
              setWantExport(true);
              saveNow(id);
            }}
          >
            {t('editorExport')}
          </button>
        </div>
      </div>

      {project.recovered && <div role='status' className='text-sm'>{t('editorRecovered')}</div>}
      {project.save === 'failed' && (
        <div role='alert' className='flex items-center gap-3 text-sm text-red-500'>
          {t(montageErrorKey(project.code))}
          <button type='button' className={BUTTON} onClick={() => saveNow(id)}>
            {t('editorSaveAgain')}
          </button>
        </div>
      )}
      {locked && (
        <div role='alert' className='flex items-center gap-3 text-sm text-red-500'>
          {t('editorError_revision_conflict')}
          <button type='button' className={BUTTON} onClick={() => reloadProject(id)}>
            {t('editorReload')}
          </button>
        </div>
      )}
      {missing > 0 && <div role='alert' className='text-sm text-red-500'>{t('editorMissing', { count: missing })}</div>}
      {music?.state === 'missing' && <div role='alert' className='text-sm text-red-500'>{t('editorMusicMissing')}</div>}
      {musicCode && <div role='alert' className='text-sm text-red-500'>{t(montageErrorKey(musicCode))}</div>}
      <ExportStatus state={exporting.state} onCancel={exporting.cancel} onDismiss={exporting.dismiss} />

      <div className='flex flex-1 gap-3'>
        <div className='flex min-w-0 flex-1 flex-col gap-2'>
          <div className='relative flex min-h-[14rem] flex-1 items-center justify-center overflow-hidden rounded-md bg-gray-900' style={{ containerType: 'size' } as React.CSSProperties}>
            {/* the frame of the video that comes out, as large as it fits */}
            <div data-testid='frame' className='relative overflow-hidden bg-black' style={{ aspectRatio: doc.vertical ? '9 / 16' : '16 / 9', width: doc.vertical ? 'min(100cqw, 56.25cqh)' : 'min(100cqw, 177.78cqh)' }}>
            {preview.videos.map((ref, i) => (
              <video key={i} ref={ref} data-testid={`preview-${i}`} preload='auto' playsInline className={`absolute inset-0 h-full w-full bg-black ${preview.slot === i && selected && there(selected) ? '' : 'invisible'}`} />
            ))}
            {title && <canvas ref={titleCanvas} data-testid='title' className={`pointer-events-none absolute inset-0 z-10 h-full w-full ${titleIsOver(title, preview.position) ? '' : 'invisible'}`} />}
            </div>
            {(!selected || (media && !there(selected))) && (
              <div className='absolute inset-0 flex items-center justify-center text-sm text-gray-300'>{t(selected ? 'editorClipMissing' : 'editorNoClips')}</div>
            )}
          </div>
          <div className='flex items-center gap-3 text-sm'>
            <button type='button' className={BUTTON} disabled={clips.length === 0} onClick={preview.toggle}>
              {t(preview.playing ? 'editorPause' : 'editorPlay')}
            </button>
            <input type='range' aria-label={t('editorPosition')} className='flex-1' min={0} max={preview.total} step={0.01} disabled={clips.length === 0} value={preview.position} onChange={(e) => preview.seek(Number(e.target.value))} />
            <span className='tabular-nums'>{`${clock(preview.position, true)} / ${clock(preview.total, true)}`}</span>
          </div>
          {selected && (
            <fieldset disabled={locked || !there(selected)} className='flex flex-col gap-1'>
              <Edge label={t('editorStart')} value={selected.start} max={durationOf(selected) || selected.end} onChange={(v) => trim('start', v)} />
              <Edge label={t('editorEnd')} value={selected.end} max={durationOf(selected) || selected.end} onChange={(v) => trim('end', v)} />
            </fieldset>
          )}
          {selected && (
            <div className='flex flex-wrap items-center gap-2'>
              <button type='button' className={BUTTON} disabled={locked || splitClip(clips, selected.key, preview.at) === clips} onClick={() => edit((list) => splitClip(list, selected.key, preview.at))}>
                {t('editorSplit')}
              </button>
              <button type='button' className={BUTTON} disabled={locked || clips.length >= MAX_CLIPS} onClick={() => edit((list) => duplicateClip(list, selected.key))}>
                {t('editorDuplicate')}
              </button>
              <button type='button' className={BUTTON} disabled={locked || preview.index === 0} onClick={() => edit((list) => moveClip(list, selected.key, preview.index - 1))}>
                {t('editorEarlier')}
              </button>
              <button type='button' className={BUTTON} disabled={locked || preview.index === clips.length - 1} onClick={() => edit((list) => moveClip(list, selected.key, preview.index + 1))}>
                {t('editorLater')}
              </button>
              <button type='button' className={BUTTON} disabled={locked} onClick={() => edit((list) => removeClip(list, selected.key))}>
                {t('editorRemove')}
              </button>
            </div>
          )}
          <fieldset disabled={locked} className='flex flex-wrap items-start gap-x-8 gap-y-1'>
            {selected && there(selected) && <ClipSound key={selected.mediaId} clip={selected} recorded={media?.get(selected.mediaId)?.origin !== 'imported'} known={known} onChange={(tracks, tag) => edit((list) => setClip(list, selected.key, { tracks }), tag ?? undefined)} />}
            {selected && (
              <Slider label={t('editorFade')} value={selected.fade} max={MAX_FADE_SEC} step={0.1} text={`${selected.fade.toFixed(1)} s`} disabled={preview.index === clips.length - 1}
                onChange={(fade) => edit((list) => setClip(list, selected.key, { fade }), `fade:${selected.key}`)} />
            )}
            {selected && (
              <div className='flex flex-col gap-1'>
                <label className='flex items-center gap-3 text-sm'>
                  <span className='w-40'>{t('editorFraming')}</span>
                  <select aria-label={t('editorFraming')} className={`${FIELD} dark:bg-gray-800`} value={selected.crop === null ? 'whole' : 'fill'} onChange={(e) => edit((list) => setClip(list, selected.key, { crop: e.target.value === 'fill' ? 0.5 : null }))}>
                    <option value='whole'>{t('editorFramingWhole')}</option>
                    <option value='fill'>{t('editorFramingFill')}</option>
                  </select>
                </label>
                {selected.crop !== null && (
                  <Slider label={t('editorFramingPart')} value={selected.crop} max={1} step={0.01} text={percent(selected.crop)} onChange={(crop) => edit((list) => setClip(list, selected.key, { crop }), `crop:${selected.key}`)} />
                )}
              </div>
            )}
            <div className='flex flex-col gap-1'>
              <div className='flex items-center gap-2'>
                <input aria-label={t('editorTitle')} placeholder={t('editorTitle')} className={`${FIELD} w-64`} maxLength={MAX_TITLE_LENGTH} value={title?.text ?? ''}
                  onChange={(e) => {
                    const text = e.target.value;
                    editProject(id, (d) => ({ title: text.trim() ? { place: 'bottom', seconds: 4, ...d.title, text } : null }), 'title');
                  }} />
                {title && (
                  <select aria-label={t('editorTitlePlace')} className={`${FIELD} dark:bg-gray-800`} value={title.place} onChange={(e) => editProject(id, (d) => ({ title: d.title && { ...d.title, place: e.target.value as typeof title.place } }))}>
                    {TITLE_PLACES.map((place) => (
                      <option key={place} value={place}>{t(`editorTitle_${place}`)}</option>
                    ))}
                  </select>
                )}
              </div>
              {title && (
                <Slider label={t('editorTitleFor')} value={title.seconds} max={15} step={0.5} text={title.seconds === 0 ? t('editorTitleAll') : `${title.seconds.toFixed(1)} s`}
                  onChange={(seconds) => editProject(id, (d) => ({ title: d.title && { ...d.title, seconds } }), 'titleFor')} />
              )}
            </div>
            {doc.music ? (
              <div className='flex items-center gap-3'>
                <Slider label={music?.name || t('editorMusic')} value={doc.music.volume} max={MAX_VOLUME} step={0.05} text={percent(doc.music.volume)} onChange={(volume) => editProject(id, (d) => ({ music: d.music && { ...d.music, volume } }), 'music')} />
                <button type='button' className={BUTTON} onClick={() => editProject(id, () => ({ music: null }))}>
                  {t('editorMusicRemove')}
                </button>
              </div>
            ) : (
              <button type='button' className={BUTTON} onClick={() => pickMusic((picked, code) => {
                setMusicCode(code);
                if (picked) editProject(id, () => ({ music: { id: picked.id, volume: 0.3 } }));
              })}>
                {t('editorMusicAdd')}
              </button>
            )}
          </fieldset>
        </div>
        {picking && <VideoPicker onPick={add} onClose={() => setPicking(false)} refreshKey={revision} full={clips.length >= MAX_CLIPS} />}
      </div>

      <ol aria-label={t('editorClips')} className='flex flex-none gap-2 overflow-x-auto pb-2'>
        {clips.map((clip, i) => {
          const item = media?.get(clip.mediaId);
          const gone = media !== null && !there(clip);
          return (
            <li
              key={clip.key}
              draggable={!locked}
              onDragStart={() => setDragged(clip.key)}
              onDragEnd={() => setDragged(null)}
              onDragOver={(e) => dragged && e.preventDefault()}
              onDrop={(e) => {
                e.preventDefault();
                if (dragged) edit((list) => moveClip(list, dragged, i));
                setDragged(null);
              }}
              className={`w-36 flex-none rounded-md border-2 ${clip.key === selected?.key ? 'border-blue-500' : gone ? 'border-red-500' : 'border-transparent'} ${dragged === clip.key ? 'opacity-40' : ''}`}
            >
              <button type='button' className='w-full text-left' aria-current={clip.key === selected?.key} onClick={() => preview.show(clip.key, clip.start)}>
                {item && !gone ? <img alt='' draggable={false} className='h-20 w-full rounded bg-black object-cover' src={pictureAddress(item)} /> : <div className='flex h-20 items-center justify-center rounded bg-gray-700 text-xs text-white'>{gone && t('editorClipMissing')}</div>}
                <span className='block truncate text-xs font-semibold'>{`${i + 1}. ${nameOf(item)}`}</span>
                <span className='block text-xs tabular-nums'>{clock(lengthOf(clip), true)}</span>
              </button>
            </li>
          );
        })}
      </ol>
    </div>
  );
};

export default Editor;
