import { render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';

vi.mock('react-i18next', () => ({
  useTranslation: () => ({
    t: (key: string, o?: any) => (o ? `${key} ${JSON.stringify(o)}` : key),
  }),
}));

import DiskUsage from './DiskUsage';

const root = (over: any = {}) =>
  ({
    id: 'main',
    kind: 'Library',
    state: 'Ok',
    path: 'd:/Videos',
    known: true,
    volumeFree: 25,
    volumeTotal: 100,
    items: 1,
    bytes: 1,
    bytesByKind: {},
    ...over,
  }) as any;

describe('how full the disk is', () => {
  it('speaks of the disk of the recordings, not of a watched folder', () => {
    render(
      <DiskUsage
        cleanup
        roots={[root({ kind: 'External', path: 'E:/x', volumeFree: 90 }), root()]}
      />,
    );
    expect(screen.getByText('libraryDiskNamed {"name":"D:"}')).toBeInTheDocument();
    expect(screen.getByText('libraryDiskUsed {"percent":75}')).toBeInTheDocument();
    expect(screen.getByText('libraryCleanupAt {"percent":90}')).toBeInTheDocument();
  });

  it('does not announce a cleanup that is off, and says nothing of a disk it does not know', () => {
    const { container, rerender } = render(
      <DiskUsage cleanup={false} roots={[root({ path: '/home/me' })]} />,
    );
    expect(screen.getByText('libraryDisk')).toBeInTheDocument();
    expect(screen.queryByText(/libraryCleanupAt/)).toBeNull();
    rerender(<DiskUsage cleanup roots={[root({ known: false })]} />);
    expect(container).toBeEmptyDOMElement();
    rerender(<DiskUsage cleanup roots={undefined} />);
    expect(container).toBeEmptyDOMElement();
  });
});
