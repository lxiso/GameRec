import { describe, expect, it } from 'vitest';
import { conflictsOf, findConflicts, formatChord, hasBlocking, newClipHotkey, normalizeChord } from './hotkeys';

const b = (id: string, ...keys: string[]) => ({ id, keys });

describe('shortcut conflicts', () => {
  it('treats left and right modifiers as the same key and sorts the chord', () => {
    expect(normalizeChord(['RightControl', 'F9'])).toEqual(['Control', 'F9']);
    expect(formatChord(['F9', 'LeftControl'])).toBe('Control+F9');
  });

  it('blocks two actions on the same chord, whichever side of the keyboard', () => {
    const conflicts = findConflicts([b('a', 'LeftControl', 'F10'), b('b', 'RightControl', 'F10')]);
    const dup = conflicts.find((c) => c.kind === 'Duplicate')!;
    expect(dup.severity).toBe('Block');
    expect(hasBlocking(conflicts)).toBe(true);
  });

  it('warns about a chord that is part of another and says which one wins', () => {
    const conflicts = findConflicts([b('plain', 'F9'), b('ctrl', 'LeftControl', 'F9')]);
    const shadow = conflicts.find((c) => c.kind === 'Shadow')!;
    expect(shadow.severity).toBe('Warning');
    expect(shadow.actionId).toBe('ctrl');
    expect(shadow.otherActionId).toBe('plain');
    expect(hasBlocking(conflicts)).toBe(false);
  });

  it('blocks only the chords nobody can have and warns about overlays', () => {
    expect(hasBlocking(findConflicts([b('x', 'LeftAlt', 'F4')]))).toBe(true);
    const overlay = findConflicts([b('x', 'LeftAlt', 'F9')]);
    expect(overlay.some((c) => c.kind === 'Reserved' && c.severity === 'Warning')).toBe(true);
    expect(hasBlocking(overlay)).toBe(false);
  });

  it('says that a single key also reaches the game, but not a chord with a modifier', () => {
    expect(findConflicts([b('shot', 'F12')]).some((c) => c.kind === 'GameReceivesKey')).toBe(true);
    expect(findConflicts([b('shot', 'LeftControl', 'F12')]).some((c) => c.kind === 'GameReceivesKey')).toBe(false);
  });

  it('ignores disabled actions and actions without a key', () => {
    expect(findConflicts([{ id: 'a', keys: ['F10'], disabled: true }, b('b', 'F10'), b('c')])).toHaveLength(1);
  });

  it('finds the conflicts of one action on either side', () => {
    const conflicts = findConflicts([b('a', 'F10'), b('b', 'F10')]);
    expect(conflictsOf(conflicts, 'b').some((c) => c.kind === 'Duplicate')).toBe(true);
  });

  it('gives a new clip shortcut an unused id', () => {
    const first = newClipHotkey([], 30);
    expect(first).toMatchObject({ id: 'clip-30', seconds: 30, keys: [], disabled: false });
    expect(newClipHotkey([first], 30).id).toBe('clip-30-2');
    expect(newClipHotkey([], 0).id).toBe('clip-full');
  });
});
