import { fireEvent, render, screen } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';

const posted: { message: string; data: any }[] = [];
vi.mock('../../helpers/messenger', () => ({
  postMessage: (message: string, data?: any) => posted.push({ message, data }),
}));
vi.mock('../../internationalization/i18n', () => ({
  languages: [{ code: 'en', name: 'English' }],
}));
vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string) => key }),
}));

import { General } from './General';

const LOOK = 'settingsGeneralItem17';
const UPDATE = 'settingsGeneralItem18';

describe('the update button', () => {
  beforeEach(() => {
    posted.length = 0;
  });

  // only the button that says it updates may install something
  it.each([
    ['up to date', '1.0.0', '1.0.0', LOOK, 'false'],
    ['not known yet', '1.0.0', 'Unknown', LOOK, 'false'],
    ['a newer version', '1.0.0', '1.1.0', UPDATE, 'true'],
  ])('%s', (_, currentVersion, latestVersion, name, data) => {
    const settings = {
      currentVersion,
      latestVersion,
      update: 'prompt',
    } as unknown as GeneralSettings;
    render(<General settings={settings} updateSettings={() => {}} />);
    fireEvent.click(screen.getByRole('button', { name }));
    expect(posted).toEqual([{ message: 'CheckForUpdates', data }]);
  });
});
