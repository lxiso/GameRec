import { useTranslation } from 'react-i18next';

import Clip from '../components/Clip';
import { useLocation, useParams } from 'react-router-dom';
import { secondsToHHMMSS } from '../helpers/utils';
import { SyntheticEvent, useContext, useEffect, useRef, useState } from 'react';
import { postMessage } from '../helpers/messenger';
import { AudioFormat, DEFAULT_AUDIO_FORMAT, ExportSegment, isActive, useExport } from '../helpers/libraryExport';
import ExportStatus from '../components/ExportStatus';
import AudioTrackList from '../components/AudioTrackList';
import { useAudioSelection, useMediaStreams } from '../helpers/libraryStreams';
import { previewBase, useAudioPreview } from '../helpers/libraryPreview';
import DraftStatus from '../components/DraftStatus';
import CutToolbar from '../components/CutToolbar';
import MarkerToolbar from '../components/MarkerToolbar';
import { readLegacyClips, useEditDraft } from '../helpers/libraryDraft';
import {
  Cut,
  EMPTY_HISTORY,
  History,
  NUDGE,
  NUDGE_BIG,
  addCutAround,
  addCutAt,
  cutAt,
  cutsToPercentClips,
  cutsToSegments,
  moveCut,
  percentClipsToCuts,
  record,
  redo,
  removeCut,
  replace,
  resizeCut,
  round3,
  sameCuts,
  segmentsToCuts,
  setCutBounds,
  splitCut,
  totalLength,
  undo,
} from '../helpers/cutEditing';
import UploadModal from '../components/UploadModal';
import Bookmark from '../components/Bookmark';
import { BookmarkType } from '../helpers/bookmarkType';
import { ContextMenuContext, ModalContext } from '../Contexts';

interface Props {
  videos: Video[];
}

type PlayerParams = {
  game: string;
  videoType: string;
  video: string;
};

const ZOOMS = [
  100, 110, 125, 150, 175, 200, 250, 300, 400, 500, 1000, 2000, 3000, 4000, 5000, 7500, 10000,
];

// Chromium refuses rates below 0.0625x, so that is what the ".05x" option really plays at
const PLAYBACK_RATES = [0.0625, 0.1, 0.25, 0.5, 0.75, 1, 1.5, 2, 4];

// The cuts are kept in seconds (as the draft is) and drawn as percentages of the duration. What the user is dragging is held aside
// (`drag`) until the button is let go, so a drag is one edit and one step of the history
interface Editor {
  cuts: Cut[];
  history: History;
}
interface Drag {
  id: number;
  mode: 'move' | 'start' | 'end';
  // where inside the cut it was taken (move)
  grab: number;
  moved: boolean;
  // the cut as it is shown while dragging
  cut: Cut;
  limited: boolean;
}

const EMPTY_EDITOR: Editor = { cuts: [], history: EMPTY_HISTORY };
// edits of one kind in a row (the arrow keys) are one step of the history
const COALESCE_MS = 800;
let markerSerial = 0;

const isTextField = (el: EventTarget | null) => {
  const e = el as HTMLElement | null;
  return !!e && (e.tagName === 'INPUT' || e.tagName === 'TEXTAREA' || e.tagName === 'SELECT' || e.isContentEditable === true);
};

// the times of a cut for a screen reader and for the label over a cut that is dragged
const sec = (n: number) => `${round3(n)}s`;

function formatPlaybackRate(rate: number) {
  return (rate === 0.0625 ? '.05' : (rate + '').replace(/^0+/, '')) + 'x';
}

