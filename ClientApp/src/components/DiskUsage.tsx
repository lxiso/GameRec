import React from 'react';
import { useTranslation } from 'react-i18next';

import type { RootOverview } from '../helpers/libraryStorage';
import { formatBytes } from '../helpers/utils';

// the oldest recordings start to go when the disk is this full (PressurePercent in Classes/Library/RetentionPlanner.cs)
const CLEANUP_PERCENT = 90;

interface Props {
  roots: RootOverview[] | undefined;
  // whether the user turned the cleanup on
  cleanup: boolean;
}

// how full the disk of the recordings is, and where the cleanup starts
export const DiskUsage: React.FC<Props> = ({ roots, cleanup }) => {
  const { t } = useTranslation();
  const root = roots?.find((r) => r.kind.toLowerCase() === 'library') ?? roots?.[0];
  if (!root || !root.known || !(root.volumeTotal > 0)) return null;
  const used = Math.min(
    100,
    Math.max(0, Math.round((1 - root.volumeFree / root.volumeTotal) * 100)),
  );
  const drive = /^[A-Za-z]:/.exec(root.path ?? '')?.[0].toUpperCase();

  return (
    <div className='flex flex-col gap-2 text-[13px]'>
      <div className='flex justify-between gap-2'>
        <span>{drive ? t('libraryDiskNamed', { name: drive }) : t('libraryDisk')}</span>
        <span className='text-muted'>{t('libraryDiskUsed', { percent: used })}</span>
      </div>
      <div className='relative h-1.5 rounded-full bg-pressed' aria-hidden>
        <div className='h-full rounded-full bg-muted' style={{ width: `${used}%` }} />
        {cleanup && (
          <div
            className='absolute -top-[3px] h-3 w-0.5 bg-warn'
            style={{ left: `${CLEANUP_PERCENT}%` }}
          />
        )}
      </div>
      <div className='text-xs text-muted'>
        {t('libraryDiskFree', { size: formatBytes(root.volumeFree) })}
        {cleanup && <div>{t('libraryCleanupAt', { percent: CLEANUP_PERCENT })}</div>}
      </div>
    </div>
  );
};

export default DiskUsage;
