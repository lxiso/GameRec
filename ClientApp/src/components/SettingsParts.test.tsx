import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { NumberField, Select } from './SettingsParts';

const field = () => screen.getByRole('spinbutton') as HTMLInputElement;
const leaveWith = (value: string) => {
  fireEvent.change(field(), { target: { value } });
  fireEvent.blur(field());
};

describe('number field of the settings', () => {
  it('saves only when it is left, and within the limits', () => {
    const onCommit = vi.fn();
    render(<NumberField label='n' value={5} min={1} max={10} onCommit={onCommit} />);
    fireEvent.change(field(), { target: { value: '99' } });
    expect(onCommit).not.toHaveBeenCalled();
    fireEvent.blur(field());
    expect(onCommit).toHaveBeenLastCalledWith(10);
    leaveWith('0');
    expect(onCommit).toHaveBeenLastCalledWith(1);
  });

  it('does not save what did not change', () => {
    const onCommit = vi.fn();
    render(<NumberField label='n' value={5} min={1} onCommit={onCommit} />);
    fireEvent.blur(field());
    expect(onCommit).not.toHaveBeenCalled();
  });

  it('takes an empty field as no limit only where there can be none', () => {
    const onCommit = vi.fn();
    const { unmount } = render(
      <NumberField label='n' value={5} min={1} noLimit='No limit' onCommit={onCommit} />,
    );
    leaveWith('');
    expect(onCommit).toHaveBeenLastCalledWith(-1);
    unmount();
    render(<NumberField label='n' value={5} min={2} onCommit={onCommit} />);
    leaveWith('');
    expect(onCommit).toHaveBeenLastCalledWith(2);
  });
});

it('a list shows the saved choice even when it is not offered any more', () => {
  render(
    <Select label='s' value='old' options={[{ value: 'new', label: 'New' }]} onChange={() => {}} />,
  );
  expect((screen.getByLabelText('s') as HTMLSelectElement).value).toBe('old');
});
