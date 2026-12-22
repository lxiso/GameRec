import { useCallback, useEffect, useState } from 'react';
import type { TFunction } from 'i18next';
import { addEventListener, postMessage, removeEventListener } from './messenger';
import { newRequestId } from './libraryRelink';

// The audio streams of a media (the host: Classes/Editing/ExportMessages.cs). The interface names the media by its id; the host
// probes the file and answers with what is in it. Nothing here names a file or a folder, and the index of a stream is the one the
// host sent, never one made up from a path or a position in a name.
//
//   MediaStreams {requestId, mediaId} -> MediaStreams {requestId, mediaId, ok, code?, durationSec, hasVideo, streams}
//
// A stream is {index, codec, channels, title, durationSec}; index is the position among the audio streams (0 is the first), which
// is what ExportStart's audioTracks takes. An answer is used only when it is of the request in hand, for the media in hand, and
// well formed: an answer that is not is ignored (when it is of another request) or is a failure (when it is of this one).

export interface AudioStream {
  index: number;
  codec: string | null;
  channels: number | null;
  title: string | null;
  durationSec: number | null;
  // what the recorder sent to the track, when it wrote it down
  kind?: TrackKind | null;
  label?: string | null;
}

export const TRACK_KINDS = ['combined', 'output', 'input', 'application'] as const;
export type TrackKind = (typeof TRACK_KINDS)[number];

// the name of a track: what the recorder says it holds, then the title in the file, then its number
export function trackName(stream: AudioStream, t: TFunction): string {
  if (stream.kind === 'combined') return t('audioTrackCombined');
  // the speakers and the microphone may have one name (both are "Default Device" until the user picks a device)
  if (stream.label && stream.kind === 'output') return t('audioTrackOutput', { name: stream.label });
  if (stream.label && stream.kind === 'input') return t('audioTrackInput', { name: stream.label });
  return stream.label ?? stream.title ?? t('audioTrackN', { n: stream.index + 1 });
}

export type StreamsStatus = 'idle' | 'loading' | 'ready' | 'failed';

export const STREAMS_TIMEOUT_MS = 15_000;
// the host takes no more than this many tracks in a request (ExportCoordinator.MaxTracks)
export const MAX_AUDIO_TRACKS = 64;
// a duration beyond this (about 115 days) is not one a recording has: it is shown as unknown
export const MAX_DURATION_SEC = 10_000_000;

// the others the host may send (unexpected, cancelled) are shown as the general text
export const KNOWN_STREAM_CODES = ['unknown_media', 'unreadable_source', 'no_answer', 'invalid_response'];

export function streamsErrorKey(code: string | null | undefined): string {
  return code && KNOWN_STREAM_CODES.includes(code) ? `audioTracksError_${code}` : 'audioTracksError_other';
}

const clip = (text: string, max: number) => (text.length <= max ? text : text.slice(0, max));
// control characters in a name taken from a file are dropped (the text is only ever drawn, never used as a path)
const clean = (text: string) => text.replace(/[\u0000-\u001f\u007f-\u009f]/g, '').trim();

function text(value: unknown, max: number): string | null {
  if (typeof value !== 'string') return null;
  const out = clip(clean(value), max);
  return out === '' ? null : out;
}

function named(s: Record<string, unknown>): Pick<AudioStream, 'kind' | 'label'> {
  const kind = TRACK_KINDS.find((k) => k === s.kind);
  return kind ? { kind, label: text(s.label, 80) } : {};
}

// The streams of an answer that said ok, or null when they cannot be trusted: not a list, too many, an index that is not a whole
// number, repeated, or outside 0..count-1 (the host refuses a track that does not exist, and two entries of one track cannot be
// told apart). Sorted by index.
export function parseStreams(raw: unknown): AudioStream[] | null {
  if (!Array.isArray(raw) || raw.length > MAX_AUDIO_TRACKS) return null;
  const seen = new Set<number>();
  const out: AudioStream[] = [];
  for (const item of raw) {
    if (!item || typeof item !== 'object') return null;
    const s = item as Record<string, unknown>;
    const index = s.index;
    if (typeof index !== 'number' || !Number.isInteger(index) || index < 0 || index >= raw.length || seen.has(index)) return null;
    seen.add(index);
    const channels = typeof s.channels === 'number' && Number.isInteger(s.channels) && s.channels > 0 && s.channels <= 64 ? s.channels : null;
    const durationSec = typeof s.durationSec === 'number' && isFinite(s.durationSec) && s.durationSec >= 0 && s.durationSec <= MAX_DURATION_SEC ? s.durationSec : null;
    out.push({ index, codec: text(s.codec, 32), channels, title: text(s.title, 80), durationSec, ...named(s) });
  }
  return out.sort((a, b) => a.index - b.index);
}

