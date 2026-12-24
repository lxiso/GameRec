import { expect, it } from 'vitest';
import { optionLabel } from './capabilities';

it('puts the unit next to the number, before the note', () => {
  const t = () => 'not verified';
  const option = (state: 'Verified' | 'Unverified') => ({ value: 1080, state, selectable: true });
  expect(optionLabel(option('Verified'), 'p', t)).toBe('1080p');
  expect(optionLabel(option('Unverified'), 'p', t)).toBe('1080p (not verified)');
});
