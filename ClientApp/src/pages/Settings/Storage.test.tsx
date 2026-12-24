import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';

vi.mock('../../helpers/messenger', () => ({
  postMessage: () => {},
  addEventListener: () => {},
  removeEventListener: () => {},
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string) => key }),
}));
vi.mock('../../components/RootsPanel', () => ({ default: () => null }));
vi.mock('../../components/StoragePanel', () => ({ default: () => null }));
vi.mock('../../components/DirectoryBrowser', () => ({ default: () => null }));

import Storage from './Storage';

function storage(library?: StorageSettings['library']): StorageSettings {
  return { videoSaveDir: 'C:\\v', tempSaveDir: 'C:\\t', extraVideoSaveDir: [], autoManageSpace: false, manageSpaceLimit: -1, manageTimeLimit: -1, library };
}

const library = (importSettings?: { defaultMode: string; [k: string]: unknown }): StorageSettings['library'] => ({
  trash: { enabled: true, retentionDays: 14, maxSizeGb: -1 },
  retention: { protectAlbumItems: false, includeAutoClips: false, writeGuardMinutes: 10 },
  import: importSettings,
});

const picker = () => screen.getByLabelText('storageImportDefaultMode') as HTMLSelectElement;

describe('default import mode setting', () => {
  it('shows reference when the host has nothing saved', () => {
    render(<Storage settings={storage()} updateSettings={() => {}} />);
    expect(picker().value).toBe('reference');
  });

  it('shows what the host has saved', () => {
    render(<Storage settings={storage(library({ defaultMode: 'copy' }))} updateSettings={() => {}} />);
    expect(picker().value).toBe('copy');
  });

  it('shows copy when the saved settings arrive after the first render', () => {
    const { rerender } = render(<Storage settings={undefined} updateSettings={() => {}} />);
    expect(picker().value).toBe('reference');
    rerender(<Storage settings={storage(library({ defaultMode: 'copy' }))} updateSettings={() => {}} />);
    expect(picker().value).toBe('copy');
  });

  it('keeps the user choice when the same settings are rendered again', () => {
    const settings = storage();
    const { rerender } = render(<Storage settings={settings} updateSettings={() => {}} />);
    fireEvent.change(picker(), { target: { value: 'copy' } });
    rerender(<Storage settings={settings} updateSettings={() => {}} />);
    expect(picker().value).toBe('copy');
  });

  it('follows a later saved value after a local choice', () => {
    const settings = storage();
    const { rerender } = render(<Storage settings={settings} updateSettings={() => {}} />);
    fireEvent.change(picker(), { target: { value: 'copy' } });
    rerender(<Storage settings={storage(library({ defaultMode: 'reference' }))} updateSettings={() => {}} />);
    expect(picker().value).toBe('reference');
  });

  it('shows reference for a value that is neither mode', () => {
    render(<Storage settings={storage(library({ defaultMode: 'move' }))} updateSettings={() => {}} />);
    expect(picker().value).toBe('reference');
  });

  it('offers only reference and copy, never the external media address', () => {
    render(<Storage settings={storage()} updateSettings={() => {}} />);
    expect(Array.from(picker().options).map((o) => o.value)).toEqual(['reference', 'copy']);
    expect(screen.queryByText(/externalMediaUri/i)).toBeNull();
  });

  it('saves the choice through updateSettings and keeps the rest of the import settings', () => {
    const settings = storage(library({ defaultMode: 'reference', externalMediaUri: 'server', copyReserveGb: 2 }));
    let saved: string | undefined;
    const updateSettings = vi.fn(() => (saved = JSON.stringify(settings)));
    render(<Storage settings={settings} updateSettings={updateSettings} />);
    fireEvent.change(picker(), { target: { value: 'copy' } });
    expect(updateSettings).toHaveBeenCalledTimes(1);
    expect(JSON.parse(saved!).library.import).toEqual({ defaultMode: 'copy', externalMediaUri: 'server', copyReserveGb: 2 });
  });

  it('creates the library settings when the host sent none', () => {
    const settings = storage();
    const updateSettings = vi.fn();
    render(<Storage settings={settings} updateSettings={updateSettings} />);
    fireEvent.change(picker(), { target: { value: 'copy' } });
    expect(updateSettings).toHaveBeenCalledTimes(1);
    expect(settings.library?.import?.defaultMode).toBe('copy');
  });

  it('writes reference for a value the list does not have', () => {
    const settings = storage(library({ defaultMode: 'copy' }));
    render(<Storage settings={settings} updateSettings={() => {}} />);
    fireEvent.change(picker(), { target: { value: 'move' } });
    expect(settings.library?.import?.defaultMode).toBe('reference');
  });
});

describe('limits of the automatic cleanup', () => {
  it('shows the saved days and keeps them when the field is only visited', () => {
    const settings = { ...storage(), manageTimeLimit: 30, manageSpaceLimit: 200 };
    const updateSettings = vi.fn();
    render(<Storage settings={settings} updateSettings={updateSettings} />);
    const days = screen.getByRole('spinbutton', { name: 'settingsStorageItem12' }) as HTMLInputElement;
    expect(days.value).toBe('30');
    fireEvent.focus(days);
    fireEvent.blur(days);
    expect(settings.manageTimeLimit).toBe(30);
    expect(updateSettings).not.toHaveBeenCalled();
  });

  it('an empty field is no limit', () => {
    const settings = { ...storage(), manageTimeLimit: 30 };
    render(<Storage settings={settings} updateSettings={() => {}} />);
    const days = screen.getByRole('spinbutton', { name: 'settingsStorageItem12' });
    fireEvent.change(days, { target: { value: '' } });
    fireEvent.blur(days);
    expect(settings.manageTimeLimit).toBe(-1);
  });
});
