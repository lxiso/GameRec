import { act, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
const listeners: ((e: Event) => void)[] = [];
vi.mock('./messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data: JSON.parse(JSON.stringify(data ?? null)) }),
  addEventListener: (_: string, handler: (e: Event) => void) => listeners.push(handler),
  removeEventListener: (_: string, handler: (e: Event) => void) => {
    const i = listeners.indexOf(handler);
    if (i >= 0) listeners.splice(i, 1);
  },
}));

import en from '../internationalization/locales/en.json';
import pt from '../internationalization/locales/pt.json';
import { KNOWN_CODES, MAX_PATH_CHARS, PATH_TIMEOUT_MS, PICK_TIMEOUT_MS, errorKey, newRequestId, useLibraryRelink } from './libraryRelink';

const deliver = (body: any, message = 'LibraryRelinkResult') =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });

const sent = (message?: string) => posted.filter((p) => message === undefined || p.message === message);

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
  vi.useFakeTimers();
});
afterEach(() => vi.useRealTimers());

describe('the request ids', () => {
  it('are accepted by the host (1 to 64 of A-Z a-z 0-9 _ -) and are not repeated', () => {
    const ids = new Set(Array.from({ length: 200 }, () => newRequestId()));
    expect(ids.size).toBe(200);
    for (const id of ids) expect(id).toMatch(/^[A-Za-z0-9_-]{1,64}$/);
  });
});

describe('"Locate..." with the dialog of the host', () => {
  it('asks the host to open it, for the video and nothing else', () => {
    const { result } = renderHook(() => useLibraryRelink(true));
    act(() => result.current.locate('m1'));
    const [pick] = sent();
    expect(pick.message).toBe('LibraryRelinkPick');
    expect(pick.data).toEqual({ requestId: expect.stringMatching(/^[A-Za-z0-9_-]{1,64}$/), mediaId: 'm1' });
    expect(result.current.busyId).toBe('m1');
    expect(result.current.asking).toBeNull();
  });

  it('is done when the host says so, and the next one can start', () => {
    const { result } = renderHook(() => useLibraryRelink(true));
    act(() => result.current.locate('m1'));
    deliver({ requestId: sent()[0].data.requestId, mediaId: 'm1', ok: true });
    expect(result.current.outcome).toEqual({ mediaId: 'm1', ok: true });
    expect(result.current.busyId).toBeNull();
    act(() => result.current.locate('m2'));
    expect(sent()).toHaveLength(2);
    // starting a new one clears the old news
    expect(result.current.outcome).toBeNull();
  });

  it('is one at a time: a second click while the host works posts nothing', () => {
    const { result } = renderHook(() => useLibraryRelink(true));
    act(() => result.current.locate('m1'));
    act(() => result.current.locate('m2'));
    act(() => result.current.locate('m1'));
    expect(sent()).toHaveLength(1);
  });

  it('says why when the host refuses, with the other video of a collision', () => {
    const { result } = renderHook(() => useLibraryRelink(true));
    act(() => result.current.locate('m1'));
    deliver({ requestId: sent()[0].data.requestId, mediaId: 'm1', ok: false, code: 'AlreadyInLibrary', otherMediaId: 'm9' });
    expect(result.current.outcome).toMatchObject({ ok: false, code: 'AlreadyInLibrary', otherMediaId: 'm9' });
    expect(result.current.busyId).toBeNull();
  });

  it('is not a failure when the user closes the dialog', () => {
    const { result } = renderHook(() => useLibraryRelink(true));
    act(() => result.current.locate('m1'));
    deliver({ requestId: sent()[0].data.requestId, mediaId: 'm1', ok: false, code: 'PickCancelled' });
    expect(result.current.outcome).toBeNull();
    expect(result.current.busyId).toBeNull();
  });

  it('drops an answer that is not to the request in hand', () => {
    const { result } = renderHook(() => useLibraryRelink(true));
    act(() => result.current.locate('m1'));
    deliver({ requestId: 'other', mediaId: 'm1', ok: true });
    deliver({ mediaId: 'm1', ok: false, code: 'BadRequest' });
    deliver({ requestId: 42, ok: true });
    deliver({ requestId: sent()[0].data.requestId, ok: true }, 'SomethingElse');
    expect(result.current.outcome).toBeNull();
    expect(result.current.busyId).toBe('m1');
  });

  it('does not break on a message that is not JSON', () => {
    const { result } = renderHook(() => useLibraryRelink(true));
    act(() => result.current.locate('m1'));
    const log = vi.spyOn(console, 'error').mockImplementation(() => {});
    act(() => {
      listeners.slice().forEach((l) => l({ data: { message: 'LibraryRelinkResult', data: '{nope' } } as unknown as Event));
    });
    expect(result.current.busyId).toBe('m1');
    log.mockRestore();
  });

  it('gives up waiting after a long time, says so, and ignores the answer that comes after', () => {
    const { result } = renderHook(() => useLibraryRelink(true));
    act(() => result.current.locate('m1'));
    const id = sent()[0].data.requestId;
    act(() => {
      vi.advanceTimersByTime(PICK_TIMEOUT_MS - 1);
    });
    expect(result.current.busyId).toBe('m1');
    act(() => {
      vi.advanceTimersByTime(2);
    });
    expect(result.current.outcome).toMatchObject({ ok: false, code: 'NoAnswer' });
    expect(result.current.busyId).toBeNull();
    deliver({ requestId: id, mediaId: 'm1', ok: true });
    expect(result.current.outcome).toMatchObject({ ok: false, code: 'NoAnswer' });
  });

  it('stops listening and waiting when the page goes away', () => {
    const { result, unmount } = renderHook(() => useLibraryRelink(true));
    act(() => result.current.locate('m1'));
    expect(listeners).toHaveLength(1);
    unmount();
    expect(listeners).toHaveLength(0);
    expect(vi.getTimerCount()).toBe(0);
  });
});

