// import React from 'react';
// import ReactDOM from 'react-dom';
import { createRoot } from 'react-dom/client';
import './internationalization/i18n';

import './index.css';
import App from './App';

// https://github.com/Microsoft/TypeScript/issues/14975#issuecomment-290995090
// TODO: don't use enums, change this to a type (see ModalIcon for example)
// this is a dumb typescript fix for enums, not sure why but
// if the two lines below aren't here, it will cause runtime issues
enum BookmarkType {
  Manual,
  Kill,
  Death,
  Assist,
}
(window as { BookmarkType?: typeof BookmarkType }).BookmarkType = BookmarkType;

declare global {
  type ModalIcon = 'none' | 'info' | 'warning' | 'question' | 'success' | 'update';
  interface Window {
    chrome: {
      webview: {
        postMessage: (message: any) => void;
        addEventListener: (message: string, handler: EventListenerOrEventListenerObject) => void;
        removeEventListener: (message: string, handler: EventListenerOrEventListenerObject) => void;
      };
    };
  }
  interface External {
    sendMessage: (message: any) => void;
    receiveMessage(callback: (message: string) => void): void;
  }
  interface Webview2Event extends Event {
    data: {
      data: string;
      message: string;
    };
  }
  interface Video {
    game: string;
    fileName: string;
    size: number;
    date: string;
    thumbnail: string;
    // the picture is being made behind the list: a placeholder is shown until the list is sent again
    thumbnailPending?: boolean;
    metadata: {
      duration: number;
      fps?: number;
      kills?: number;
      assists?: number;
      deaths?: number;
      champion?: string;
      win?: boolean;
      matchId?: number;
      // times are in seconds from the start of the video
      bookmarks?: { type: BookmarkType; time: number; source?: string; eventId?: string; label?: string }[];
      // only on clips made by the automatic highlights
      autoClip?: AutoClipInfo;
      // only on clips cut by a shortcut, and on the full replay kept when that cut failed
      clip?: ClipInfo;
      // who was captured while this was recorded, when it changed during the recording
      sourceSegments?: { t: number; kind: string; game: string }[];
      capture?: { encoder: string; codec: string; res: string; fps: number; backend: string; source?: string };
      // only on screenshots
      screenshot?: { game: string; takenAt: string; width: number; height: number; source?: string };
    };
    folder: string;
    // the identity of the video in the library, and what the user said about it there
    id?: string;
    favorite?: boolean;
    tags?: string[];
    // brought in from elsewhere, by copy or by reference
    imported?: boolean;
    // a reference: the file stays where it is, the library only reads it. It is never deleted from here: it can only be
    // taken out of the library
    external?: boolean;
    // where the video and its picture are fetched from, when they are not under "folder". Used when present
    mediaUrl?: string;
    thumbUrl?: string;
    // what the library says of the file when it cannot be played now: its folder is not there (offline), the file is not in its
    // folder any more (missing), or it cannot be read (unreadable). Absent: it is there. The lists the application pushes hold only
    // what is there; the others come from the library query
    state?: 'offline' | 'missing' | 'unreadable';
    // what the library says the item is (Session, Clip, Screenshot...), when the item comes from a library query: the views that
    // mix the tabs (what is missing) draw each by what it is. Absent in the lists the application pushes: the tab says
    kind?: string;
  }
  interface ClipInfo {
    requestedSeconds: number;
    actualSeconds: number;
    trimmed: boolean;
    trimFailed: boolean;
    shortened: boolean;
    reason?: string | null;
    method?: string | null;
    shortcutId: string;
    pressedAt: string;
  }
  interface ClipHotkey {
    id: string;
    label: string;
    // 0 is the whole buffer
    seconds: number;
    keys: string[];
    disabled: boolean;
  }
  interface ProfileOverrides {
    recordingMode?: string;
    useReplayBuffer?: boolean;
    replayBufferDuration?: number;
    replayBufferSize?: number;
    replayBufferSizeMode?: string;
    encoder?: string;
    rateControl?: string;
    resolution?: number;
    frameRate?: number;
    bitRate?: number;
    cqLevel?: number;
    captureGameAudio?: boolean;
    captureHdr?: boolean;
    sourceMode?: string;
    focusLossPolicy?: string;
    captureOverlays?: boolean;
    bufferBackend?: string;
    bookmarkSavesClip?: boolean;
    clipHotkeys?: ClipHotkey[];
    keybinds?: { [action: string]: { keys: string[]; disabled: boolean } };
  }
  interface GameProfile {
    overrides: ProfileOverrides;
    matchExe?: string;
  }
  interface AutoClipInfo {
    requestedBefore: number;
    requestedAfter: number;
    actualLength: number;
    shortened: boolean;
    reason?: string | null;
  }
  type HighlightEventType = 'Kill' | 'Assist' | 'Death';
  interface GameHighlightSettings {
    enabled: boolean;
    events: HighlightEventType[];
    beforeSec: number;
    afterSec: number;
  }
  interface HighlightSettings {
    autoClipsEnabled: boolean;
    minClipSec: number;
    safetyMarginSec: number;
    games: { [gameTitle: string]: GameHighlightSettings };
  }
  interface Clip {
    id: number;
    start: number;
    duration: number;
  }
  interface ContextMenuOptions {
    setItems: (items: ContextMenuItem[]) => any;
    setPosition: (position: ContextMenuPosition) => any;
  }
  interface ModalOptions {
    setData: (data: ModalData) => any;
    setOpen: (open: boolean) => any;
    isOpen: boolean;
    setConfirm: (confirm: () => any) => any;
  }
  interface ModalData {
    id?: string | 'none';
    title?: string | 'Title';
    context?: string | any;
    icon?: ModalIcon | 'none';
    progress?: number | 0;
    progressMax?: number | 0;
    cancel?: boolean | false;
  }
  interface ContextMenuItem {
    name: string;
    onClick?: () => any;
  }
  interface ContextMenuPosition {
    x: number;
    y: number;
  }
  interface BookmarkInterface {
    id: number;
    type: BookmarkType;
    time: number;
    source?: string;
    eventId?: string;
    label?: string;
  }
  enum BookmarkType { // this exact same enum is to stop typescript IntelliSense from complaining
    Manual,
    Kill,
    Death,
    Assist,
  }
  // userSettings
  interface UserSettings {
    schemaVersion?: number;
    clipHotkeys?: ClipHotkey[];
    gameProfiles?: { [gameTitle: string]: GameProfile };
    generalSettings: GeneralSettings;
    captureSettings: CaptureSettings;
    clipSettings: ClipSettings;
    detectionSettings: DetectionSettings;
    uploadSettings: UploadSettings;
    storageSettings: StorageSettings;
    keybindSettings: KeybindSettings;
    highlightSettings: HighlightSettings;
  }
  interface GeneralSettings {
    launchStartup: boolean;
    startMinimized: boolean;
    closeToTray: boolean;
    theme: string;
    update: string;
    updateChannel: string;
    currentVersion: string;
    latestVersion: string;
    device: Device;
    language: 'de' | 'en' | 'es' | 'fr' | 'it' | 'pt' | 'ru';
  }

  interface Device {
    gpuManufacturer?: 'NVIDIA' | 'AMD' | 'Intel';
  }

  interface AudioDevice {
    deviceId: string;
    deviceLabel: string;
    deviceVolume: number;
    isInput: boolean;
    denoiser?: boolean;
  }
  interface FileFormat {
    title: string;
    format: string;
    isReplayBufferCompatible: boolean;
  }
  interface CaptureSettings {
    recordingMode: string;
    useDisplayCapture: boolean;
    useRecordingStartSound: boolean;
    maxScreenResolution: number;
    resolution: number;
    frameRate: number;
    bitRate: number;
    maxBitRate: number,
    cqLevel: number,
    encodersCache: string[];
    encoder: string;
    rateControlCache: string[];
    rateControl: string;
    inputDevices: AudioDevice[];
    inputDevicesCache: AudioDevice[];
    outputDevices: AudioDevice[];
    outputDevicesCache: AudioDevice[];
    hasNvidiaAudioSDK: boolean;
    fileFormatsCache: FileFormat[];
    fileFormat: FileFormat;
    useReplayBuffer: boolean;
    replayBufferDuration: number;
    replayBufferSize: number;
    captureGameAudio: boolean;
    captureHdr: boolean;
    sourceMode?: string;
    idleCapture?: string;
    transitionToGame?: boolean;
    focusLossPolicy?: string;
    captureOverlays?: boolean;
    replayBufferSizeMode?: string;
    bufferBackend?: string;
    bookmarkSavesClip?: boolean;
    experimental?: string[];
  }

  interface ClipSettings {
    reEncode: boolean;
    renderHardware: 'CPU' | 'GPU';
    renderQuality: number;
    renderCodec: string;
    renderCustomFps: number | undefined
  }
  interface UploadSettings {
    recentLinks: string[];
    openAfterUpload: boolean;
    streamableSettings: {
      email: string;
      password: string;
    };
    rePlaysSettings: {
      email: string;
      password: string;
    };
    youtubeSettings: {
      token: string;
    };
    localFolderSettings: {
      dir: string;
    };
    customUploaderSettings: {
      url: string;
      method: string;
      headers: { Key: string; Value: string }[];
      urlparams: { Key: string; Value: string }[];
      responseType: string;
      responsePath: string;
    };
  }
  interface StorageSettings {
    videoSaveDir: string;
    tempSaveDir: string;
    extraVideoSaveDir: string[];
    autoManageSpace: boolean;
    manageSpaceLimit: number;
    manageTimeLimit: number;
    // the library of stage 3: the trash and what the cleanup leaves alone
    library?: {
      trash: { enabled: boolean; retentionDays: number; maxSizeGb: number };
      retention: { protectAlbumItems: boolean; includeAutoClips: boolean; writeGuardMinutes: number };
      // the rest of what the host keeps here (externalMediaUri among it) travels back untouched
      import?: { defaultMode: string; [setting: string]: unknown };
    };
  }
  interface DetectionSettings {
    whitelist: CustomGame[];
    blacklist: string[];
  }
  interface KeybindSettings {
    StartStopRecording: CustomKeybind;
    CreateBookmark: CustomKeybind;
    // the actions of the features that are on (screenshot, switching the capture)
    [action: string]: CustomKeybind;
  }
  interface CustomKeybind {
    disabled: boolean;
    keys: string[];
  }
  interface CustomGame {
    gameExe: string;
    gameName: string;
  }
}

// ReactDOM.render(
//   <React.StrictMode>
//     <App />
//   </React.StrictMode>,
//   document.getElementById('root')
// );

const rootElement = document.getElementById('root')!;
const root = createRoot(rootElement);
root.render(<App />);
