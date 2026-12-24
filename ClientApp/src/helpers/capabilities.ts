import { useEffect, useState } from 'react';
import { addEventListener, postMessage, removeEventListener } from './messenger';
import type { LibraryCapabilities } from './libraryImport';

export type ExposureState = 'Verified' | 'Unverified' | 'NeedsProbe' | 'Blocked';

export interface Option {
  value: number;
  state: ExposureState;
  reason?: string | null;
  selectable: boolean;
}

// what the backend says this machine and this scope can offer (Classes/Services/CapabilityApi.cs). The
// page offers nothing that is not in here
export interface Capabilities {
  game: string | null;
  platform: 'windows' | 'linux';
  hook: { running: boolean; error?: string | null };
  sourceModes: { mode: string; selectable: boolean; reason?: string | null }[];
  resolutions: Option[];
  frameRates: Option[];
  presets: { id: string; resolution: number; fps: number; bitRate: number; state: ExposureState; selectable: boolean }[];
  buffer: {
    maxTimeSec: number;
    maxSizeMb: number;
    capacitySec: number;
    uncertain: boolean;
    promisesLongestClip: boolean;
    warnings: string[];
  };
  warnings: { code: string; field: string; detail?: string | null }[];
  conflicts: {
    kind: string;
    severity: 'Info' | 'Warning' | 'Block';
    actionId: string;
    otherActionId?: string | null;
    chord: string;
    note?: string;
  }[];
  fixedActions: string[];
  // what the library can do here (the import): the page shows only what is confirmed
  library?: LibraryCapabilities;
  features: {
    clipHotkeys: boolean;
    screenshot: boolean;
    sceneSwitch: boolean;
    idleDesktop: boolean;
    windowCapture: boolean;
    backendSelection: boolean;
    // a track for each application (Windows, experimental)
    appAudio?: boolean;
    hdr: boolean;
  };
}

// asks for the capabilities of a scope ('global' or a game title) and keeps them while the page is open.
// `refreshKey` asks again (the settings changed)
export function useCapabilities(scope: string, refreshKey?: unknown): Capabilities | undefined {
  const [capabilities, setCapabilities] = useState<Capabilities>();

  useEffect(() => {
    const handler = (event: Event) => {
      const data = (event as Webview2Event).data;
      if (data?.message !== 'Capabilities') return;
      try {
        const parsed = JSON.parse(data.data) as Capabilities;
        if ((parsed.game ?? 'global') === scope) setCapabilities(parsed);
      } catch (e) {
        console.error('bad capabilities message', e);
      }
    };
    addEventListener('message', handler);
    postMessage('GetCapabilities', { game: scope });
    return () => removeEventListener('message', handler);
  }, [scope, refreshKey]);

  return capabilities;
}

// "keep what the user already has": an option that is not selectable is still shown when it is the current
// value (an old profile with 144 fps), labelled, so nothing is changed behind the user's back
export function optionLabel(option: Option, unit: string, text: (key: string) => string): string {
  const value = option.value + unit;
  if (option.state === 'Verified') return value;
  if (option.state === 'Unverified') return `${value} (${text('stage2NotVerified')})`;
  return `${value} (${text('stage2NeedsTest')})`;
}

export function visibleOptions(options: Option[] | undefined, current: number): Option[] {
  return (options ?? []).filter((o) => o.selectable || o.value === current);
}
