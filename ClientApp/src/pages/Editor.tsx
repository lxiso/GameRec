import React, { useCallback, useContext, useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useHistory, useParams } from 'react-router-dom';
import { ModalContext } from '../Contexts';
import { ClipSound } from '../components/ClipSound';
import ExportStatus from '../components/ExportStatus';
import { Icon, IconButton } from '../components/Icon';
import { Edge, Segmented, Slider, percent } from '../components/MontageControls';
import { MontageTimeline } from '../components/MontageTimeline';
import { VideoPicker } from '../components/VideoPicker';
import { LibraryItem } from '../helpers/library';
import { isActive, startMontage, useExport } from '../helpers/libraryExport';
import {
  HEIGHTS, MAX_CLIPS, MontageClip, addClips, clock, duplicateClip, makeClip, moveClip, removeClip, splitClip, trimClip,
} from '../helpers/montage';
import { MAX_FADE_SEC, MAX_TITLE_LENGTH, MAX_VOLUME, TITLE_PLACES, setClip, setShape, titleIsOver } from '../helpers/montage';
import {
  createProject, editProject, mediaAddress, pickMusic, pictureAddress, redoProject, reloadProject, saveNow, undoProject, useMediaInfo, useMusic, useProject, useProjects,
} from '../helpers/montageSession';
import type { AudioStream } from '../helpers/libraryStreams';
import { usePlayback } from '../helpers/montagePlayback';
import { useMusicPlayback } from '../helpers/montageMusic';
import { titleImage, useTitleCanvas } from '../helpers/montageTitle';
import { gameLabel } from '../helpers/libraryImport';

const ZOOMS = [100, 150, 200, 300, 400, 600, 800, 1200, 1600, 2400, 3200];
const VOLUME_KEY = 'editorVolume';
// what a dissolve begins with
const FADE_SEC = 0.5;

const KNOWN_CODES = ['invalid_music', 'too_long', 'too_many_clips', 'too_many_projects', 'unknown_project', 'unreadable', 'newer_version', 'write_failed', 'no_answer', 'revision_conflict'];
export const montageErrorKey = (code: string | null) => `editorError_${code && KNOWN_CODES.includes(code) ? code : 'other'}`;

// ---- the list of projects

