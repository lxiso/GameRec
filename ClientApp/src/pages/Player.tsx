import { useTranslation } from 'react-i18next';

import Clip from '../components/Clip';
import { Link, useLocation, useParams } from 'react-router-dom';
import { secondsToHHMMSS } from '../helpers/utils';
import { SyntheticEvent, useContext, useEffect, useRef, useState } from 'react';
import { postMessage } from '../helpers/messenger';
import { AudioFormat, DEFAULT_AUDIO_FORMAT, ExportSegment, isActive, useExport } from '../helpers/libraryExport';
import ExportStatus from '../components/ExportStatus';
import AudioTrackList from '../components/AudioTrackList';
import { useAudioSelection, useMediaStreams } from '../helpers/libraryStreams';
import { previewBase, useAudioPreview } from '../helpers/libraryPreview';
import DraftStatus from '../components/DraftStatus';
import CutList from '../components/CutList';
import MarkerPanel from '../components/MarkerPanel';
import TimeRuler from '../components/TimeRuler';
import { Mark } from '../components/MatchLine';
import { Icon, IconButton } from '../components/Icon';
import { useLibraryMutations } from '../helpers/libraryMutate';
import { gameLabel } from '../helpers/libraryImport';
import { daysAgo } from '../helpers/libraryRows';
import { hasScore } from '../helpers/moments';
import { makeClip } from '../helpers/montage';
import { createProject } from '../helpers/montageSession';
import { montageErrorKey } from './Editor';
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

const VOLUME_KEY = 'playerVolume';

