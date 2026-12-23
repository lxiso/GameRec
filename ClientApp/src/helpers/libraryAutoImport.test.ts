import { describe, expect, it } from 'vitest';
import { autoImportDelta } from './libraryAutoImport';
import en from '../internationalization/locales/en.json';
import pt from '../internationalization/locales/pt.json';

describe('what the watched folders brought in', () => {
  it('takes the first count as where it stands, never as news', () => {
    expect(autoImportDelta(null, { imported: 40, relinked: 2 })).toEqual({ baseline: { imported: 40, relinked: 2 }, news: null });
  });

  it('is news only when a count went up, and the news is how much since the baseline', () => {
    const base = { imported: 4, relinked: 1 };
    expect(autoImportDelta(base, { imported: 4, relinked: 1 }).news).toBeNull();
    expect(autoImportDelta(base, { imported: 6, relinked: 1 })).toEqual({ baseline: base, news: { imported: 2, relinked: 0 } });
    expect(autoImportDelta(base, { imported: 4, relinked: 3 }).news).toEqual({ imported: 0, relinked: 2 });
  });

  it('starts over, with no news, when a count goes down (the host restarted)', () => {
    expect(autoImportDelta({ imported: 9, relinked: 0 }, { imported: 1, relinked: 0 })).toEqual({ baseline: { imported: 1, relinked: 0 }, news: null });
    expect(autoImportDelta({ imported: 9, relinked: 5 }, { imported: 12, relinked: 0 })).toEqual({ baseline: { imported: 12, relinked: 0 }, news: null });
  });
});

describe('the words of what is not there', () => {
  const keys = Object.keys((en as any).translation).filter((k) => /^libraryState_|^libraryMissing/.test(k));

  it('are in English and in Portuguese, with the same placeholders', () => {
    expect(keys.length).toBeGreaterThanOrEqual(11);
    const holes = (text: string) => (text.match(/\{\{\w+\}\}/g) ?? []).sort();
    for (const key of keys) {
      const english = (en as any).translation[key];
      const portuguese = (pt as any).translation[key];
      expect(typeof portuguese, key).toBe('string');
      expect(holes(portuguese), key).toEqual(holes(english));
    }
  });
});
