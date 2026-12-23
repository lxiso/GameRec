import { act, renderHook } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';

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

import { toEditRows, useLibraryImport } from './libraryImport';

const deliver = (message: string, body: any) =>
  act(() => {
    listeners.slice().forEach((l) => l({ data: { message, data: JSON.stringify(body) } } as unknown as Event));
  });

const plan: any = {
  planId: 'p_1',
  defaultMode: 'reference',
  truncated: false,
  unreadFolders: [],
  ready: 1,
  duplicates: 0,
  rejected: 0,
  rows: [
    {
      path: '/v/a.mp4',
      fileName: 'a.mp4',
      status: 'ready',
      rejection: 'none',
      duplicate: 'none',
      sizeBytes: 10,
      suggestedGame: 'Folder',
      suggestedTitle: 'a',
      capturedAtUtc: '2026-02-03T20:00:01Z',
      needsConfirmation: false,
    },
  ],
};

const commits = () => posted.filter((p) => p.message === 'ImportCommit');

beforeEach(() => {
  posted.length = 0;
  listeners.length = 0;
});

describe('the commit of the import', () => {
  it('is posted once when it is called twice before the render, and the job stays running through a late notice', () => {
    const { result } = renderHook(() => useLibraryImport());
    act(() => result.current.preview(['/v'], true));
    deliver('ImportPlan', plan);
    expect(result.current.phase).toBe('plan');
    const rows = toEditRows(plan);

    act(() => {
      result.current.commit('p_1', 'reference', rows);
      result.current.commit('p_1', 'reference', rows);
    });

    expect(commits()).toHaveLength(1);
    expect(result.current.phase).toBe('running');

    // a notice that is not about the commit says nothing about the job in hand
    deliver('ImportNotice', { code: 'Busy', scope: null });
    expect(result.current.phase).toBe('running');
  });
});