export const EditorProjects: React.FC = () => {
  const { t, i18n } = useTranslation();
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
    <div className='flex h-full flex-col gap-4 text-base font-normal'>
      <div className='flex items-center justify-between'>
        <h1 className='page-title'>{t('menuItemEditor')}</h1>
        <button type='button' className='btn btn-accent' onClick={create}>
          <Icon name='plus' size={18} />
          {t('editorNew')}
        </button>
      </div>
      {(failed || code) && <div role='alert' className='rounded-lg border border-danger px-3 py-2 text-sm'>{t(montageErrorKey(failed ?? code))}</div>}
      {rows?.length === 0 && !code && <p className='max-w-prose text-sm text-muted'>{t('editorEmpty')}</p>}
      <ul className='flex min-h-0 flex-col gap-2 overflow-y-auto'>
        {rows?.map((row) => {
          const readable = row.state === 'ok' || row.state === 'recovered';
          const name = row.name || t('editorUnnamed');
          return (
            <li key={row.id} className='flex flex-none items-center rounded-lg bg-panel pr-2'>
              <button type='button' className='min-w-0 flex-1 rounded-lg px-4 py-3 text-left hover:bg-raised disabled:pointer-events-none' disabled={!readable} onClick={() => history.push(`/editor/${row.id}`)}>
                <div className={`truncate font-semibold ${readable ? '' : 'text-muted'}`}>{name}</div>
                <div className='text-[13px] text-muted'>
                  {readable
                    ? [t('editorClipCount', { count: row.clips }), clock(row.totalSec), row.updatedAt && new Date(row.updatedAt).toLocaleString(i18n.language, { dateStyle: 'medium', timeStyle: 'short' })].filter(Boolean).join(' · ')
                    : t(row.state === 'newer' ? 'editorError_newer_version' : 'editorUnreadable')}
                </div>
              </button>
              <IconButton icon='trash' label={`${t('editorDelete')}: ${name}`} className='ml-2 text-muted' onClick={() => askRemove(row.id, name)} />
            </li>
          );
        })}
      </ul>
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
  const [volume, setVolume] = useState(() => {
    const kept = Number(localStorage.getItem(VOLUME_KEY) ?? 1);
    return kept >= 0 && kept <= 1 ? kept : 1;
  });
  const preview = usePlayback(clips, addressOf, volume);
  useMusicPlayback(music?.url ?? null, Math.min(1, doc?.music?.volume ?? 1) * volume, preview);
  const [zoom, setZoom] = useState(0);
  const titleField = useRef<HTMLInputElement>(null);
  const title = doc?.title ?? null;
  const titleCanvas = useTitleCanvas(title, doc?.height ?? 1080, doc?.vertical ?? false);
  const selected = clips[preview.index];
  const durationOf = (clip: MontageClip) => media?.get(clip.mediaId)?.durationSec ?? 0;
  const missing = media ? clips.filter((c) => !there(c)).length : 0;
  const nameOf = (clip: MontageClip) => {
    const item = media?.get(clip.mediaId);
    return item ? item.title || gameLabel(t, item.game ?? '') : '';
  };
  const locked = project?.save === 'conflict';

  const edit = (change: (clips: MontageClip[]) => MontageClip[], tag?: string) => editProject(id, (d) => ({ clips: change(d.clips) }), tag);

  const trim = (key: string, edge: 'start' | 'end', value: number, tag = `trim:${key}:${edge}`) => {
    const clip = clips.find((c) => c.key === key);
    if (!clip) return;
    const next = trimClip(clips, key, edge, value, durationOf(clip)).find((c) => c.key === key)!;
    edit((list) => trimClip(list, key, edge, value, durationOf(clip)), tag);
    // the picture follows the end that is being moved
    preview.stop();
    setPendingShow({ key, at: next[edge] });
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
      else if (key === 'delete' && selected) edit((list) => removeClip(list, selected.key));
      else if (key === ' ' && !target?.closest?.('button')) preview.toggle();
      else return;
      e.preventDefault();
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
      // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [id, preview.toggle, selected?.key]);

  if (!project || project.status === 'loading') return <div role='status'>{t('editorLoading')}</div>;
  if (project.status === 'failed' || !doc) {
    return (
      <div className='flex flex-col items-start gap-4 text-base font-normal'>
        <div role='alert'>{t(montageErrorKey(project.code))}</div>
        <button type='button' className='btn' onClick={() => history.push('/editor')}>
          {t('editorBack')}
        </button>
      </div>
    );
  }

  const addMusic = () =>
    pickMusic((picked, code) => {
      setMusicCode(code);
      if (picked) editProject(id, () => ({ music: { id: picked.id, volume: 0.3 } }));
    });
  const canEdit = !!selected && there(selected);
  const last = preview.index === clips.length - 1;
  const alert = 'flex items-center gap-3 text-[13px] text-danger';
  const notices = [
    project.recovered && <div key='recovered' role='status' className='text-[13px]'>{t('editorRecovered')}</div>,
    project.save === 'failed' && (
      <div key='failed' role='alert' className={alert}>
        {t(montageErrorKey(project.code))}
        <button type='button' className='btn' onClick={() => saveNow(id)}>
          {t('editorSaveAgain')}
        </button>
      </div>
    ),
    locked && (
      <div key='conflict' role='alert' className={alert}>
        {t('editorError_revision_conflict')}
        <button type='button' className='btn' onClick={() => reloadProject(id)}>
          {t('editorReload')}
        </button>
      </div>
    ),
    missing > 0 && <div key='missing' role='alert' className={alert}>{t('editorMissing', { count: missing })}</div>,
    music?.state === 'missing' && <div key='music' role='alert' className={alert}>{t('editorMusicMissing')}</div>,
    musicCode && <div key='musicCode' role='alert' className={alert}>{t(montageErrorKey(musicCode))}</div>,
    exporting.state && <ExportStatus key='export' state={exporting.state} onCancel={exporting.cancel} onDismiss={exporting.dismiss} />,
  ].filter(Boolean);

  // from edge to edge under the top bar. In a narrow window the panels go below the timeline and the page scrolls
  return (
    <div className='absolute inset-x-0 bottom-0 top-14 flex flex-col overflow-y-auto text-sm font-normal md:overflow-hidden'>
      <div className='flex flex-none flex-wrap items-center gap-x-1 gap-y-2 px-2 py-2 sm:pr-5'>
        <IconButton icon='back' label={t('editorBack')} onClick={() => history.push('/editor')} />
        <input
          aria-label={t('editorName')}
          className='w-56 truncate rounded-lg border border-transparent bg-transparent px-2 py-1.5 text-lg font-semibold hover:border-line focus:border-line focus:bg-raised'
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
        <span className={`px-1 text-[13px] ${project.save === 'failed' || locked ? 'text-danger' : 'text-muted'}`} role='status' data-testid='save-state'>
          {t(`editorSave_${project.save}`)}
        </span>
        <div className='ml-auto flex items-center gap-1'>
          <IconButton icon='undo' label={t('editorUndo')} disabled={locked || project.history!.past.length === 0} onClick={() => undoProject(id)} />
          <IconButton icon='redo' label={t('editorRedo')} disabled={locked || project.history!.future.length === 0} onClick={() => redoProject(id)} />
          <button type='button' className='btn lg:hidden' aria-pressed={picking} disabled={locked} onClick={() => setPicking(!picking)}>
            {t('editorAdd')}
          </button>
          <select aria-label={t('editorHeight')} className='field ml-1' disabled={locked} value={doc.height} onChange={(e) => editProject(id, () => ({ height: Number(e.target.value) }))}>
            {HEIGHTS.map((h) => (
              <option key={h} value={h}>{`${h}p`}</option>
            ))}
          </select>
          <button
            type='button'
            className='btn btn-accent ml-1'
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
      {notices.length > 0 && <div className='flex flex-none flex-col gap-2 px-4 pb-3'>{notices}</div>}

      <div className='contents md:flex md:min-h-0 md:flex-1'>
        <VideoPicker
          className={`order-3 max-h-[28rem] flex-none md:order-none md:max-h-none md:w-72 ${picking ? 'flex md:order-last lg:order-none' : 'hidden lg:flex'}`}
          full={locked || clips.length >= MAX_CLIPS}
          refreshKey={revision}
          onPick={add}
          onClose={() => setPicking(false)}
        />

        <div className='order-1 flex h-[50vh] min-w-0 flex-none flex-col gap-1 bg-black/90 p-3 text-white md:order-none md:h-auto md:flex-1'>
          <div className='relative flex min-h-0 flex-1 items-center justify-center overflow-hidden' style={{ containerType: 'size' } as React.CSSProperties}>
            {/* the frame of the video that comes out, as large as it fits */}
            <div data-testid='frame' className='relative overflow-hidden bg-black' style={{ aspectRatio: doc.vertical ? '9 / 16' : '16 / 9', width: doc.vertical ? 'min(100cqw, 56.25cqh)' : 'min(100cqw, 177.78cqh)' }}>
              {preview.videos.map((ref, i) => (
                <video key={i} ref={ref} data-testid={`preview-${i}`} preload='auto' playsInline className={`absolute inset-0 h-full w-full bg-black ${preview.slot === i && canEdit ? '' : 'invisible'}`} />
              ))}
              {title && <canvas ref={titleCanvas} data-testid='title' className={`pointer-events-none absolute inset-0 z-10 h-full w-full ${titleIsOver(title, preview.position) ? '' : 'invisible'}`} />}
            </div>
            {(!selected || (media && !there(selected))) && (
              <div className='absolute inset-0 flex items-center justify-center text-sm text-white/70'>{t(selected ? 'editorClipMissing' : 'editorNoClips')}</div>
            )}
          </div>
          <div className='flex flex-none items-center justify-center gap-2'>
            <IconButton icon={preview.playing ? 'pause' : 'play'} label={t(preview.playing ? 'editorPause' : 'editorPlay')} className='hover:!bg-white/15' disabled={clips.length === 0} onClick={preview.toggle} />
            <span>{`${clock(preview.position, true)} / ${clock(preview.total, true)}`}</span>
            <span className='ml-2'>
              <Icon name='volume' />
            </span>
            <input
              type='range'
              aria-label={t('editorVolume')}
              className='w-20'
              min={0}
              max={1}
              step={0.05}
              value={volume}
              onChange={(e) => {
                setVolume(Number(e.target.value));
                localStorage.setItem(VOLUME_KEY, e.target.value);
              }}
            />
          </div>
        </div>

        <aside className={`order-3 flex-none flex-col gap-5 bg-panel p-4 md:order-none md:w-72 md:overflow-y-auto ${picking ? 'flex md:hidden lg:flex' : 'flex'}`}>
          {selected && (
            <section className='flex flex-col gap-4'>
              <div>
                <h2 className='truncate text-[15px] font-semibold'>{t('editorClipOf', { n: preview.index + 1, name: nameOf(selected) })}</h2>
                <span className='text-[13px] text-muted'>{t('editorFromTo', { start: clock(selected.start), end: clock(selected.end) })}</span>
              </div>
              <fieldset disabled={locked || !canEdit} className='flex flex-col gap-3'>
                <Edge label={t('editorStart')} value={selected.start} max={durationOf(selected) || selected.end} onChange={(v) => trim(selected.key, 'start', v)} />
                <Edge label={t('editorEnd')} value={selected.end} max={durationOf(selected) || selected.end} onChange={(v) => trim(selected.key, 'end', v)} />
              </fieldset>
              <fieldset disabled={locked} className='flex flex-col gap-4'>
                {canEdit && <ClipSound key={selected.mediaId} clip={selected} recorded={media?.get(selected.mediaId)?.origin !== 'imported'} known={known} onChange={(tracks, tag) => edit((list) => setClip(list, selected.key, { tracks }), tag ?? undefined)} />}
                <div className='flex flex-col gap-2 text-[13px]'>
                  <span>{t('editorFraming')}</span>
                  <Segmented
                    label={t('editorFraming')}
                    value={selected.crop === null ? 'whole' : 'fill'}
                    options={[['whole', t('editorFramingWhole')], ['fill', t('editorFramingFill')]]}
                    onChange={(value) => edit((list) => setClip(list, selected.key, { crop: value === 'fill' ? 0.5 : null }))}
                  />
                  {selected.crop !== null && (
                    <Slider label={t('editorFramingPart')} value={selected.crop} max={1} step={0.01} text={percent(selected.crop)} onChange={(crop) => edit((list) => setClip(list, selected.key, { crop }), `crop:${selected.key}`)} />
                  )}
                </div>
                {/* into the next excerpt: the last one has none */}
                {!last && (
                  <div className='flex flex-col gap-2 text-[13px]'>
                    <span>{t('editorFade')}</span>
                    <Segmented
                      label={t('editorFade')}
                      value={selected.fade > 0 ? 'soft' : 'none'}
                      options={[['none', t('editorFadeNone')], ['soft', t('editorFadeSoft')]]}
                      onChange={(value) => edit((list) => setClip(list, selected.key, { fade: value === 'soft' ? FADE_SEC : 0 }))}
                    />
                    {selected.fade > 0 && (
                      <Slider label={t('editorFadeFor')} value={selected.fade} max={MAX_FADE_SEC} step={0.1} text={`${selected.fade.toFixed(1)} s`} onChange={(fade) => edit((list) => setClip(list, selected.key, { fade }), `fade:${selected.key}`)} />
                    )}
                  </div>
                )}
              </fieldset>
            </section>
          )}
          <section className={selected ? 'border-t pt-4' : ''}>
            <fieldset disabled={locked} className='flex flex-col gap-4'>
              <h2 className='text-[15px] font-semibold'>{t('editorWhole')}</h2>
              <div className='flex flex-col gap-2 text-[13px]'>
                <span>{t('editorShape')}</span>
                <Segmented label={t('editorShape')} value={doc.vertical ? '9:16' : '16:9'} options={[['16:9', '16:9'], ['9:16', '9:16']]} onChange={(value) => editProject(id, (d) => setShape(d, value === '9:16'))} />
              </div>
              <div className='flex flex-col gap-2 text-[13px]'>
                <span>{t('editorTitle')}</span>
                <input ref={titleField} aria-label={t('editorTitle')} className='field w-full' maxLength={MAX_TITLE_LENGTH} value={title?.text ?? ''}
                  onChange={(e) => {
                    const text = e.target.value;
                    editProject(id, (d) => ({ title: text.trim() ? { place: 'bottom', seconds: 4, ...d.title, text } : null }), 'title');
                  }} />
                {title && (
                  <>
                    <Segmented label={t('editorTitlePlace')} value={title.place} options={TITLE_PLACES.map((place) => [place, t(`editorTitle_${place}`)])} onChange={(place) => editProject(id, (d) => ({ title: d.title && { ...d.title, place } }))} />
                    <Slider label={t('editorTitleFor')} value={title.seconds} max={15} step={0.5} text={title.seconds === 0 ? t('editorTitleAll') : `${title.seconds.toFixed(1)} s`}
                      onChange={(seconds) => editProject(id, (d) => ({ title: d.title && { ...d.title, seconds } }), 'titleFor')} />
                  </>
                )}
              </div>
              {doc.music && (
                <div className='flex flex-col gap-2 text-[13px]'>
                  <div className='flex items-center justify-between'>
                    <span>{t('editorMusic')}</span>
                    <IconButton icon='trash' label={t('editorMusicRemove')} className='-my-2 text-muted' onClick={() => editProject(id, () => ({ music: null }))} />
                  </div>
                  <Slider label={music?.name || t('editorMusic')} value={doc.music.volume} max={MAX_VOLUME} step={0.05} text={percent(doc.music.volume)} onChange={(v) => editProject(id, (d) => ({ music: d.music && { ...d.music, volume: v } }), 'music')} />
                </div>
              )}
            </fieldset>
          </section>
        </aside>
      </div>

      <section aria-label={t('editorTimeline')} className='order-2 flex flex-none flex-col gap-1 border-t px-4 pb-3 pt-2 md:order-none'>
        <div className='flex flex-wrap items-center'>
          <button type='button' className='btn btn-quiet px-2' disabled={!selected || locked || splitClip(clips, selected.key, preview.at) === clips} onClick={() => edit((list) => splitClip(list, selected.key, preview.at))}>
            <Icon name='split' />
            {t('editorSplit')}
          </button>
          <IconButton icon='copy' label={t('editorDuplicate')} disabled={!selected || locked || clips.length >= MAX_CLIPS} onClick={() => edit((list) => duplicateClip(list, selected.key))} />
          <IconButton icon='back' label={t('editorEarlier')} disabled={!selected || locked || preview.index === 0} onClick={() => edit((list) => moveClip(list, selected.key, preview.index - 1))} />
          <IconButton icon='next' label={t('editorLater')} disabled={!selected || locked || last} onClick={() => edit((list) => moveClip(list, selected.key, preview.index + 1))} />
          <IconButton icon='trash' label={t('editorRemove')} disabled={!selected || locked} onClick={() => edit((list) => removeClip(list, selected.key))} />
          <div className='ml-auto flex items-center'>
            {!title && (
              <button type='button' className='btn btn-quiet px-2' disabled={locked} onClick={() => titleField.current?.focus()}>
                <Icon name='title' />
                {t('editorTitle')}
              </button>
            )}
            {!doc.music && (
              <button type='button' className='btn btn-quiet px-2' disabled={locked} onClick={addMusic}>
                <Icon name='music' />
                {t('editorMusicAdd')}
              </button>
            )}
            <span aria-hidden className='mx-2 h-6 w-px bg-line' />
            <IconButton icon='minus' label={t('playerItem11')} disabled={zoom === 0} onClick={() => setZoom(zoom - 1)} />
            <span className='w-14 text-center text-[13px]'>{`${ZOOMS[zoom]}%`}</span>
            <IconButton icon='plus' label={t('playerItem12')} disabled={zoom === ZOOMS.length - 1} onClick={() => setZoom(zoom + 1)} />
          </div>
        </div>
        <MontageTimeline
          clips={clips}
          selected={selected?.key}
          position={preview.position}
          playing={preview.playing}
          zoom={ZOOMS[zoom]}
          locked={locked}
          title={title}
          music={doc.music && (music?.name || t('editorMusic'))}
          nameOf={nameOf}
          pictureOf={(clip) => {
            const item = media?.get(clip.mediaId);
            return item && there(clip) ? pictureAddress(item) ?? null : null;
          }}
          isGone={(clip) => media !== null && !there(clip)}
          onSeek={preview.seek}
          onPick={(clip, at) => preview.show(clip.key, at)}
          onMove={(key, to) => edit((list) => moveClip(list, key, to))}
          onTrim={trim}
          onTitle={() => titleField.current?.focus()}
        />
      </section>
    </div>
  );
};

export default Editor;
