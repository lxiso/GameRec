import { render } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { TimeRuler, rulerStep } from './TimeRuler';

const times = (duration: number, zoom: number) => {
  const { container } = render(<TimeRuler duration={duration} zoom={zoom} />);
  return Array.from(container.querySelectorAll('span')).map((e) => e.textContent);
};

describe('the hours over the timeline', () => {
  it('uses round steps that leave room between them, and closer ones with the zoom', () => {
    expect(rulerStep(60, 100)).toBe(10);
    expect(rulerStep(1258, 100)).toBe(300);
    expect(rulerStep(1258, 500)).toBe(30);
    expect(rulerStep(60, 10000)).toBe(1);
    expect(rulerStep(100000, 100)).toBe(10800);
  });

  it('writes nothing that would go out of the end, and nothing without a duration', () => {
    expect(times(60, 100)).toEqual(['00:00', '00:10', '00:20', '00:30', '00:40', '00:50']);
    expect(times(0, 100)).toEqual([]);
    expect(times(Infinity, 100)).toEqual([]);
  });
});
