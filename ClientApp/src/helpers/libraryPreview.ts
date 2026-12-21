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
// <the media base of this video>/.pv/<previewId>.m4a (the base is the part of the video's own address up to the token). Anything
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

// Where the host serves the media of this run from (http://host:port/media/<token>), taken from the address of the video itself.
// null when the video has no such address: then there is nothing the page could trust, and no preview
export function previewBase(mediaUrl: string | null | undefined, folder: string | null | undefined): string | null {
  for (const source of [mediaUrl, folder]) {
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
    const audio = new Audio();
    audio.preload = 'auto';
    const originalMuted = v.muted;
    v.muted = true;

    let win: Win | null = null;
    let loaded = false;
    let audioPlaying = false;
    let pending: { requestId: string; startSec: number; timer: ReturnType<typeof setTimeout> } | null = null;
    let lastRequestAt = 0;
    let askedNext = false;
    let stale = 0;
    let needSeek = false;
    let timer: ReturnType<typeof setTimeout> | null = null;
    let dead = false;

    const publish = (status: PreviewStatus, code: string | null = null) => {
      if (!dead || status === 'failed') setState((prev) => (prev.status === status && prev.code === code ? prev : { status, code }));
    };
    const covers = (t: number) => !!win && t >= win.start - 0.05 && t < win.start + win.dur - END_MARGIN_SEC;

    function stopAudio() {
      if (!audioPlaying) return;
      audioPlaying = false;
      audio.pause();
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
      if (dead || !win || !loaded) return;
      const target = v!.currentTime - win.start;
      audio.playbackRate = v!.playbackRate;
      audio.volume = Math.min(1, Math.max(0, v!.volume));
      audio.muted = originalMuted;
      if (force || Math.abs(audio.currentTime - target) > DRIFT_SEC) audio.currentTime = target;
      const shouldPlay = !v!.paused && !v!.ended && !v!.seeking;
      if (shouldPlay && !audioPlaying) {
        audioPlaying = true;
        Promise.resolve(audio.play()).catch((e) => {
          audioPlaying = false;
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
      if (win && covers(t)) {
        publish(loaded ? 'ready' : 'preparing');
        sync(force);
        const end = win.start + win.dur;
        const more = end < (isFinite(v!.duration) ? v!.duration : Infinity) - 1;
        if (!v!.paused && !pending && !askedNext && end - t <= PREVIEW_APPROACH_SEC && more) {
          askedNext = true;
          request(t);
        }
        return;
      }
      stopAudio();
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
      const t = v!.currentTime;
      if (!(t >= next.start - 0.05 && t < next.start + next.dur - END_MARGIN_SEC)) {
        // the video went on past it, or back before it
        stale += 1;
        if (stale > MAX_STALE_REPLIES) return fail('window_missed');
        return evaluate();
      }
      stale = 0;
      stopAudio();
      win = next;
      loaded = false;
      askedNext = false;
      audio.src = next.url;
      evaluate(true);
    };

    const onLoaded = () => {
      if (dead || !win) return;
      loaded = true;
      evaluate(true);
    };
    const onAudioEnded = () => {
      audioPlaying = false;
      evaluate();
    };
    const onAudioError = () => fail('playback_error');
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
    audio.addEventListener('loadedmetadata', onLoaded);
    audio.addEventListener('ended', onAudioEnded);
    audio.addEventListener('error', onAudioError);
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
      audio.removeEventListener('loadedmetadata', onLoaded);
      audio.removeEventListener('ended', onAudioEnded);
      audio.removeEventListener('error', onAudioError);
      audio.pause();
      audio.removeAttribute('src');
      try {
        audio.load();
      } catch {
        // nothing to release
      }
      if (!wasDead) v.muted = originalMuted;
    };
  }, [video, mediaId, base, track, attempt]);

  const retry = useCallback(() => setAttempt((n) => n + 1), []);
  return { ...(track == null || !mediaId || !base ? OFF : state), retry };
}
