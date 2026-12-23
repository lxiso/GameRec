import { fireEvent, render, screen } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
vi.mock('../helpers/messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data: JSON.parse(JSON.stringify(data ?? null)) }),
  addEventListener: () => {},
  removeEventListener: () => {},
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string) => key, i18n: { language: 'en' } }),
}));

import ScreenshotCard from './ScreenshotCard';
import { ModalContext } from '../Contexts';

const opened: any[] = [];
const renderCard = (props: any = {}) =>
  render(
    <ModalContext.Provider value={{ setData: (d: any) => opened.push(d), setOpen: () => {}, isOpen: false, setConfirm: () => {} } as any}>
      <ScreenshotCard game='Rocket League' fileName='shot #1.png' folder='http://srv/media/T' thumb='t.jpg' date='2026-01-01T00:00:00' size={10} onChange={() => {}} {...props} />
    </ModalContext.Provider>,
  );

beforeEach(() => {
  posted.length = 0;
  opened.length = 0;
});

describe('the card of a screenshot that is there', () => {
  it('keeps what it has always done: opens the picture, shows it in its folder, sends it to the trash', () => {
    renderCard();
    expect(screen.queryByText('libraryState_missing')).toBeNull();
    fireEvent.click(screen.getByText('Rocket League'));
    expect(opened).toHaveLength(1);
    fireEvent.click(screen.getByText('componentsCardItem02'));
    expect(posted.at(-1)).toEqual({ message: 'ShowInFolder', data: { filePath: 'Rocket League/shot #1.png' } });
    fireEvent.click(screen.getByText('componentsCardItem03'));
    expect(posted.at(-1)).toEqual({ message: 'Delete', data: { filePaths: ['Rocket League/shot #1.png'] } });
    expect(screen.queryByText('libraryRemoveFromLibrary')).toBeNull();
  });
});

describe('the card of a screenshot that is not there', () => {
  it.each(['missing', 'offline', 'unreadable'])('says it is %s, is not opened and offers nothing that needs the file', (state) => {
    renderCard({ state });
    expect(screen.getByText(`libraryState_${state}`)).toBeInTheDocument();
    fireEvent.click(screen.getByText('Rocket League'));
    expect(opened).toHaveLength(0);
    expect(document.querySelector('[data-state]')?.getAttribute('aria-disabled')).toBe('true');
    expect(screen.queryByText('componentsCardItem02')).toBeNull();
    expect(screen.queryByText('componentsCardItem03')).toBeNull();
    expect(posted).toEqual([]);
  });

  it('can still be selected, and a linked one can only be taken out of the library, never deleted', () => {
    const onChange = vi.fn();
    const onRemoveReference = vi.fn();
    renderCard({ state: 'missing', external: true, onChange, onRemoveReference });
    fireEvent.click(screen.getByRole('checkbox'));
    expect(onChange).toHaveBeenCalled();
    fireEvent.click(screen.getByText('libraryRemoveFromLibrary'));
    expect(onRemoveReference).toHaveBeenCalledTimes(1);
    expect(screen.queryByText('componentsCardItem03')).toBeNull();
    expect(posted).toEqual([]);
  });

  it('draws the picture from where the library fetches it when it says so', () => {
    renderCard({ state: 'offline', external: true, thumbUrl: 'http://srv/media/T/.ext/abc/thumb' });
    expect(Array.from(document.querySelectorAll('img')).map((i) => i.getAttribute('src'))).toContain('http://srv/media/T/.ext/abc/thumb');
  });
});