describe('"Locate..." with a typed path (no dialog on this machine)', () => {
  it('opens the field first and posts nothing until a path is sent', () => {
    const { result } = renderHook(() => useLibraryRelink(false));
    act(() => result.current.locate('m1'));
    expect(result.current.asking).toBe('m1');
    expect(sent()).toHaveLength(0);
  });

  it('sends the path as typed, trimmed, with the id of the video', () => {
    const { result } = renderHook(() => useLibraryRelink(false));
    act(() => result.current.locate('m1'));
    act(() => result.current.submit('  /home/me/clips/a.mp4  '));
    expect(sent()).toEqual([{ message: 'LibraryRelink', data: { requestId: expect.any(String), mediaId: 'm1', path: '/home/me/clips/a.mp4' } }]);
    expect(result.current.busyId).toBe('m1');
  });

  it('does not send an empty path or one the host would turn down for its size', () => {
    const { result } = renderHook(() => useLibraryRelink(false));
    act(() => result.current.locate('m1'));
    act(() => result.current.submit('   '));
    expect(result.current.outcome).toMatchObject({ ok: false, code: 'Empty' });
    act(() => result.current.submit('/' + 'a'.repeat(MAX_PATH_CHARS)));
    expect(result.current.outcome).toMatchObject({ ok: false, code: 'PathTooLong' });
    expect(sent()).toHaveLength(0);
    expect(result.current.asking).toBe('m1');
  });

  it('keeps the field open with the reason when the host refuses, and closes it when it is done', () => {
    const { result } = renderHook(() => useLibraryRelink(false));
    act(() => result.current.locate('m1'));
    act(() => result.current.submit('/x/a.mp4'));
    deliver({ requestId: sent()[0].data.requestId, mediaId: 'm1', ok: false, code: 'DifferentContent' });
    expect(result.current.asking).toBe('m1');
    expect(result.current.outcome).toMatchObject({ code: 'DifferentContent' });
    expect(result.current.busyId).toBeNull();

    act(() => result.current.submit('/x/b.mp4'));
    expect(sent()).toHaveLength(2);
    expect(result.current.outcome).toBeNull();
    deliver({ requestId: sent()[1].data.requestId, mediaId: 'm1', ok: true });
    expect(result.current.asking).toBeNull();
    expect(result.current.outcome).toMatchObject({ ok: true });
  });

  it('cannot be closed while the host is checking the file, and can be closed after', () => {
    const { result } = renderHook(() => useLibraryRelink(false));
    act(() => result.current.locate('m1'));
    act(() => result.current.submit('/x/a.mp4'));
    act(() => result.current.cancel());
    expect(result.current.asking).toBe('m1');
    deliver({ requestId: sent()[0].data.requestId, mediaId: 'm1', ok: false, code: 'NotFound' });
    act(() => result.current.cancel());
    expect(result.current.asking).toBeNull();
    expect(result.current.outcome).toBeNull();
  });

  it('sends nothing when no field is open, and the same path is not sent twice while it waits', () => {
    const { result } = renderHook(() => useLibraryRelink(false));
    act(() => result.current.submit('/x/a.mp4'));
    expect(sent()).toHaveLength(0);
    act(() => result.current.locate('m1'));
    act(() => result.current.submit('/x/a.mp4'));
    act(() => result.current.submit('/x/a.mp4'));
    expect(sent()).toHaveLength(1);
  });

  it('times out sooner than a dialog does', () => {
    expect(PATH_TIMEOUT_MS).toBeLessThan(PICK_TIMEOUT_MS);
    const { result } = renderHook(() => useLibraryRelink(false));
    act(() => result.current.locate('m1'));
    act(() => result.current.submit('/x/a.mp4'));
    act(() => {
      vi.advanceTimersByTime(PATH_TIMEOUT_MS + 1);
    });
    expect(result.current.outcome).toMatchObject({ code: 'NoAnswer' });
    expect(result.current.asking).toBe('m1');
  });
});