// What ExportStart carries as audioTracks: undefined when every stream is kept (the host's own default, which also does not depend
// on how many there are), the indexes kept otherwise, and [] when none is (the video has no audio: the host supports it).
// `deselected` are the indexes the user turned off; one that is not a stream of this media is not counted.
export function audioTracksForExport(streams: AudioStream[], deselected: number[]): number[] | undefined {
  const off = new Set(deselected);
  const kept = streams.filter((s) => !off.has(s.index)).map((s) => s.index);
  return kept.length === streams.length ? undefined : kept;
}

export interface MediaStreamsState {
  status: StreamsStatus;
  code: string | null;
  streams: AudioStream[];
  durationSec: number | null;
  hasVideo: boolean | null;
  // where the host serves its media from, as it says it (libraryPreview.ts checks it before use)
  mediaBase: string | null;
}

const IDLE: MediaStreamsState = { status: 'idle', code: null, streams: [], durationSec: null, hasVideo: null, mediaBase: null };
const LOADING: MediaStreamsState = { ...IDLE, status: 'loading' };
const failure = (code: string): MediaStreamsState => ({ ...IDLE, status: 'failed', code });

// The audio streams of the media with this id. One request at a time: a new media or a retry makes a new request id, and from then
// on an answer to an older one is not heard. Loads again only when the id changes or the user retries.
export function useMediaStreams(mediaId: string | undefined) {
  const [loaded, setLoaded] = useState<{ mediaId: string | undefined; state: MediaStreamsState }>({ mediaId, state: mediaId ? LOADING : IDLE });
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    if (!mediaId) {
      setLoaded({ mediaId, state: IDLE });
      return;
    }
    const requestId = newRequestId();
    let settled = false;
    const settle = (state: MediaStreamsState) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      setLoaded({ mediaId, state });
    };
    const handler = (event: Event) => {
      const data = (event as Webview2Event).data;
      if (data?.message !== 'MediaStreams' || typeof data?.data !== 'string') return;
      let body: any;
      try {
        body = JSON.parse(data.data);
      } catch {
        return;
      }
      if (!body || typeof body !== 'object' || body.requestId !== requestId || body.mediaId !== mediaId) return;
      if (body.ok !== true) return settle(failure(typeof body.code === 'string' ? body.code : 'unexpected'));
      const streams = parseStreams(body.streams);
      if (!streams) return settle(failure('invalid_response'));
      settle({
        status: 'ready',
        code: null,
        streams,
        durationSec: typeof body.durationSec === 'number' && isFinite(body.durationSec) && body.durationSec >= 0 && body.durationSec <= MAX_DURATION_SEC ? body.durationSec : null,
        hasVideo: typeof body.hasVideo === 'boolean' ? body.hasVideo : null,
        mediaBase: typeof body.mediaBase === 'string' ? body.mediaBase : null,
      });
    };
    const timer = setTimeout(() => settle(failure('no_answer')), STREAMS_TIMEOUT_MS);
    setLoaded({ mediaId, state: LOADING });
    addEventListener('message', handler);
    postMessage('MediaStreams', { requestId, mediaId });
    return () => {
      settled = true;
      clearTimeout(timer);
      removeEventListener('message', handler);
    };
  }, [mediaId, attempt]);

  const retry = useCallback(() => setAttempt((n) => n + 1), []);
  // what was loaded for another media is not this one's, even for the render before the effect runs
  const state = loaded.mediaId === mediaId ? loaded.state : mediaId ? LOADING : IDLE;
  return { ...state, retry };
}

// The tracks the user keeps in a video export: all by default. The choice belongs to one load of the streams (a retry, or another
// media, starts again with all).
export function useAudioSelection(streams: AudioStream[], status: StreamsStatus) {
  const [off, setOff] = useState<{ of: AudioStream[]; indexes: number[] }>({ of: streams, indexes: [] });
  const deselected = off.of === streams ? off.indexes : [];

  const toggle = useCallback(
    (index: number) => {
      setOff((prev) => {
        const current = prev.of === streams ? prev.indexes : [];
        return { of: streams, indexes: current.includes(index) ? current.filter((i) => i !== index) : [...current, index] };
      });
    },
    [streams],
  );
  const selectAll = useCallback(() => setOff({ of: streams, indexes: [] }), [streams]);
  const selectNone = useCallback(() => setOff({ of: streams, indexes: streams.map((s) => s.index) }), [streams]);

  const known = status === 'ready' && streams.length > 0;
  return {
    selected: streams.filter((s) => !deselected.includes(s.index)).map((s) => s.index),
    toggle,
    selectAll,
    selectNone,
    // undefined: the host keeps all. Never set while the streams are not known
    exportTracks: known ? audioTracksForExport(streams, deselected) : undefined,
    muted: known && deselected.length === streams.length,
  };
}
