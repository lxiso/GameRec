import { useEffect, useRef } from 'react';

// The music in the preview: it plays from its beginning under the whole montage, again and again, and fades at the end, as the
// exported file has it. The montage is the clock: the music goes to where the preview is when it starts, or jumps

const DRIFT_SEC = 0.4;
const FADE_SEC = 2;

export function useMusicPlayback(url: string | null, volume: number, preview: { playing: boolean; position: number; total: number }) {
  const audio = useRef<HTMLAudioElement | null>(null);
  const { playing, position, total } = preview;

  useEffect(() => {
    if (!url) return;
    const el = new Audio(url);
    el.loop = true;
    el.preload = 'auto';
    audio.current = el;
    return () => {
      el.pause();
      el.removeAttribute('src');
      audio.current = null;
    };
  }, [url]);

  useEffect(() => {
    const el = audio.current;
    if (!el) return;
    if (!playing) {
      el.pause();
      return;
    }
    const wanted = el.duration > 0 && isFinite(el.duration) ? position % el.duration : position;
    // across the end of the song the two are a whole song apart, and right
    const apart = Math.abs(el.currentTime - wanted);
    if (apart > DRIFT_SEC && !(el.duration - apart < DRIFT_SEC)) el.currentTime = wanted;
    const fade = Math.min(FADE_SEC, total / 2);
    el.volume = Math.min(1, volume) * Math.min(1, Math.max(0, fade > 0 ? (total - position) / fade : 1));
    // a file that cannot be played leaves the preview without music, not without a preview
    if (el.paused) el.play()?.catch?.(() => undefined);
  }, [url, playing, position, total, volume]);
}