export const Player: React.FC<Props> = ({ videos }) => {
  const { t } = useTranslation();

  let { game, video, videoType } = useParams<PlayerParams>();
  // the video that was clicked: by its id when the card gave one (two files with one name in two folders are two videos), else by name
  const wantedId = new URLSearchParams(useLocation().search).get('id');
  const current = (wantedId ? videos.find((v) => v.id === wantedId) : undefined) ?? videos.find((v) => v.fileName.includes(video));
  let folder = current?.folder;
  let fps = current?.metadata?.fps;
  // a reference stays where the user keeps it: exports only read it and its draft stays in the browser
  const external = current?.external === true;

  const videoElement = useRef<HTMLVideoElement>(null);
  const volumeSliderElement = useRef<HTMLInputElement>(null);
  const timelineElement = useRef<HTMLDivElement>(null);
  const seekWindowElement = useRef<HTMLDivElement>(null);
  const seekBarElement = useRef<HTMLDivElement>(null);
  const targetSeekElement = useRef<HTMLDivElement>(null);

  const [editor, setEditor] = useState<Editor>(EMPTY_EDITOR);
  const editorRef = useRef<Editor>(EMPTY_EDITOR);
  const [drag, setDrag] = useState<Drag | null>(null);
  const dragRef = useRef<Drag | null>(null);
  const [selectedId, setSelectedId] = useState<number | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const selectedRef = useRef<number | null>(null);
  const lastEdit = useRef<{ key: string; at: number } | null>(null);
  // the handlers on the document are bound once per render of what they close over; what they do to the cuts goes through here,
  // which is always the latest
  const api = useRef<{ [name: string]: (...args: any[]) => any }>({});
  const [bookmarks, setBookmarks] = useState<BookmarkInterface[]>([]);
  const [selectedBookmarkId, setSelectedBookmarkId] = useState<number | null>(null);
  const [currentZoom, setZoom] = useState(0);
  const [currentPlaybackRate, setPlaybackRate] = useState(1);
  const [currentTime, setCurrentTime] = useState(0);
  const [playbackClips, setPlaybackClips] = useState(-1);
  const bookmarksRef = useRef<HTMLDivElement[]>([]);

  const contextMenuCtx = useContext(ContextMenuContext);
  const modalCtx = useContext(ModalContext);
  // the export of this video (by its id in the library): it goes on in the host while the page is closed
  const exporting = useExport(current?.id);
  // the audio streams of this video, as the host reads them by its id (a reference too), and which of them a video export keeps
  const streams = useMediaStreams(current?.id);
  const audio = useAudioSelection(streams.streams, streams.status);
  const [audioFormat, setAudioFormat] = useState<AudioFormat>(DEFAULT_AUDIO_FORMAT);
  // the track listened to in place of the video's sound: it belongs to one media and to a track that media has
  const [previewPick, setPreviewPick] = useState<{ mediaId: string | undefined; track: number | null }>({ mediaId: undefined, track: null });
  const previewTrack =
    current?.id && previewPick.mediaId === current.id && streams.status === 'ready' && streams.streams.some((s) => s.index === previewPick.track) ? previewPick.track : null;
  const previewAddress = previewBase(current?.mediaUrl, current?.folder, streams.mediaBase);
  const preview = useAudioPreview(videoElement, current?.id, previewAddress, previewTrack);
  // the cuts of this video: the host holds them by its id (a reference keeps them in this browser); a video with no id is kept
  // the old way, by its name
  const draft = useEditDraft(current?.id, external);
  const [duration, setDuration] = useState(0);
  const shown = useRef(-1);
  const editable = useRef(false);
  const legacyOffered = useRef(false);
  const hasId = !!current?.id;
  // two videos with one name cannot be told apart by the old drafts, which are by name
  const sameName = current ? videos.filter((v) => v.fileName === current.fileName).length > 1 : false;
  const cuts = editor.cuts;
  const shownCuts = drag ? cuts.map((cut) => (cut.id === drag.id ? drag.cut : cut)) : cuts;
  const selectedCut = cuts.find((cut) => cut.id === selectedId) ?? null;
  const selectedBookmark = bookmarks.find((bookmark) => bookmark.id === selectedBookmarkId) ?? null;

  // ---- the cuts ----
  // Every change to the cuts goes through apply (the list and its history, in the ref and on screen) and persist (the draft). The
  // lists are never changed in place: an edit makes a new one

  function apply(next: Editor) {
    editorRef.current = next;
    setEditor(next);
  }

  const durationNow = () => videoElement.current?.duration || duration || current?.metadata?.duration || 0;

  // before the draft is read the timeline is not the video's: what is done now would be lost to it
  const editing = () => !hasId || (editable.current && shown.current === draft.generation);

  function persist(next: Cut[]) {
    const total = durationNow();
    if (!total) return;
    if (hasId) {
      draft.edit(cutsToSegments(next, total));
    } else {
      // a video with no id keeps its cuts the old way, by its name
      let videoMetadata: any = {};
      try {
        videoMetadata = JSON.parse(localStorage.getItem('videoMetadata') || '{}') ?? {};
      } catch {
        videoMetadata = {};
      }
      videoMetadata[`/${video}`] = { clips: cutsToPercentClips(next, total) };
      localStorage.setItem('videoMetadata', JSON.stringify(videoMetadata));
    }
  }

  // an edit of the user: one step of the history; `key` joins the ones that come in a row (the arrow keys held down)
  function commit(next: Cut[], key?: string) {
    const now = editorRef.current;
    if (!editing() || sameCuts(now.cuts, next)) return;
    const at = Date.now();
    const join = !!key && lastEdit.current?.key === key && at - lastEdit.current.at < COALESCE_MS;
    lastEdit.current = key ? { key, at } : null;
    apply({ cuts: next, history: record(now.history, now.cuts, join) });
    setNotice(null);
    persist(next);
  }

  function undoNow() {
    const now = editorRef.current;
    const step = editing() ? undo(now.history, now.cuts) : null;
    if (!step) return;
    lastEdit.current = null;
    apply({ cuts: step.cuts, history: step.history });
    setNotice(null);
    persist(step.cuts);
  }

  function redoNow() {
    const now = editorRef.current;
    const step = editing() ? redo(now.history, now.cuts) : null;
    if (!step) return;
    lastEdit.current = null;
    apply({ cuts: step.cuts, history: step.history });
    setNotice(null);
    persist(step.cuts);
  }

  function addNow() {
    if (!editing()) return;
    const placed = addCutAt(editorRef.current.cuts, videoElement.current?.currentTime ?? 0, durationNow());
    if (!placed) return setNotice(t('cutNoRoom'));
    commit(placed.cuts);
    setSelectedId(placed.id);
  }

  function deleteNow(id: number | null) {
    const next = id == null ? null : removeCut(editorRef.current.cuts, id);
    if (next) commit(next);
  }

  function splitNow() {
    if (!editing()) return;
    const cuts = editorRef.current.cuts;
    const at = videoElement.current?.currentTime ?? 0;
    const target = cutAt(cuts, at, selectedId);
    if (!target) return setNotice(t('cutSplitOutside'));
    const split = splitCut(cuts, target.id, at, durationNow());
    if (!split) return setNotice(t('cutSplitEdge'));
    commit(split.cuts);
    setSelectedId(split.leftId);
  }

  function boundsNow(id: number, start: number, end: number) {
    const next = setCutBounds(editorRef.current.cuts, id, start, end, durationNow());
    if (!next) return false;
    commit(next, `bounds:${id}`);
    return true;
  }

  // the keys on a cut: the arrows move it, with Ctrl its start moves, with Alt its end; Shift is a second at a time
  function nudge(id: number, e: KeyboardEvent) {
    const cuts = editorRef.current.cuts;
    const cut = cuts.find((c) => c.id === id);
    if (!cut || !editing()) return;
    const delta = (e.key === 'ArrowLeft' ? -1 : 1) * (e.shiftKey ? NUDGE_BIG : NUDGE);
    const edge = e.ctrlKey || e.metaKey ? 'start' : e.altKey ? 'end' : 'move';
    const total = durationNow();
    const placed = edge === 'move' ? moveCut(cuts, id, cut.start + delta, total) : resizeCut(cuts, id, edge, cut[edge] + delta, total);
    if (!placed) return;
    const next = replace(cuts, placed.cut);
    if (sameCuts(cuts, next)) return setNotice(t('cutLimit'));
    commit(next, `nudge:${id}:${edge}`);
  }

  // the time of a point of the screen on the timeline, in seconds
  function timeAt(clientX: number) {
    const rect = seekWindowElement.current?.getBoundingClientRect();
    const total = durationNow();
    if (!rect || !rect.width || !total) return NaN;
    return Math.min(Math.max(((clientX - rect.left) / rect.width) * total, 0), total);
  }

  function dragTo(clientX: number) {
    const dragging = dragRef.current;
    if (!dragging) return;
    const at = timeAt(clientX);
    if (isNaN(at)) return;
    const cuts = editorRef.current.cuts;
    const total = durationNow();
    const placed = dragging.mode === 'move' ? moveCut(cuts, dragging.id, at - dragging.grab, total) : resizeCut(cuts, dragging.id, dragging.mode, at, total);
    const original = cuts.find((c) => c.id === dragging.id);
    if (!placed || !original) return;
    const next = { ...dragging, cut: placed.cut, limited: placed.limited, moved: placed.cut.start !== original.start || placed.cut.end !== original.end };
    dragRef.current = next;
    setDrag(next);
  }

  function endDrag(save: boolean) {
    const dragging = dragRef.current;
    if (!dragging) return;
    dragRef.current = null;
    setDrag(null);
    if (save && dragging.moved) commit(replace(editorRef.current.cuts, dragging.cut));
  }

  function startDrag(e: MouseEvent, cutElement: HTMLElement, target: HTMLElement) {
    const id = Number(cutElement.getAttribute('data-cut'));
    const cut = editorRef.current.cuts.find((c) => c.id === id);
    if (!cut) return;
    setSelectedId(id);
    if (!editing()) return;
    const handle = target.closest('[data-handle]')?.getAttribute('data-handle');
    const at = timeAt(e.clientX);
    dragRef.current = {
      id,
      mode: handle === 'start' || handle === 'end' ? handle : 'move',
      grab: isNaN(at) ? 0 : at - cut.start,
      moved: false,
      cut,
      limited: false,
    };
  }

  function askDelete(e: MouseEvent, id: number) {
    contextMenuCtx?.setItems([{ name: t('cutDelete'), onClick: () => api.current.deleteNow(id) }]);
    contextMenuCtx?.setPosition({ x: e.pageX, y: e.pageY });
  }

  selectedRef.current = selectedId;
  api.current = { undoNow, redoNow, splitNow, deleteNow, nudge, dragTo, endDrag, startDrag, askDelete, addNow, boundsNow };

  useEffect(() => {
    var seekDragging = false;

    function handleOnKeyDown(e: KeyboardEvent) {
      if (modalCtx?.isOpen) return;
      // typing in a field (the times of a cut) is not for the player
      if (isTextField(e.target)) return;
      const target = e.target as HTMLElement | null;
      const mod = e.ctrlKey || e.metaKey;
      const key = e.key.toLowerCase();
      if (e.key === 'Escape' && dragRef.current) return api.current.endDrag(false);
      if (mod && !e.altKey && key === 'z') {
        e.preventDefault();
        return e.shiftKey ? api.current.redoNow() : api.current.undoNow();
      }
      if (mod && !e.altKey && !e.shiftKey && key === 'y') {
        e.preventDefault();
        return api.current.redoNow();
      }
      const cutElement = target?.closest?.('[data-cut]');
      if (cutElement && (e.key === 'ArrowLeft' || e.key === 'ArrowRight')) {
        e.preventDefault();
        return api.current.nudge(Number(cutElement.getAttribute('data-cut')), e);
      }
      if (!mod && !e.altKey && key === 's') return api.current.splitNow();
      if (!mod && !e.altKey && e.key === 'Delete') {
        const id = cutElement ? Number(cutElement.getAttribute('data-cut')) : null;
        return api.current.deleteNow(id ?? selectedRef.current);
      }
      if (e.key === ' ')
        videoElement.current?.paused ? videoElement.current?.play() : videoElement.current?.pause();
      if (e.key === 'ArrowLeft') videoElement.current!.currentTime -= 5;
      if (e.key === 'ArrowRight') videoElement.current!.currentTime += 5;
      // e.code is used so shift + , / . still matches (e.key would be < / > on most layouts)
      if (e.code === 'Comma' || e.code === 'Period') {
        let direction = e.code === 'Comma' ? -1 : 1;
        if (e.shiftKey) {
          // shift + , / . steps to the previous / next playback speed
          let index = PLAYBACK_RATES.indexOf(videoElement.current!.playbackRate) + direction;
          if (index > -1 && index < PLAYBACK_RATES.length)
            handlePlaybackRate(PLAYBACK_RATES[index]);
        } else if (fps) {
          // , / . steps a single frame back / forward
          videoElement.current!.pause();
          videoElement.current!.currentTime += direction / fps;
        }
      }
    }

    function handleOnMouseDown(e: MouseEvent) {
      let element = e.target as HTMLDivElement;
      element = findBookmarkAncestorOrSelf(element);

      // seeker handling
      if (e.button === 0) {
        if (element === seekBarElement.current) {
          seekDragging = true;
        } else if (seekWindowElement.current?.contains(element)) {
          if (e.detail === 1) {
            if (element === seekWindowElement.current) mouseSeek(e);
          } else if (e.detail === 2) {
            mouseSeek(e);
          }
        }
      }

      // Cuts and Bookmarks handling
      const cutElement = seekWindowElement.current?.contains(element) ? (element.closest('[data-cut]') as HTMLElement | null) : null;
      if (cutElement) {
        if (e.button === 0) {
          // reposition, or resize when an edge was taken
          api.current.startDrag(e, cutElement, element);
        } else if (e.button === 2) {
          // context menu / Delete Cut
          api.current.askDelete(e, Number(cutElement.getAttribute('data-cut')));
        }
      } else if (bookmarksRef.current?.indexOf(element as HTMLDivElement) !== -1) {
        // Bookmark deleting
        let index = bookmarksRef.current?.indexOf(element as HTMLDivElement);

        if (index == -1) return;

        if (e.button === 2) {
          // context menu / Delete Bookmark
          handleDeleteBookmark(e, index);
        } else if (e.button === 0) {
          jumpToMarker(bookmarks[index]);
        }
      }
    }

    function handleOnMouseMove(e: MouseEvent) {
      if (seekDragging) {
        mouseSeek(e);
      }
      if (dragRef.current) api.current.dragTo(e.clientX);
    }

    // Enables clicking on the bookmark icon.
    function findBookmarkAncestorOrSelf(element: HTMLDivElement): HTMLDivElement {
      const bookmarkElement = element.closest('.bookmark');
      return (bookmarkElement as HTMLDivElement) || element;
    }

    function handleOnMouseUp(e: MouseEvent) {
      seekDragging = false;
      if (dragRef.current) api.current.endDrag(true);
    }

    function handleWheelScroll(e: WheelEvent) {
      if (e.deltaY < 0) {
        if (currentZoom + 1 < ZOOMS.length) setZoom(currentZoom + 1);
      } else if (e.deltaY > 0) {
        if (currentZoom - 1 > -1) setZoom(currentZoom - 1);
      }
    }

    document.addEventListener('keydown', handleOnKeyDown);
    document.addEventListener('mousedown', handleOnMouseDown);
    document.addEventListener('mousemove', handleOnMouseMove);
    document.addEventListener('mouseup', handleOnMouseUp);
    document.addEventListener('wheel', handleWheelScroll);

    return () => {
      document.removeEventListener('keydown', handleOnKeyDown);
      document.removeEventListener('mousedown', handleOnMouseDown);
      document.removeEventListener('mousemove', handleOnMouseMove);
      document.removeEventListener('mouseup', handleOnMouseUp);
      document.removeEventListener('wheel', handleWheelScroll);
    };
  }, [bookmarks, contextMenuCtx, currentZoom, modalCtx?.isOpen]);

  // another video: nothing of the last one is kept on the timeline
  useEffect(() => {
    shown.current = -1;
    editable.current = false;
    legacyOffered.current = false;
    setDuration(0);
    dragRef.current = null;
    setDrag(null);
    setSelectedId(null);
    setSelectedBookmarkId(null);
    setBookmarks([]);
    setNotice(null);
    lastEdit.current = null;
    apply(EMPTY_EDITOR);
  }, [current?.id]);

  // what the draft holds is put on the timeline when it is read (and when the user takes the saved one over theirs)
  useEffect(() => {
    if (!hasId || draft.status !== 'ready' || !duration || shown.current === draft.generation) return;
    shown.current = draft.generation;
    // what is read is shown, not edited: nothing goes back to the draft, and there is nothing to undo
    dragRef.current = null;
    setDrag(null);
    lastEdit.current = null;
    apply({ cuts: segmentsToCuts(draft.segments, duration), history: EMPTY_HISTORY });
    editable.current = true;
  }, [draft.generation, draft.status, duration, hasId]);

  // the old draft of this video, by name: moved once, and only when it is this video and no other that it belongs to
  useEffect(() => {
    if (!hasId || !editable.current || shown.current !== draft.generation || legacyOffered.current) return;
    legacyOffered.current = true;
    if (!current || current.fileName !== video || sameName) return;
    const key = `/${video}`;
    const old = readLegacyClips(key);
    if (old) draft.offerLegacy(key, old, duration);
  }, [draft.generation, draft.status, duration, hasId, editor.cuts]);

  useEffect(() => {
    seekBarElement.current!.style.left = `calc(${
      (currentTime / videoElement.current!.duration) * 100
    }% - 3px)`;
    targetSeekElement.current!.style.left = seekBarElement.current!.offsetLeft + 6 + 'px';
    targetSeekElement.current!.scrollIntoView({
      behavior: 'auto',
      block: 'center',
      inline: 'center',
    });
    timelineElement.current!.scrollTop = 0;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [currentZoom]);

  function handleUpload() {
    console.log(`${game} ${video} ${videoType} to upload`);
    var thumb = `${folder}/${game}/.thumbs/${video}`;
    thumb = current?.thumbUrl ?? (thumb.substr(0, thumb.lastIndexOf('.')) + '.jpg' || thumb + '.jpg');

    modalCtx?.setData({
      title: 'Upload',
      context: <UploadModal video={video} game={game} thumb={thumb} makePublic={true} />,
      cancel: true,
    });
    modalCtx?.setOpen(true);
  }

  // the export is the host's: it is given the id of this video (a reference too: it is only read) and the segments in seconds,
  // and it publishes in the library. Nothing is written about the source from here
  function handleSaveClips() {
    if (isActive(exporting.state)) return;
    draft.flush();
    const total = durationNow();
    exporting.start(cutsToSegments(editorRef.current.cuts, total), audio.exportTracks);
  }

  // One audio track as a file: by the cuts there are, or else the whole video. The length of the whole comes from the host's probe,
  // then from the player; a track that says its own length is the last resort. With none of them known nothing is sent, because a
  // cut from 0 to an invented end would be a wrong file. The host names the file and keeps it in the library's Exports folder
  function handleExtractTrack(index: number) {
    if (isActive(exporting.state) || !streams.streams.some((s) => s.index === index)) return;
    draft.flush();
    const total = durationNow() || streams.durationSec || 0;
    const cutList = editorRef.current.cuts;
    let segments: ExportSegment[] = cutList.length > 0 ? cutsToSegments(cutList, total) : [];
    if (cutList.length === 0) {
      const whole = streams.durationSec || durationNow() || streams.streams.find((s) => s.index === index)?.durationSec || 0;
      if (!(whole > 0)) return exporting.fail('audio', 'unknown_duration');
      segments = [{ start: 0, end: whole }];
    } else if (!(total > 0)) {
      return exporting.fail('audio', 'unknown_duration');
    }
    exporting.startAudio(segments, index, audioFormat);
  }

  function handlePlayClips() {
    const currentCuts = editorRef.current.cuts;
    if (videoElement.current && currentCuts.length > 0) {
      if (playbackClips === -1) {
        setPlaybackClips(0);
        videoElement.current.currentTime = currentCuts[0].start + 0.0001;
        videoElement.current.play();
      } else {
        videoElement.current.pause();
      }
    }
  }

  // Bookmark times are percentages of the video's duration while on screen, but
  // are stored in the video's .metadata file in seconds.
  function saveBookmarks(newBookmarks: BookmarkInterface[]) {
    if (external) return;
    setBookmarks(newBookmarks);
    const length = durationNow();
    if (!length) return;
    postMessage('UpdateBookmarks', {
      videoPath: `/${game}/${video}`,
      merge: false,
      bookmarks: newBookmarks.map((b) => ({
        type: b.type,
        time: (b.time / 100) * length,
        // kept so editing the markers does not forget which ones the automatic highlights placed
        source: b.source,
        eventId: b.eventId,
        label: b.label,
      })),
    });
  }

  function handleAddBookmark() {
    if (external) return;
    if (seekWindowElement.current && seekBarElement.current) {
      const length = durationNow();
      if (!length) return;
      let time = (currentTime / length) * 100;
      let newBookmarks = bookmarks.slice();
      const id = Date.now() * 1000 + (++markerSerial % 1000);
      newBookmarks.push({ id, type: BookmarkType.Manual, time });
      saveBookmarks(newBookmarks);
      setSelectedBookmarkId(id);
    }
  }

  function handleDeleteBookmark(e: MouseEvent, index: number) {
    if (external) return;
    contextMenuCtx?.setItems([
      {
        name: 'Delete',
        onClick: () => {
          let newBookmarks = bookmarks.slice();

          if (videoElement.current) newBookmarks.splice(index, 1);

          saveBookmarks(newBookmarks);
        },
      },
    ]);
    contextMenuCtx?.setPosition({ x: e.pageX, y: e.pageY });
  }

  function moveAndLabelMarker(time: number, label: string): boolean {
    if (!selectedBookmark || external) return false;
    const length = durationNow();
    if (!isFinite(time) || !length || time < 0 || time > length || label.length > 80) return false;
    const next = bookmarks.map((bookmark) => bookmark.id === selectedBookmark.id
      ? { ...bookmark, time: (time / length) * 100, label: label || undefined }
      : bookmark);
    saveBookmarks(next);
    return true;
  }

  function nudgeMarker(bookmark: BookmarkInterface, seconds: number) {
    const length = durationNow();
    if (external || !length) return;
    const time = Math.min(length, Math.max(0, (bookmark.time / 100) * length + seconds));
    saveBookmarks(bookmarks.map((b) => (b.id === bookmark.id ? { ...b, time: (Math.round(time * 1000) / 1000 / length) * 100 } : b)));
    setSelectedBookmarkId(bookmark.id);
  }

  function jumpToMarker(bookmark: BookmarkInterface | null) {
    if (!bookmark || !videoElement.current) return;
    const time = (bookmark.time / 100) * durationNow();
    videoElement.current.currentTime = time;
    setCurrentTime(time);
    setSelectedBookmarkId(bookmark.id);
  }

  function jumpRelativeMarker(direction: -1 | 1) {
    if (bookmarks.length === 0) return;
    const ordered = [...bookmarks].sort((a, b) => a.time - b.time);
    const here = (videoElement.current?.currentTime ?? currentTime) / durationNow() * 100;
    const target = direction < 0
      ? [...ordered].reverse().find((b) => b.time < here - 0.001) ?? ordered[0]
      : ordered.find((b) => b.time > here + 0.001) ?? ordered[ordered.length - 1];
    jumpToMarker(target);
  }

  function cutAroundMarker() {
    if (!selectedBookmark || !editing()) return;
    const at = (selectedBookmark.time / 100) * durationNow();
    const added = addCutAround(editorRef.current.cuts, at, durationNow());
    if (!added) return setNotice(t('markerCutNoRoom'));
    commit(added.cuts);
    setSelectedId(added.id);
  }

  function handlePlaybackRate(rate: number) {
    videoElement.current!.playbackRate = rate;
    setPlaybackRate(videoElement.current!.playbackRate);
  }

  function handleVideoLoad(e: SyntheticEvent) {
    let videoMetadata = JSON.parse(localStorage.getItem('videoMetadata') || 'null');

    if (videoElement.current && volumeSliderElement.current) {
      videoElement.current.volume = parseInt(volumeSliderElement.current.value) / 100;
      videoElement.current.play();
    }
    if (videoElement.current?.duration) setDuration(videoElement.current.duration);
    if (!hasId && videoMetadata?.[`/${video}`] && videoElement.current?.duration) {
      lastEdit.current = null;
      apply({ cuts: percentClipsToCuts(videoMetadata[`/${video}`].clips, videoElement.current.duration), history: EMPTY_HISTORY });
    }

    // bookmarks come from the video's .metadata file (in seconds); convert to
    // percentages of the duration for rendering on the timeline
    const metadataBookmarks = current?.metadata?.bookmarks;
    if (metadataBookmarks?.length && videoElement.current?.duration) {
      setBookmarks(
        metadataBookmarks.map((b, i) => ({
          id: Date.now() * 1000 + (++markerSerial % 1000),
          type: b.type,
          time: (b.time / videoElement.current!.duration) * 100,
          source: b.source,
          eventId: b.eventId,
          label: b.label,
        })),
      );
    } else setBookmarks([]);
  }

  function handleVideoPlaying(e: SyntheticEvent) {
    const videoElement = e.target as HTMLVideoElement;
    const cuts = editorRef.current.cuts;
    if (playbackClips !== -1 && cuts) {
      let _playbackClips = playbackClips;
      for (let index = 0; index < cuts.length; index++) {
        const cut = cuts[index];
        if (cut.start < videoElement.currentTime && cut.end > videoElement.currentTime) {
          setPlaybackClips(index);
          _playbackClips = index;
          break;
        }
      }

      if (cuts[_playbackClips] !== undefined) {
        const { start, end } = cuts[_playbackClips];
        if (videoElement.currentTime >= end) {
          if (cuts.length === _playbackClips + 1) {
            videoElement.pause();
          } else {
            setPlaybackClips((value) => value + 1);
            videoElement.currentTime = cuts[_playbackClips + 1].start;
          }
        } else if (videoElement.currentTime < start) {
          videoElement.currentTime = start + 0.0001;
          videoElement.play();
        }
      }
    }
    setCurrentTime(videoElement.currentTime);
    seekBarElement.current!.style.left = `calc(${
      (videoElement.currentTime / videoElement.duration) * 100
    }% - 3px)`;
    targetSeekElement.current!.style.left = seekBarElement.current!.offsetLeft + 6 + 'px';
  }

  function mouseSeek(e: MouseEvent) {
    const time = timeAt(e.clientX);
    if (!isFinite(time) || !videoElement.current) return;
    videoElement.current.currentTime = time;
    seekBarElement.current!.style.left = `calc(${(time / durationNow()) * 100}% - 3px)`;
  }

  return (
    // the video takes what the timeline, the controls and the tools leave, and never less than half: beyond that the page scrolls
    <div className='h-full flex flex-col overflow-y-auto'>
      <div
        className='relative flex flex-1 w-full min-h-[55%] bg-black justify-center cursor-pointer'
        onClick={() => {
          videoElement.current?.paused
            ? videoElement.current?.play()
            : videoElement.current?.pause();
        }}
      >
        <video
          ref={videoElement}
          className='absolute h-full'
          src={current?.mediaUrl ?? `${folder}/${game}/${video}`}
          onLoadedMetadata={handleVideoLoad}
          onTimeUpdate={handleVideoPlaying}
          onPause={() => setPlaybackClips(-1)}
        />
      </div>

      <div className='flex flex-none h-20 grid grid-flow-row'>
        <div
          ref={timelineElement}
          className='w-full h-full overflow-x-scroll overflow-y-hidden bg-gray-400'
        >
          <div
            style={{
              height: '1.1rem',
              width: `calc(${ZOOMS[currentZoom]}% - 12px)`,
            }}
            className='inline-block mx-1.5 grid grid-flow-col bg-gray-400 border-gray-300 border-l-2'
          >
            <div className='border-gray-300 border-r-2'></div>
            <div className='border-gray-300 border-r-2'></div>
            <div className='border-gray-300 border-r-2'></div>
            <div className='border-gray-300 border-r-2'></div>
            <div className='border-gray-300 border-r-2'></div>
            <div className='border-gray-300 border-r-2'></div>
          </div>
          <div
            ref={seekWindowElement}
            style={{
              height: '45px',
              width: `calc(${ZOOMS[currentZoom]}% - 12px)`,
            }}
            className='inline-block mx-1.5 relative bg-gray-300'
          >
            <div
              ref={seekBarElement}
              style={{ width: '6px', left: '-3px' }}
              className='z-30 absolute bg-red-500 rounded-lg h-full cursor-ew-resize'
            />
            {duration > 0 &&
              shownCuts.map((cut, i) => {
                const dragging = drag?.id === cut.id;
                return (
                  <Clip
                    key={cut.id}
                    id={cut.id}
                    start={(cut.start * 100) / duration}
                    duration={((cut.end - cut.start) * 100) / duration}
                    selected={cut.id === selectedId}
                    limited={dragging && drag!.limited}
                    label={`${t('cutLabel')} ${i + 1}: ${sec(cut.start)} – ${sec(cut.end)}`}
                    hint={dragging ? `${sec(cut.start)} – ${sec(cut.end)}` : undefined}
                    keyShortcuts='ArrowLeft ArrowRight Control+ArrowLeft Control+ArrowRight Alt+ArrowLeft Alt+ArrowRight Delete'
                    onFocus={() => setSelectedId(cut.id)}
                  />
                );
              })}

            {bookmarks &&
              bookmarks.map((bookmark, i) => {
                return (
                  <Bookmark
                    key={bookmark.id}
                    ref={(e) => (bookmarksRef.current[i] = e!)}
                    id={bookmark.id}
                    time={bookmark.time}
                    type={bookmark.type}
                    auto={bookmark.source === 'auto'}
                    label={bookmark.label}
                    selected={bookmark.id === selectedBookmarkId}
                    onFocus={() => setSelectedBookmarkId(bookmark.id)}
                    onNudge={external ? undefined : (seconds) => nudgeMarker(bookmark, seconds)}
                  />
                );
              })}
          </div>
          <div
            ref={targetSeekElement}
            style={{ height: 'calc(100%)', width: '6px', left: '3px' }}
            className='relative bg-green-500 rounded-lg h-full cursor-ew-resize'
          />
        </div>
      </div>

      <div data-testid='player-controls' className='flex flex-none grid grid-flow-col'>
        <div className='flex justify-start'>
          <div className='border-2 rounded-b-lg'>
            <button
              title={`${videoElement.current?.paused ? t('playerItem01') : t('playerItem02')}`}
              className='justify-center w-auto h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 focus:outline-none focus:border-blue-300 focus:shadow-outline-blue active:bg-gray-50 active:text-gray-800'
              type='button'
              onClick={() => {
                videoElement.current?.paused
                  ? videoElement.current?.play()
                  : videoElement.current?.pause();
              }}
            >
              {videoElement.current?.paused ? (
                <svg
                  xmlns='http://www.w3.org/2000/svg'
                  width='16'
                  height='16'
                  fill='currentColor'
                  className='align-bottom inline'
                  viewBox='0 0 16 16'
                >
                  <path d='m11.596 8.697-6.363 3.692c-.54.313-1.233-.066-1.233-.697V4.308c0-.63.692-1.01 1.233-.696l6.363 3.692a.802.802 0 0 1 0 1.393z' />
                </svg>
              ) : (
                <svg
                  xmlns='http://www.w3.org/2000/svg'
                  width='16'
                  height='16'
                  fill='currentColor'
                  className='align-bottom inline'
                  viewBox='0 0 16 16'
                >
                  <path d='M5.5 3.5A1.5 1.5 0 0 1 7 5v6a1.5 1.5 0 0 1-3 0V5a1.5 1.5 0 0 1 1.5-1.5zm5 0A1.5 1.5 0 0 1 12 5v6a1.5 1.5 0 0 1-3 0V5a1.5 1.5 0 0 1 1.5-1.5z' />
                </svg>
              )}
            </button>
            <button
              title={t('playerItem03')}
              className='justify-center w-auto h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 focus:outline-none focus:border-blue-300 focus:shadow-outline-blue active:bg-gray-50 active:text-gray-800'
              type='button'
              onClick={() => (videoElement.current!.currentTime -= 5)}
            >
              <svg
                xmlns='http://www.w3.org/2000/svg'
                width='16'
                height='16'
                fill='currentColor'
                className='align-bottom inline'
                viewBox='0 0 16 16'
              >
                <path
                  fillRule='evenodd'
                  d='M8 3a5 5 0 1 1-4.546 2.914.5.5 0 0 0-.908-.417A6 6 0 1 0 8 2v1z'
                />
                <path d='M8 4.466V.534a.25.25 0 0 0-.41-.192L5.23 2.308a.25.25 0 0 0 0 .384l2.36 1.966A.25.25 0 0 0 8 4.466z' />
              </svg>
            </button>
            <div className='relative z-40 inline-block text-left dropdown'>
              <button
                title={t('playerItem04')}
                className='-mt-0.5 mb-0.5 inline-block align-middle w-auto h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 active:bg-gray-50 active:text-gray-800'
                type='button'
                aria-haspopup='true'
                aria-expanded='true'
                aria-controls='headlessui-menu-items-117'
              >
                {formatPlaybackRate(currentPlaybackRate)}
              </button>
              <div className='absolute -top-1/3 opacity-0 invisible dropdown-menu transition-all duration-300 transform'>
                <div
                  className='absolute transform -translate-y-full left-0 w-auto origin-top-left bg-white border border-gray-200 divide-y divide-gray-100 rounded-md shadow-lg outline-none'
                  aria-labelledby='headlessui-menu-button-1'
                  id='headlessui-menu-items-117'
                  role='menu'
                >
                  {PLAYBACK_RATES.map((rate) => (
                    <div
                      key={rate}
                      className='cursor-pointer text-gray-700 flex justify-between w-full px-4 py-2 text-sm leading-5 text-left'
                      onClick={() => handlePlaybackRate(rate)}
                    >
                      {formatPlaybackRate(rate)}
                    </div>
                  ))}
                </div>
              </div>
            </div>
            <div className='relative z-40 inline-block text-left dropdown'>
              <button
                title={t('playerItem05')}
                className='-mt-0.5 mb-0.5 inline-block align-middle w-auto h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 active:bg-gray-50 active:text-gray-800'
                type='button'
                aria-haspopup='true'
                aria-expanded='true'
                aria-controls='headlessui-menu-items-117'
              >
                <svg
                  xmlns='http://www.w3.org/2000/svg'
                  width='16'
                  height='16'
                  fill='currentColor'
                  className='align-bottom inline'
                  viewBox='0 0 16 16'
                >
                  <path d='M11.536 14.01A8.473 8.473 0 0 0 14.026 8a8.473 8.473 0 0 0-2.49-6.01l-.708.707A7.476 7.476 0 0 1 13.025 8c0 2.071-.84 3.946-2.197 5.303l.708.707z' />
                  <path d='M10.121 12.596A6.48 6.48 0 0 0 12.025 8a6.48 6.48 0 0 0-1.904-4.596l-.707.707A5.483 5.483 0 0 1 11.025 8a5.483 5.483 0 0 1-1.61 3.89l.706.706z' />
                  <path d='M8.707 11.182A4.486 4.486 0 0 0 10.025 8a4.486 4.486 0 0 0-1.318-3.182L8 5.525A3.489 3.489 0 0 1 9.025 8 3.49 3.49 0 0 1 8 10.475l.707.707zM6.717 3.55A.5.5 0 0 1 7 4v8a.5.5 0 0 1-.812.39L3.825 10.5H1.5A.5.5 0 0 1 1 10V6a.5.5 0 0 1 .5-.5h2.325l2.363-1.89a.5.5 0 0 1 .529-.06z' />
                </svg>
              </button>
              <div className='absolute -top-1/3 opacity-0 invisible dropdown-menu transition-all duration-300 transform'>
                <div
                  className='absolute transform -translate-y-full left-0 w-auto origin-top-left bg-white border border-gray-200 divide-y divide-gray-100 rounded-md shadow-lg outline-none'
                  aria-labelledby='headlessui-menu-button-1'
                  id='headlessui-menu-items-117'
                  role='menu'
                >
                  <div
                    className='text-gray-700 flex justify-between w-full px-4 py-2 text-sm leading-5 text-left'
                    role='menuitem'
                  >
                    <input
                      ref={volumeSliderElement}
                      type='range'
                      min='0'
                      max='100'
                      step='1'
                      onChange={(e) => {
                        if (videoElement.current) {
                          videoElement.current.volume =
                            parseInt((e.target as HTMLInputElement).value) / 100;
                        }
                      }}
                    />
                  </div>
                </div>
              </div>
            </div>
            <span className='-mt-0.5 mb-0.5 inline-block align-middle w-auto h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 active:bg-gray-50 active:text-gray-800'>
              {`${secondsToHHMMSS(currentTime)} / ${secondsToHHMMSS(
                videoElement.current?.duration || 0,
              )}`}
            </span>
          </div>
        </div>

        <div className='flex justify-center'>
          {cuts.length > 0 && (
            <div className='border-2 rounded-b-lg'>
              <span
                title={`${playbackClips === -1 ? t('playerItem01') : t('playerItem06')} ${t(
                  'playerItem07',
                )}${cuts.length > 1 ? 's' : ''}`}
                className='cursor-pointer -mt-0.5 mb-0.5 inline-block align-middle w-auto h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 active:bg-gray-50 active:text-gray-800'
                onClick={() => handlePlayClips()}
              >
                {playbackClips === -1 ? (
                  <svg
                    xmlns='http://www.w3.org/2000/svg'
                    width='16'
                    height='16'
                    fill='currentColor'
                    className='-mt-0.5 align-center mr-2 inline'
                    viewBox='0 0 16 16'
                  >
                    <path d='M8 15A7 7 0 1 1 8 1a7 7 0 0 1 0 14zm0 1A8 8 0 1 0 8 0a8 8 0 0 0 0 16z' />
                    <path d='M6.271 5.055a.5.5 0 0 1 .52.038l3.5 2.5a.5.5 0 0 1 0 .814l-3.5 2.5A.5.5 0 0 1 6 10.5v-5a.5.5 0 0 1 .271-.445z' />
                  </svg>
                ) : (
                  <svg
                    xmlns='http://www.w3.org/2000/svg'
                    width='16'
                    height='16'
                    fill='currentColor'
                    className='-mt-0.5 align-center mr-2 inline'
                    viewBox='0 0 16 16'
                  >
                    <path d='M8 15A7 7 0 1 1 8 1a7 7 0 0 1 0 14zm0 1A8 8 0 1 0 8 0a8 8 0 0 0 0 16z' />
                    <path d='M5 6.5A1.5 1.5 0 0 1 6.5 5h3A1.5 1.5 0 0 1 11 6.5v3A1.5 1.5 0 0 1 9.5 11h-3A1.5 1.5 0 0 1 5 9.5v-3z' />
                  </svg>
                )}
                {cuts.length} Clip{cuts.length > 1 && 's'}: {secondsToHHMMSS(totalLength(cuts))}
              </span>
              <button
                title={`${t('playerItem08')}${cuts.length > 1 ? 's' : ''}`}
                type='button'
                className='justify-center w-auto h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 focus:outline-none focus:border-blue-300 focus:shadow-outline-blue active:bg-gray-50 active:text-gray-800'
                disabled={isActive(exporting.state)}
                onClick={() => handleSaveClips()}
              >
                <svg
                  xmlns='http://www.w3.org/2000/svg'
                  width='16'
                  height='16'
                  fill='currentColor'
                  className='align-bottom inline'
                  viewBox='0 0 16 16'
                >
                  <path d='M2 1a1 1 0 0 0-1 1v12a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1V2a1 1 0 0 0-1-1H9.5a1 1 0 0 0-1 1v4.5h2a.5.5 0 0 1 .354.854l-2.5 2.5a.5.5 0 0 1-.708 0l-2.5-2.5A.5.5 0 0 1 5.5 6.5h2V2a2 2 0 0 1 2-2H14a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H2a2 2 0 0 1-2-2V2a2 2 0 0 1 2-2h2.5a.5.5 0 0 1 0 1H2z' />
                </svg>
              </button>
            </div>
          )}
        </div>

        <div className='flex justify-end'>
          <div className='border-2 rounded-b-lg bg-white overflow-hidden flex items-center'>
            <button
              title={t('playerItem09')}
              disabled={external}
              className='justify-center w-auto h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 focus:outline-none focus:border-blue-300 focus:shadow-outline-blue active:bg-gray-50 active:text-gray-800'
              type='button'
              onClick={() => handleAddBookmark()}
            >
              <svg
                width='16px'
                height='16px'
                viewBox='0 0 24 24'
                id='magicoon-Filled'
                xmlns='http://www.w3.org/2000/svg'
              >
                <defs></defs>
                <title>{t('playerItem09')}</title>
                <g id='bookmark-Filled'>
                  <path
                    id='bookmark-Filled-2'
                    data-name='bookmark-Filled'
                    d='M19.5,7V20a1.5,1.5,0,0,1-2.354,1.233l-4.863-3.367a.5.5,0,0,0-.57,0L6.854,21.231A1.5,1.5,0,0,1,4.5,20V7A4.505,4.505,0,0,1,9,2.5h6A4.505,4.505,0,0,1,19.5,7Z'
                  />
                </g>
              </svg>
            </button>

            {videoType === 'Clips' && !external ? (
              <button
                title={t('playerItem10')}
                className='justify-center w-auto h-full px-4 py-2 text-sm font-medium leading-5 text-white transition duration-150 ease-in-out bg-blue-400 hover:bg-blue-300 hover:text-gray-700 focus:outline-none focus:border-blue-300 focus:shadow-outline-blue active:bg-gray-50 active:text-gray-800'
                type='button'
                onClick={() => handleUpload()}
              >
                <svg
                  xmlns='http://www.w3.org/2000/svg'
                  width='16'
                  height='16'
                  fill='currentColor'
                  className='align-bottom inline'
                  viewBox='0 0 16 16'
                >
                  <path d='M.5 9.9a.5.5 0 0 1 .5.5v2.5a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-2.5a.5.5 0 0 1 1 0v2.5a2 2 0 0 1-2 2H2a2 2 0 0 1-2-2v-2.5a.5.5 0 0 1 .5-.5z' />
                  <path d='M7.646 1.146a.5.5 0 0 1 .708 0l3 3a.5.5 0 0 1-.708.708L8.5 2.707V11.5a.5.5 0 0 1-1 0V2.707L5.354 4.854a.5.5 0 1 1-.708-.708l3-3z' />
                </svg>
              </button>
            ) : (
              <button
                title={t('playerItem07')}
                className='justify-center w-auto h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 focus:outline-none focus:border-blue-300 focus:shadow-outline-blue active:bg-gray-50 active:text-gray-800'
                type='button'
                onClick={addNow}
              >
                <svg
                  xmlns='http://www.w3.org/2000/svg'
                  width='16'
                  height='16'
                  fill='currentColor'
                  className='align-bottom inline'
                  viewBox='0 0 16 16'
                >
                  <path d='M3.5 3.5c-.614-.884-.074-1.962.858-2.5L8 7.226 11.642 1c.932.538 1.472 1.616.858 2.5L8.81 8.61l1.556 2.661a2.5 2.5 0 1 1-.794.637L8 9.73l-1.572 2.177a2.5 2.5 0 1 1-.794-.637L7.19 8.61 3.5 3.5zm2.5 10a1.5 1.5 0 1 0-3 0 1.5 1.5 0 0 0 3 0zm7 0a1.5 1.5 0 1 0-3 0 1.5 1.5 0 0 0 3 0z' />
                </svg>
              </button>
            )}
            <span
              title={t('playerItem11')}
              className='text-center cursor-pointer -mt-0.5 mb-0.5 inline-block align-middle w-12 h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 active:bg-gray-50 active:text-gray-800'
              onClick={() => {
                if (currentZoom - 1 > -1) setZoom(currentZoom - 1);
              }}
            >
              -
            </span>
            <span className='text-center w-auto h-full flex justify-center items-center px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 active:bg-gray-50 active:text-gray-800'>
              {`${ZOOMS[currentZoom]}%`}
            </span>
            <span
              title={t('playerItem12')}
              className='text-center cursor-pointer -mt-0.5 mb-0.5 inline-block align-middle w-12 h-full px-4 py-2 text-sm font-medium leading-5 text-gray-700 transition duration-150 ease-in-out bg-white hover:bg-gray-200 hover:text-gray-700 active:bg-gray-50 active:text-gray-800'
              onClick={() => {
                if (currentZoom + 1 < ZOOMS.length) setZoom(currentZoom + 1);
              }}
            >
              +
            </span>
          </div>
        </div>
      </div>

      {/* one under the other, below the row of the controls: inside it each would be a column of its own */}
      <div data-testid='player-tools' className='flex flex-none flex-col'>
        <ExportStatus state={exporting.state} onCancel={exporting.cancel} onDismiss={exporting.dismiss} />
        <CutToolbar
          canUndo={editing() && editor.history.past.length > 0}
          canRedo={editing() && editor.history.future.length > 0}
          canSplit={editing() && cutAt(cuts, videoElement.current?.currentTime ?? currentTime, selectedId) != null}
          selected={selectedCut}
          duration={durationNow()}
          notice={notice}
          onUndo={undoNow}
          onRedo={redoNow}
          onSplit={splitNow}
          onDelete={() => deleteNow(selectedId)}
          onBounds={(start, end) => selectedId != null && boundsNow(selectedId, start, end)}
        />
        <MarkerToolbar
          selected={selectedBookmark ? { id: selectedBookmark.id, time: (selectedBookmark.time / 100) * durationNow(), label: selectedBookmark.label } : null}
          duration={durationNow()}
          editable={!external}
          onChange={moveAndLabelMarker}
          onJump={() => jumpToMarker(selectedBookmark)}
          onPrevious={() => jumpRelativeMarker(-1)}
          onNext={() => jumpRelativeMarker(1)}
          onCutAround={cutAroundMarker}
          onDelete={() => {
            if (!selectedBookmark || external) return;
            saveBookmarks(bookmarks.filter((bookmark) => bookmark.id !== selectedBookmark.id));
            setSelectedBookmarkId(null);
          }}
        />
        <DraftStatus
          status={draft.status}
          saveState={draft.saveState}
          conflict={draft.conflict != null}
          onRetry={draft.retry}
          onKeepMine={draft.keepMine}
          onUseHost={draft.useHost}
        />
        <AudioTrackList
          status={streams.status}
          code={streams.code}
          streams={streams.streams}
          selected={audio.selected}
          muted={audio.muted}
          disabled={isActive(exporting.state)}
          onToggle={audio.toggle}
          onAll={audio.selectAll}
          onNone={audio.selectNone}
          onRetry={streams.retry}
          format={audioFormat}
          onFormat={setAudioFormat}
          onExtract={handleExtractTrack}
          cutCount={cuts.length}
          preview={
            current?.id && previewAddress
              ? { track: previewTrack, status: preview.status, code: preview.code, onSelect: (track) => setPreviewPick({ mediaId: current.id, track }), onRetry: preview.retry }
              : undefined
          }
        />
      </div>
    </div>
  );
};

export default Player;
