import { describe, expect, it } from 'vitest';
import { breakLines } from './montageTitle';

describe('the title', () => {
  it('goes to the next line between words, and a word alone is never cut', () => {
    const width = (s: string) => s.length;
    expect(breakLines('  one two   three four ', 9, width)).toEqual(['one two', 'three', 'four']);
    expect(breakLines('a extraordinarily b', 5, width)).toEqual(['a', 'extraordinarily', 'b']);
  });
});
