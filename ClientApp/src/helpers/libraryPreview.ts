import { RefObject, useCallback, useEffect, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';
import { newRequestId } from './libraryRelink';

// The preview of one audio track while the video plays (the host: Classes/Editing/AudioPreviewMessages.cs). The host makes a short
// window of the track (about a minute, m4a) and answers with where it is served from; an audio element plays it in step with the
// video, which stays the clock: the video is muted while a track is previewed, and every play, pause, seek, rate and volume of the
// video is followed by the audio. The timeline and the cuts are the video's, nothing here moves them.
//
//   AudioPreviewPrepare {requestId, mediaId, trackIndex, startSec} -> AudioPreview {requestId, mediaId, trackIndex, ok, code?,
//                                                                       previewId?, url?, startSec?, durationSec?}
//   AudioPreviewCancel {requestId}                                  -> AudioPreviewCancelAck (not waited for)
//
// An answer is used only when it is of the request in hand, for the media and track in hand, and its address is exactly
// <the media base of this video>/.pv/<previewId>.m4a (the base is the part of the video's own address up to the token, see previewBase). Anything
// else is a failure. Any failure puts the original sound back and stops asking: the user retries (nothing loops by itself).

export const PREVIEW_WINDOW_SEC = 60;
// a window starts a little before the moment asked, so a short step back stays inside it
export const PREVIEW_LEAD_SEC = 2;
// the next window is asked for when this much of the one in hand is left (and the video plays)
export const PREVIEW_APPROACH_SEC = 10;
export const PREVIEW_SEEK_DEBOUNCE_MS = 150;
// two requests of one preview are never closer than this
export const PREVIEW_MIN_GAP_MS = 500;
export const PREVIEW_TIMEOUT_MS = 45_000;
// answers that do not cover the moment of the video, in a row, before the preview gives up
export const MAX_STALE_REPLIES = 3;
const DRIFT_SEC = 0.35;
const END_MARGIN_SEC = 0.25;
const MAX_WINDOW_SEC = 3600;

export type PreviewStatus = 'off' | 'preparing' | 'ready' | 'failed';

export const KNOWN_PREVIEW_CODES = ['unreadable_source', 'process_timed_out', 'no_answer', 'playback_error'];

export function previewErrorKey(code: string | null | undefined): string {
  return code && KNOWN_PREVIEW_CODES.includes(code) ? `audioPreviewError_${code}` : 'audioPreviewError_other';
}

// Where the host serves the media of this run from (http://host:port/media/<token>), taken from the address of the video itself,
// or from what the host said with the streams of the media (hostBase) when the video is opened as a file, as the installed
// application does on Windows. null when there is no such address: then there is nothing the page could trust, and no preview
export function previewBase(mediaUrl: string | null | undefined, folder: string | null | undefined, hostBase?: string | null): string | null {
  for (const source of [mediaUrl, folder, hostBase]) {
    const match = typeof source === 'string' ? /^(https?:\/\/[^/?#\s]+\/media\/[^/?#\s]+)(?:\/|$)/.exec(source) : null;
    if (match) return match[1];
  }
  return null;
}

const ID = /^[0-9a-f]{32}$/;

// the window of an answer that said ok, or null when it cannot be trusted
export function parseWindow(body: any, base: string): { start: number; dur: number; url: string } | null {
  if (typeof body?.previewId !== 'string' || !ID.test(body.previewId)) return null;
  if (body.url !== `${base}/.pv/${body.previewId}.m4a`) return null;
  const { startSec, durationSec } = body;
  if (typeof startSec !== 'number' || !isFinite(startSec) || startSec < 0 || startSec > 10_000_000) return null;
  if (typeof durationSec !== 'number' || !isFinite(durationSec) || durationSec <= 0 || durationSec > MAX_WINDOW_SEC) return null;
  return { start: startSec, dur: durationSec, url: body.url };
}

interface Win {
  start: number;
  dur: number;
  url: string;
}

interface State {
  status: PreviewStatus;
  code: string | null;
}
const OFF: State = { status: 'off', code: null };

export function useAudioPreview(video: RefObject<HTMLVideoElement>, mediaId: string | undefined, base: string | null, track: number | null) {
  const [state, setState] = useState<State>(OFF);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const v = video.current;
    if (!v || !mediaId || !base || track == null) {
      setState(OFF);
      return;
    }
    const originalMuted = v.muted;
    v.muted = true;

    // a window and the element that plays it. The one after it is loaded in an element of its own while this one still plays, so
    // that going from one to the next does not wait for a load
    interface Slot {
      audio: HTMLAudioElement;
      win: Win | null;
      loaded: boolean;
      canPlay: boolean;
      playing: boolean;
      // which play() is the last one: what an older one says when it is refused is not of now
      plays: number;
      release: () => void;
    }
    let slot = makeSlot();
    let spare: Slot | null = null;
    let pending: { requestId: string; startSec: number; timer: ReturnType<typeof setTimeout> } | null = null;
    let lastRequestAt = 0;
    // where the track ends, once a window shorter than asked has told it (a track may be shorter than the video)
    let trackEnd = Infinity;
    let stale = 0;
    let needSeek = false;
    let timer: ReturnType<typeof setTimeout> | null = null;
    let dead = false;

    const publish = (status: PreviewStatus, code: string | null = null) => {
      if (!dead || status === 'failed') setState((prev) => (prev.status === status && prev.code === code ? prev : { status, code }));
    };
    const endOf = (w: Win) => w.start + w.dur;
    const limit = () => Math.min(trackEnd, isFinite(v!.duration) ? v!.duration : Infinity);
    // nothing of the track worth asking for comes after this window
    const isLast = (w: Win) => endOf(w) >= limit() - 1;
    const covers = (w: Win | null, t: number) => !!w && t >= w.start - 0.05 && t < endOf(w) - (isLast(w) ? 0 : END_MARGIN_SEC);
    // the track is over here and the video goes on: silence, which is what the track has
    const isOver = (t: number) => t >= trackEnd || (!!slot.win && isLast(slot.win) && t >= endOf(slot.win));

    function makeSlot(): Slot {
      const audio = new Audio();
      audio.preload = 'auto';
      const onLoaded = () => {
        if (dead || !made.win) return;
        made.loaded = true;
        if (made === spare && covers(made.win, v!.currentTime)) audio.currentTime = v!.currentTime - made.win.start;
        evaluate(made === slot);
      };
      const onCanPlay = () => {
        if (dead || !made.win) return;
        made.canPlay = true;
        if (made === spare) evaluate();
      };
      const onEnded = () => {
        made.playing = false;
        if (made === slot) evaluate();
      };
      const onError = () => fail('playback_error');
      const events: [string, () => void][] = [
        ['loadedmetadata', onLoaded],
        ['canplay', onCanPlay],
        ['ended', onEnded],
        ['error', onError],
      ];
      events.forEach(([name, fn]) => audio.addEventListener(name, fn));
      const made: Slot = {
        audio,
        win: null,
        loaded: false,
        canPlay: false,
        playing: false,
        plays: 0,
        release: () => {
          events.forEach(([name, fn]) => audio.removeEventListener(name, fn));
          made.plays += 1;
          made.playing = false;
          audio.pause();
          audio.removeAttribute('src');
          try {
            audio.load();
          } catch {
            // nothing to release
          }
        },
      };
      return made;
    }

    function load(into: Slot, w: Win) {
      into.win = w;
      into.loaded = false;
      into.canPlay = false;
      into.audio.src = w.url;
    }

    function dropSpare() {
      spare?.release();
      spare = null;
    }

    function promote() {
      const old = slot;
      slot = spare!;
      spare = null;
      old.release();
    }

    function stopAudio() {
      if (!slot.playing) return;
      slot.playing = false;
      slot.plays += 1;
      slot.audio.pause();
    }

    function cancelPending() {
      if (!pending) return;
      clearTimeout(pending.timer);
      const requestId = pending.requestId;
      pending = null;
      postMessage('AudioPreviewCancel', { requestId });
    }

    function schedule(ms: number, seek = false) {
      needSeek = needSeek || seek;
      if (timer) clearTimeout(timer);
      timer = setTimeout(() => {
        timer = null;
        const force = needSeek;
        needSeek = false;
        evaluate(force);
      }, ms);
    }

    // a failure ends the preview: the sound of the video comes back, nothing is asked again
    function fail(code: string) {
      if (dead) return;
      dead = true;
      if (timer) clearTimeout(timer);
      timer = null;
      cancelPending();
      stopAudio();
      dropSpare();
      v!.muted = originalMuted;
      publish('failed', code);
    }

    function request(at: number) {
      cancelPending();
      const requestId = newRequestId();
      const startSec = Math.max(0, Math.floor(at) - PREVIEW_LEAD_SEC);
      lastRequestAt = Date.now();
      pending = { requestId, startSec, timer: setTimeout(() => fail('no_answer'), PREVIEW_TIMEOUT_MS) };
      postMessage('AudioPreviewPrepare', { requestId, mediaId, trackIndex: track, startSec });
    }

    // the audio follows the video: its rate, its volume, its place and whether it plays
    function sync(force: boolean) {
      if (dead || !slot.win || !slot.loaded) return;
      const { audio } = slot;
      const target = v!.currentTime - slot.win.start;
      audio.playbackRate = v!.playbackRate;
      audio.volume = Math.min(1, Math.max(0, v!.volume));
      audio.muted = originalMuted;
      // play() on an element that has ended starts it over from 0: it is left alone until the video goes back
      if (audio.ended && target > audio.currentTime - DRIFT_SEC) return;
      if (force || Math.abs(audio.currentTime - target) > DRIFT_SEC) audio.currentTime = target;
      const shouldPlay = !v!.paused && !v!.ended && !v!.seeking;
      if (shouldPlay && !slot.playing) {
        const mine = slot;
        mine.playing = true;
        const play = ++mine.plays;
        Promise.resolve(audio.play()).catch((e) => {
          if (play !== mine.plays) return;
          mine.playing = false;
          if (e?.name !== 'AbortError') fail('playback_error');
        });
      } else if (!shouldPlay) {
        stopAudio();
      }
    }

    // Where the video is against the window in hand: inside it the audio is synced (and the next window is asked for as the end
    // nears); outside it the audio waits (the video's sound stays off) and a window is asked for, unless one that covers is on its way
    function evaluate(force = false) {
      if (dead) return;
      const t = v!.currentTime;
      if (spare && covers(spare.win, t) && (spare.canPlay || !covers(slot.win, t))) {
        promote();
      }
      if (slot.win && covers(slot.win, t)) {
        publish(slot.loaded ? 'ready' : 'preparing');
        sync(force);
        if (dead) return;
        const end = endOf(slot.win);
        const have = !!spare?.win && spare.win.start <= end - END_MARGIN_SEC && endOf(spare.win) > end;
        const near = end - t <= PREVIEW_APPROACH_SEC && !isLast(slot.win);
        // after an answer that was of no use the next request waits, so that a wrong host is not asked at every timeupdate
        const rested = stale === 0 || Date.now() - lastRequestAt >= PREVIEW_MIN_GAP_MS;
        if (!v!.paused && near && !have && !pending && rested) request(t);
        return;
      }
      stopAudio();
      if (isOver(t)) {
        publish('ready');
        return;
      }
      publish('preparing');
      if (pending && t >= pending.startSec && t < pending.startSec + PREVIEW_WINDOW_SEC - PREVIEW_APPROACH_SEC) return;
      const wait = lastRequestAt + PREVIEW_MIN_GAP_MS - Date.now();
      if (wait > 0) return schedule(wait, force);
      request(t);
    }

    const handler = (event: Event) => {
      if (dead) return;
      const data = (event as Webview2Event).data;
      if (data?.message !== 'AudioPreview' || typeof data?.data !== 'string') return;
      let body: any;
      try {
        body = JSON.parse(data.data);
      } catch {
        return;
      }
      if (!pending || !body || typeof body !== 'object' || body.requestId !== pending.requestId) return;
      if (body.mediaId !== mediaId || body.trackIndex !== track) return fail('invalid_response');
      if (body.ok !== true) return fail(typeof body.code === 'string' ? body.code : 'unexpected');
      const next = parseWindow(body, base);
      if (!next) return fail('invalid_response');
      clearTimeout(pending.timer);
      pending = null;
      // the host cuts a window short only where the track (or the media) ends
      if (next.dur < PREVIEW_WINDOW_SEC - 1) trackEnd = endOf(next);
      const t = v!.currentTime;
      if (covers(slot.win, t)) {
        // the one in hand still plays: this one waits its turn, unless it does not go on from there
        const end = endOf(slot.win!);
        if (next.start <= end - END_MARGIN_SEC && endOf(next) > end) {
          stale = 0;
          dropSpare();
          spare = makeSlot();
          load(spare, next);
        } else {
          stale += 1;
          if (stale > MAX_STALE_REPLIES) return fail('window_missed');
        }
        return evaluate();
      }
      if (!covers(next, t)) {
        // the video went on past it, or back before it
        if (!isOver(t)) stale += 1;
        if (stale > MAX_STALE_REPLIES) return fail('window_missed');
        return evaluate();
      }
      stale = 0;
      stopAudio();
      dropSpare();
      load(slot, next);
      evaluate(true);
    };

    const onSeeking = () => {
      stopAudio();
      schedule(PREVIEW_SEEK_DEBOUNCE_MS, true);
    };
    const onSeeked = () => schedule(PREVIEW_SEEK_DEBOUNCE_MS, true);
    const onFollow = () => evaluate();
    const onHold = () => stopAudio();

    const videoEvents: [string, () => void][] = [
      ['seeking', onSeeking],
      ['seeked', onSeeked],
      ['play', onFollow],
      ['playing', onFollow],
      ['timeupdate', onFollow],
      ['ratechange', onFollow],
      ['volumechange', onFollow],
      ['pause', onHold],
      ['waiting', onHold],
      ['ended', onHold],
    ];
    videoEvents.forEach(([name, fn]) => v.addEventListener(name, fn));
    addEventListener('message', handler);

    setState({ status: 'preparing', code: null });
    evaluate(true);

    return () => {
      const wasDead = dead;
      dead = true;
      if (timer) clearTimeout(timer);
      if (!wasDead) cancelPending();
      removeEventListener('message', handler);
      videoEvents.forEach(([name, fn]) => v.removeEventListener(name, fn));
      dropSpare();
      slot.release();
      if (!wasDead) v.muted = originalMuted;
    };
  }, [video, mediaId, base, track, attempt]);

  const retry = useCallback(() => setAttempt((n) => n + 1), []);
  return { ...(track == null || !mediaId || !base ? OFF : state), retry };
}