describe('the sentences for what the host says', () => {
  it('exist in English and Portuguese for every code the page knows, and for the rest', () => {
    for (const code of [...KNOWN_CODES, null, undefined, 'SomethingNew']) {
      const key = errorKey(code);
      expect((en as any).translation[key], key).toBeTruthy();
      expect((pt as any).translation[key], key).toBeTruthy();
    }
    expect(errorKey('SomethingNew')).toBe('libraryRelinkError_other');
    for (const key of ['libraryRelinkAction', 'libraryRelinkTitle', 'libraryRelinkIntro', 'libraryRelinkPathLabel', 'libraryRelinkSubmit', 'libraryRelinkCancel', 'libraryRelinkDismiss', 'libraryRelinkWorking', 'libraryRelinkWaiting', 'libraryRelinkDone']) {
      expect((en as any).translation[key], key).toBeTruthy();
      expect((pt as any).translation[key], key).toBeTruthy();
    }
  });

  it('cover every code the host can answer (ImportRejection, RelinkFailure, and the ones of the messages)', () => {
    const host = [
      'Empty', 'NotAbsolute', 'InvalidName', 'NotFound', 'NotARegularFile', 'Link', 'Extension', 'ZeroSize', 'Unreadable', 'BeingWritten',
      'BeingRecorded', 'InsideLibrary', 'OverlapsLibrary', 'UnknownMedia', 'NotAReference', 'NotMissing', 'RootOffline', 'DifferentContent',
      'NoFingerprint', 'AlreadyInLibrary', 'SourceChanged', 'Busy', 'JournalFailed', 'PickFailed', 'PickerUnavailable', 'PathTooLong',
      'TooLarge', 'BadRequest', 'Unexpected',
    ];
    for (const code of host) expect(KNOWN_CODES, code).toContain(code);
  });
});
