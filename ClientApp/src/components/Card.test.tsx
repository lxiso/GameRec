import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, useLocation } from 'react-router-dom';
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
vi.mock('../integrations/league', () => ({ useLatestLeagueVersion: () => '1' }));
vi.mock('../integrations/deadlock', () => ({ useDeadlockHeroIcon: () => null }));

import Card from './Card';

const renderCard = (props: any = {}) =>
  render(
    <MemoryRouter>
      <Card game='Rocket League' video='my clip #1.mp4' videoType='Clips' folder='http://srv/media/T' thumb='t.jpg' onChange={() => {}} {...props} />
    </MemoryRouter>,
  );

const pictures = () => Array.from(document.querySelectorAll('img')).map((i) => i.getAttribute('src'));

beforeEach(() => {
  posted.length = 0;
});

describe('the card of a recording', () => {
  it('keeps what it has always offered, by name, and the picture next to the video', () => {
    renderCard();
    expect(screen.getByText('componentsCardItem01')).toBeInTheDocument();
    expect(screen.getByText('componentsCardItem03')).toBeInTheDocument();
    expect(screen.getByText('componentsCardItem04')).toBeInTheDocument();
    expect(screen.queryByText('libraryRemoveFromLibrary')).toBeNull();
    expect(pictures()).toContain('http://srv/media/T/Rocket%20League/.thumbs/t.jpg');

    fireEvent.click(screen.getByText('componentsCardItem03'));
    expect(posted.at(-1)).toEqual({ message: 'Delete', data: { filePaths: ['Rocket League/my clip #1.mp4'] } });
    fireEvent.click(screen.getByText('componentsCardItem02'));
    expect(posted.at(-1)).toEqual({ message: 'ShowInFolder', data: { filePath: 'Rocket League/my clip #1.mp4' } });
  });

  it('opens a folder by id when the library gave one', () => {
    renderCard({ id: 'abc' });
    fireEvent.click(screen.getByText('componentsCardItem02'));
    expect(posted.at(-1)).toEqual({ message: 'LibraryShowInFolder', data: { id: 'abc' } });
  });

  it('links to the player with the id and a name that cannot break the address', () => {
    renderCard({ id: 'abc' });
    const link = document.querySelector('a')!;
    expect(link.getAttribute('href')).toBe('/player/Rocket%20League/my%20clip%20%231.mp4/Clips?id=abc');
  });
});

describe('the card of a file that stays where the user keeps it', () => {
  const reference = { id: 'ref1', external: true, imported: true, mediaUrl: 'http://srv/media/T/.ext/m/ref1/x.mp4', thumbUrl: 'http://srv/media/T/.ext/t/ref1.jpg', folder: '', thumb: '' };

  it('offers to show it and to take it out of the library, and nothing that deletes or writes the file', () => {
    const onRemove = vi.fn();
    renderCard({ ...reference, onRemoveReference: onRemove });

    expect(screen.queryByText('componentsCardItem03')).toBeNull(); // delete
    expect(screen.queryByText('componentsCardItem01')).toBeNull(); // compress writes next to the file
    expect(screen.queryByText('componentsCardItem04')).toBeNull(); // upload
    expect(screen.getByText('componentsCardItem02')).toBeInTheDocument();

    fireEvent.click(screen.getByText('libraryRemoveFromLibrary'));
    expect(onRemove).toHaveBeenCalledTimes(1);
    // nothing is sent from the card itself: the page asks, with a request id, and shows the answer
    expect(posted).toEqual([]);

    fireEvent.click(screen.getByText('componentsCardItem02'));
    expect(posted).toEqual([{ message: 'LibraryShowInFolder', data: { id: 'ref1' } }]);
  });

  it('shows the picture by its address, says it is linked and links to the player by id', () => {
    renderCard(reference);
    expect(pictures()).toContain('http://srv/media/T/.ext/t/ref1.jpg');
    expect(pictures().some((src) => src?.includes('.thumbs'))).toBe(false);
    expect(screen.getByText('libraryLinked')).toBeInTheDocument();
    expect(document.querySelector('a')!.getAttribute('href')).toContain('?id=ref1');
  });

  it('shows only the placeholder while the picture is not made', () => {
    renderCard({ ...reference, thumbUrl: undefined });
    expect(pictures()).toEqual(['video_thumbnail_placeholder.png']);
  });

  it('says imported, not linked, for a copy in the recordings folder, and keeps its menu', () => {
    renderCard({ id: 'copy1', imported: true, external: false });
    expect(screen.getByText('libraryImported')).toBeInTheDocument();
    expect(screen.getByText('componentsCardItem03')).toBeInTheDocument();
    expect(screen.queryByText('libraryRemoveFromLibrary')).toBeNull();
  });
});

describe('the card of what is not there now', () => {
  const states = ['offline', 'missing', 'unreadable'] as const;
  const Where = () => <span data-testid='where'>{useLocation().pathname}</span>;
  const renderWhere = (props: any) =>
    render(
      <MemoryRouter initialEntries={['/clips']}>
        <Card game='G' video='v.mp4' videoType='Clips' folder='http://srv/media/T' thumb='t.jpg' onChange={() => {}} {...props} />
        <Where />
      </MemoryRouter>,
    );

  it.each(states)('says it is %s, with what that means', (state) => {
    renderCard({ id: 'ref1', external: true, imported: true, state });
    expect(screen.getByText(`libraryState_${state}`)).toHaveAttribute('title', `libraryState_${state}_hint`);
  });

  it.each(states)('does not open the player for what is %s, and does not offer what needs the file', (state) => {
    renderWhere({ id: 'ref1', external: true, imported: true, state });
    const link = document.querySelector('a')!;
    expect(link).toHaveAttribute('aria-disabled', 'true');
    // a click that is not turned away would go to the player
    fireEvent.click(link);
    expect(screen.getByTestId('where')).toHaveTextContent('/clips');
    expect(screen.queryByText('componentsCardItem01')).toBeNull();
    expect(screen.queryByText('componentsCardItem02')).toBeNull();
    expect(screen.queryByText('componentsCardItem03')).toBeNull();
    expect(screen.queryByText('componentsCardItem04')).toBeNull();
    // what is left is only to take the reference out of the library
    expect(screen.getByText('libraryRemoveFromLibrary')).toBeInTheDocument();
  });

  it('offers nothing destructive for a file of the library that is not there: there is nothing to delete', () => {
    renderWhere({ id: 'local1', state: 'missing' });
    expect(screen.queryByText('componentsCardItem03')).toBeNull();
    expect(screen.queryByText('libraryRemoveFromLibrary')).toBeNull();
    fireEvent.click(document.querySelector('a')!);
    expect(screen.getByTestId('where')).toHaveTextContent('/clips');
    expect(posted).toEqual([]);
  });

  it('has no badge and opens normally when it is there', () => {
    renderWhere({ id: 'ref1', external: true, imported: true });
    expect(screen.queryByText(/libraryState_/)).toBeNull();
    expect(document.querySelector('a')).not.toHaveAttribute('aria-disabled');
    fireEvent.click(document.querySelector('a')!);
    expect(screen.getByTestId('where')).toHaveTextContent('/player/G/v.mp4/Clips');
  });
});
