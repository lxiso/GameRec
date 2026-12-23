import { useEffect, useRef } from 'react';
import { MontageTitle, frameOf } from './montage';

// The title of a montage, drawn once for both: the preview shows this picture over the video, and the exported file gets it as it
// is (the ffmpeg of the application cannot write text). It has the size of the video that comes out

const MARGIN = 0.06;
const MAX_LINES = 3;

export function breakLines(text: string, width: number, measure: (s: string) => number): string[] {
  const lines: string[] = [];
  for (const word of text.trim().split(/\s+/)) {
    const longer = lines.length ? `${lines[lines.length - 1]} ${word}` : word;
    if (lines.length && measure(longer) <= width) lines[lines.length - 1] = longer;
    else lines.push(word);
  }
  return lines;
}

export function drawTitle(canvas: HTMLCanvasElement, title: MontageTitle, height: number, vertical: boolean): boolean {
  const size = frameOf(height, vertical);
  canvas.width = size.width;
  canvas.height = size.height;
  const g = canvas.getContext('2d');
  if (!g) return false;
  const room = size.width * (1 - 2 * MARGIN);
  const fontOf = (px: number) => `700 ${px}px "Segoe UI", system-ui, sans-serif`;
  const measure = (s: string) => g.measureText(s).width;
  // as large as it can be without taking more than a few lines, or a word leaving the frame
  let px = Math.round(height * 0.09);
  let lines: string[];
  for (;;) {
    g.font = fontOf(px);
    lines = breakLines(title.text, room, measure);
    if ((lines.length <= MAX_LINES && lines.every((l) => measure(l) <= room)) || px <= height * 0.02) break;
    px = Math.floor(px * 0.9);
  }
  const line = px * 1.25;
  const block = line * lines.length;
  const margin = size.height * MARGIN;
  const top = title.place === 'top' ? margin : title.place === 'middle' ? (size.height - block) / 2 : size.height - margin - block;
  g.textAlign = 'center';
  g.textBaseline = 'middle';
  g.lineJoin = 'round';
  g.lineWidth = px * 0.16;
  g.strokeStyle = 'black';
  g.fillStyle = 'white';
  lines.forEach((text, i) => {
    const y = top + line * (i + 0.5);
    // a word that no size could fit is made narrower
    g.strokeText(text, size.width / 2, y, room);
    g.fillText(text, size.width / 2, y, room);
  });
  return true;
}

// the picture as the host takes it; null when it could not be drawn
export function titleImage(title: MontageTitle, height: number, vertical: boolean): string | null {
  const canvas = document.createElement('canvas');
  return drawTitle(canvas, title, height, vertical) ? canvas.toDataURL('image/png').split(',')[1] || null : null;
}

export function useTitleCanvas(title: MontageTitle | null, height: number, vertical: boolean) {
  const canvas = useRef<HTMLCanvasElement>(null);
  const text = title?.text;
  const place = title?.place;
  useEffect(() => {
    if (canvas.current && title) drawTitle(canvas.current, title, height, vertical);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [text, place, height, vertical]);
  return canvas;
}
