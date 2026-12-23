import { useEffect, useRef } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';

// what came in by itself from the folders the library watches (RootsState counts it from the start of the run of the host)
export interface AutoImported {
  imported: number;
  relinked: number;
}

// what is news: the first state heard is only where the count stands, never news (the page was just opened, or the host just
// started); a count that goes down is a new run of the host, and also where it stands now; one that goes up is the news
export function autoImportDelta(baseline: AutoImported | null, now: AutoImported): { baseline: AutoImported; news: AutoImported | null } {
  if (baseline === null || now.imported < baseline.imported || now.relinked < baseline.relinked) return { baseline: now, news: null };
  const news = { imported: now.imported - baseline.imported, relinked: now.relinked - baseline.relinked };
  return { baseline, news: news.imported > 0 || news.relinked > 0 ? news : null };
}

// Tells `onNews` of the videos the watched folders brought in since the page was opened. The counts are cumulative: what was
// told is the total since the page opened, so that the same toast (the caller replaces by its id) shows the new total and
// nothing is told twice for the same count. The state is asked for when the page opens, to know where the count stands before
// anything is news
export function useAutoImportNews(onNews: (total: AutoImported) => void, enabled = true) {
  const onNewsRef = useRef(onNews);
  onNewsRef.current = onNews;

  useEffect(() => {
    if (!enabled) return;
    let baseline: AutoImported | null = null;
    let told = { imported: 0, relinked: 0 };
    const handler = (event: Event) => {
      const data = (event as Webview2Event).data;
      if (data?.message !== 'RootsState') return;
      let state: any;
      try {
        state = JSON.parse(data.data);
      } catch (e) {
        console.error('bad folders state', e);
        return;
      }
      if (!state || typeof state !== 'object' || !Array.isArray(state.roots)) return;
      const now = { imported: Number(state.imported) || 0, relinked: Number(state.relinked) || 0 };
      if (baseline !== null && (now.imported < baseline.imported || now.relinked < baseline.relinked)) told = { imported: 0, relinked: 0 };
      const result = autoImportDelta(baseline, now);
      baseline = result.baseline;
      if (result.news === null) return;
      // the total since the page opened; nothing new in it, nothing said
      if (result.news.imported === told.imported && result.news.relinked === told.relinked) return;
      told = result.news;
      onNewsRef.current(result.news);
    };
    addEventListener('message', handler);
    postMessage('RootsList');
    return () => removeEventListener('message', handler);
  }, [enabled]);
}