// what a marker of each kind is called
const MARKER_NAMES: Record<BookmarkType, string> = {
  [BookmarkType.Manual]: 'playerItem09',
  [BookmarkType.Kill]: 'settingsHighlightsItem07',
  [BookmarkType.Death]: 'settingsHighlightsItem09',
  [BookmarkType.Assist]: 'settingsHighlightsItem08',
};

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
  const { t, i18n } = useTranslation();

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
  const sideElement = useRef<HTMLElement>(null);
  const [paused, setPaused] = useState(true);
  const mutations = useLibraryMutations();
  // what the user chose here, until the list comes with it
  const [favoritePick, setFavoritePick] = useState<{ id?: string; value: boolean } | null>(null);
  const [opening, setOpening] = useState(false);
  const [openError, setOpenError] = useState<string | null>(null);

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
            // from any free place of the timeline the time can be taken along
            if (element === seekWindowElement.current) {
              mouseSeek(e);
              seekDragging = true;
            }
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
      // the panel at the side scrolls
      if (sideElement.current?.contains(e.target as Node)) return;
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
    setOpenError(null);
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
    // the current time stays in the middle; only the timeline scrolls, not the page
    const view = timelineElement.current!;
    view.scrollLeft = targetSeekElement.current!.offsetLeft - view.offsetLeft - view.clientWidth / 2;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [currentZoom]);

  function handleUpload() {
    console.log(`${game} ${video} ${videoType} to upload`);
    var thumb = `${folder}/${game}/.thumbs/${video}`;
    thumb = current?.thumbUrl ?? (thumb.substr(0, thumb.lastIndexOf('.')) + '.jpg' || thumb + '.jpg');

    modalCtx?.setData({
      title: t('playerItem10'),
      context: <UploadModal video={video} game={game} thumb={thumb} />,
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

  function togglePlay() {
    if (videoElement.current?.paused) videoElement.current.play();
    else videoElement.current?.pause();
  }

  function selectCut(cut: Cut) {
    setSelectedId(cut.id);
    if (!videoElement.current) return;
    videoElement.current.currentTime = cut.start;
    setCurrentTime(cut.start);
  }

  // a project of the editor with the cuts, or with the whole video when there are none
  function openInEditor() {
    const id = current?.id;
    if (!id || opening) return;
    draft.flush();
    const segments = cutsToSegments(editorRef.current.cuts, durationNow());
    const whole = segments.length === 0 ? makeClip(id, durationNow()) : null;
    const clips = whole ? [whole] : segments.map(({ start, end }) => ({ ...makeClip(id, end)!, start, end }));
    if (clips.length === 0) return;
    setOpening(true);
    setOpenError(null);
    createProject(t('editorNewName', { date: new Date().toLocaleDateString(i18n.language) }), clips, (project, code) => {
      setOpening(false);
      if (project) window.location.hash = `/editor/${project}`;
      else setOpenError(t(montageErrorKey(code)));
    });
  }

  const length = durationNow();
  const back = videoType === 'Clips' ? '/clips' : '/';
  const favorite = favoritePick && favoritePick.id === current?.id ? favoritePick.value : current?.favorite === true;
  const markerName = (bookmark: BookmarkInterface) =>
    bookmark.label || t(MARKER_NAMES[bookmark.type] ?? MARKER_NAMES[BookmarkType.Manual]);
  const recorded = current ? new Date(current.date) : null;
  const when = () => {
    if (!recorded || isNaN(recorded.getTime())) return '';
    const hour = recorded.toLocaleTimeString(i18n.language, { hour: '2-digit', minute: '2-digit' });
    const ago = daysAgo(recorded, new Date());
    if (ago === 0) return t('libraryToday', { date: hour });
    if (ago === 1) return t('libraryYesterday', { date: hour });
    return `${recorded.toLocaleDateString(i18n.language)}, ${hour}`;
  };
  const { win, kills, deaths } = current?.metadata ?? {};
  const scored = hasScore(current?.metadata ?? {});
  const score = [
    win == null ? null : t(win ? 'cardWin' : 'cardLoss'),
    scored ? `${kills ?? 0}/${deaths ?? 0}` : null,
  ]
    .filter(Boolean)
    .join(', ');
  const divider = <span aria-hidden className='mx-1 h-6 w-px flex-none bg-line' />;

  return (
    // under the top bar, over the margins the other pages have. In a narrow window the panel goes below and the page scrolls
    <div className='absolute inset-x-0 bottom-0 top-14 flex flex-col overflow-y-auto md:overflow-hidden'>
      <div className='contents md:flex md:min-h-0 md:flex-1'>
        <div
          data-testid='player-video'
          className='relative order-1 h-[45vh] min-w-0 flex-none cursor-pointer bg-black md:order-none md:h-auto md:flex-1'
          onClick={togglePlay}
        >
          <video
            ref={videoElement}
            className='absolute inset-0 h-full w-full object-contain'
            src={current?.mediaUrl ?? `${folder}/${game}/${video}`}
            onLoadedMetadata={handleVideoLoad}
            onTimeUpdate={handleVideoPlaying}
            onPlay={() => setPaused(false)}
            onPause={() => {
              setPaused(true);
              setPlaybackClips(-1);
            }}
          />
        </div>

        <aside
          ref={sideElement}
          data-testid='player-tools'
          aria-label={t('playerSide')}
          className='order-3 flex flex-none flex-col gap-5 bg-panel p-4 md:order-none md:w-[300px] md:overflow-y-auto xl:w-[340px]'
        >
          <header className='flex items-center'>
            <Link
              to={back}
              aria-label={t('playerBack')}
              title={t('playerBack')}
              className='-ml-2 flex h-10 w-10 flex-none items-center justify-center rounded-lg hover:bg-raised'
            >
              <Icon name='back' />
            </Link>
            <div className='min-w-0 flex-1'>
              <h1 className='truncate text-[17px] font-semibold leading-6'>{gameLabel(t, game)}</h1>
              <p className='truncate text-[13px] text-muted'>{[when(), score].filter(Boolean).join('. ')}</p>
            </div>
            {hasId && (
              <IconButton
                icon='star'
                filled={favorite}
                className={favorite ? 'text-warn' : 'text-muted'}
                label={t(favorite ? 'libraryUnfavorite' : 'libraryFavorite')}
                aria-pressed={favorite}
                onClick={() => {
                  setFavoritePick({ id: current!.id, value: !favorite });
                  mutations.mutate(favorite ? 'unfavorite' : 'favorite', [current!.id!]);
                }}
              />
            )}
            {current && (
              <IconButton
                icon='folder'
                className='text-muted'
                label={t('componentsCardItem02')}
                onClick={() =>
                  hasId
                    ? postMessage('LibraryShowInFolder', { id: current.id })
                    : postMessage('ShowInFolder', { filePath: `${game}/${video}` })
                }
              />
            )}
            {videoType === 'Clips' && !external && (
              <IconButton icon='upload' className='text-muted' label={t('playerItem10')} onClick={() => handleUpload()} />
            )}
          </header>

          <DraftStatus
            status={draft.status}
            saveState={draft.saveState}
            conflict={draft.conflict != null}
            onRetry={draft.retry}
            onKeepMine={draft.keepMine}
            onUseHost={draft.useHost}
          />
          <CutList
            cuts={cuts}
            selected={selectedCut}
            duration={length}
            notice={notice}
            playing={playbackClips !== -1}
            onPlay={handlePlayClips}
            onAdd={addNow}
            onSelect={selectCut}
            onDelete={deleteNow}
            onBounds={(start, end) => selectedId != null && boundsNow(selectedId, start, end)}
          />
          <MarkerPanel
            selected={
              selectedBookmark
                ? { id: selectedBookmark.id, time: (selectedBookmark.time / 100) * length, label: selectedBookmark.label }
                : null
            }
            duration={length}
            editable={!external}
            onChange={moveAndLabelMarker}
            onJump={() => jumpToMarker(selectedBookmark)}
            onCutAround={cutAroundMarker}
            onDelete={() => {
              if (!selectedBookmark || external) return;
              saveBookmarks(bookmarks.filter((bookmark) => bookmark.id !== selectedBookmark.id));
              setSelectedBookmarkId(null);
            }}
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
                ? {
                    track: previewTrack,
                    status: preview.status,
                    code: preview.code,
                    onSelect: (track) => setPreviewPick({ mediaId: current.id, track }),
                    onRetry: preview.retry,
                  }
                : undefined
            }
          />

          <div className='-mx-4 -mb-4 mt-auto flex flex-col gap-2 border-t bg-panel p-4 md:sticky md:-bottom-4'>
            <ExportStatus state={exporting.state} onCancel={exporting.cancel} onDismiss={exporting.dismiss} />
            {cuts.length > 0 && (
              <>
                <div className='flex justify-between text-sm'>
                  <span>{t('playerCutTotal')}</span>
                  <span className='font-semibold'>{secondsToHHMMSS(totalLength(cuts))}</span>
                </div>
                <button
                  type='button'
                  title={t('playerItem08')}
                  className='btn btn-accent h-11'
                  disabled={isActive(exporting.state)}
                  onClick={() => handleSaveClips()}
                >
                  {t('playerExport')}
                </button>
              </>
            )}
            {hasId && (
              <button type='button' className='btn h-11' disabled={opening} onClick={openInEditor}>
                {t('playerOpenEditor')}
              </button>
            )}
            {openError && (
              <span role='alert' className='text-[13px] text-danger'>
                {openError}
              </span>
            )}
          </div>
        </aside>
      </div>

      <section aria-label={t('libraryTimeline')} className='order-2 flex flex-none flex-col gap-1 border-t px-4 pb-3 pt-2 md:order-none'>
        <div data-testid='player-controls' className='flex flex-wrap items-center gap-x-1'>
          <IconButton
            icon={paused ? 'play' : 'pause'}
            label={t(paused ? 'playerItem01' : 'playerItem02')}
            onClick={togglePlay}
          />
          <IconButton
            icon='rewind'
            label={t('playerItem03')}
            onClick={() => (videoElement.current!.currentTime -= 5)}
          />
          <span className='px-2 text-base'>
            <span className='font-semibold'>{secondsToHHMMSS(currentTime || 0)}</span>
            <span className='text-muted'> / {secondsToHHMMSS(length || 0)}</span>
          </span>
          <label className='flex items-center gap-2 px-1' title={t('playerItem05')}>
            <Icon name='volume' />
            <input
              ref={volumeSliderElement}
              type='range'
              min='0'
              max='100'
              step='1'
              className='w-20'
              aria-label={t('playerItem05')}
              defaultValue={localStorage.getItem(VOLUME_KEY) ?? 50}
              onChange={(e) => {
                localStorage.setItem(VOLUME_KEY, e.target.value);
                if (videoElement.current) videoElement.current.volume = parseInt(e.target.value) / 100;
              }}
              // the keys go back to the video
              onPointerUp={(e) => e.currentTarget.blur()}
            />
          </label>
          <select
            aria-label={t('playerItem04')}
            title={t('playerItem04')}
            className='h-10 cursor-pointer rounded-lg bg-ground !py-0 !pl-3 text-sm hover:bg-raised'
            value={currentPlaybackRate}
            onChange={(e) => {
              handlePlaybackRate(Number(e.target.value));
              e.target.blur();
            }}
          >
            {PLAYBACK_RATES.map((rate) => (
              <option key={rate} value={rate} className='bg-panel'>
                {formatPlaybackRate(rate)}
              </option>
            ))}
          </select>
          {divider}
          <IconButton
            icon='back'
            label={t('markerPrevious')}
            disabled={bookmarks.length === 0}
            onClick={() => jumpRelativeMarker(-1)}
          />
          {selectedBookmark && (
            <span className='flex min-w-0 items-center gap-2 px-1 text-sm'>
              <svg aria-hidden width='14' height='14' viewBox='0 0 12 12' fill='none' className='flex-none'>
                <Mark type={selectedBookmark.type} />
              </svg>
              <span className='max-w-[14rem] truncate'>
                {t('playerMarkerAt', {
                  name: markerName(selectedBookmark),
                  time: secondsToHHMMSS((selectedBookmark.time / 100) * length || 0),
                })}
              </span>
            </span>
          )}
          <IconButton
            icon='next'
            label={t('markerNext')}
            disabled={bookmarks.length === 0}
            onClick={() => jumpRelativeMarker(1)}
          />
          <div className='ml-auto flex flex-wrap items-center gap-x-1' role='toolbar' aria-label={t('cutToolbar')}>
            <button
              type='button'
              title={t('playerItem09')}
              className='btn btn-quiet h-10 px-3'
              disabled={external}
              onClick={() => handleAddBookmark()}
            >
              <Icon name='mark' size={18} />
              {t('playerMark')}
            </button>
            <button type='button' title={t('playerItem07')} className='btn btn-quiet h-10 px-3' onClick={addNow}>
              <Icon name='cut' size={18} />
              {t('playerNewCut')}
            </button>
            {divider}
            <IconButton
              icon='split'
              label={t('cutSplit')}
              title={`${t('cutSplit')} (S)`}
              aria-keyshortcuts='S'
              disabled={
                !editing() || cutAt(cuts, videoElement.current?.currentTime ?? currentTime, selectedId) == null
              }
              onClick={splitNow}
            />
            <IconButton
              icon='undo'
              label={t('cutUndo')}
              title={`${t('cutUndo')} (Ctrl+Z)`}
              aria-keyshortcuts='Control+Z'
              disabled={!editing() || editor.history.past.length === 0}
              onClick={undoNow}
            />
            <IconButton
              icon='redo'
              label={t('cutRedo')}
              title={`${t('cutRedo')} (Ctrl+Shift+Z)`}
              aria-keyshortcuts='Control+Shift+Z Control+Y'
              disabled={!editing() || editor.history.future.length === 0}
              onClick={redoNow}
            />
            {divider}
            <IconButton
              icon='minus'
              label={t('playerItem11')}
              disabled={currentZoom === 0}
              onClick={() => setZoom(currentZoom - 1)}
            />
            <span className='w-14 text-center text-sm'>{`${ZOOMS[currentZoom]}%`}</span>
            <IconButton
              icon='plus'
              label={t('playerItem12')}
              disabled={currentZoom === ZOOMS.length - 1}
              onClick={() => setZoom(currentZoom + 1)}
            />
          </div>
        </div>

        <div ref={timelineElement} className='overflow-x-auto overflow-y-hidden px-2.5 pb-1'>
          <div style={{ width: `${ZOOMS[currentZoom]}%` }}>
            <TimeRuler duration={length} zoom={ZOOMS[currentZoom]} />
          </div>
          <div
            ref={seekWindowElement}
            style={{ width: `${ZOOMS[currentZoom]}%` }}
            className='relative h-[84px] cursor-pointer'
          >
            <div className='pointer-events-none absolute inset-x-0 bottom-0 top-7 rounded-md bg-panel ring-1 ring-inset ring-line/60' />
            <div ref={seekBarElement} className='absolute z-30 h-full w-1.5 cursor-ew-resize' style={{ left: '-3px' }}>
              <div className='pointer-events-none mx-auto h-full w-0.5 rounded-full bg-ink' />
            </div>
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
                    name={t(MARKER_NAMES[bookmark.type] ?? MARKER_NAMES[BookmarkType.Manual])}
                    selected={bookmark.id === selectedBookmarkId}
                    onFocus={() => setSelectedBookmarkId(bookmark.id)}
                    onNudge={external ? undefined : (seconds) => nudgeMarker(bookmark, seconds)}
                  />
                );
              })}
          </div>
          {/* follows the current time, for the timeline to scroll to it when the zoom changes */}
          <div ref={targetSeekElement} aria-hidden className='relative h-px w-1.5' style={{ left: '3px' }} />
        </div>
      </section>
    </div>
  );
};

export default Player;
