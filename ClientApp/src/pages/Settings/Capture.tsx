import { useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import AudioApplications from '../../components/AudioApplications';
import AudioDevice from '../../components/AudioDevice';
import { Segmented } from '../../components/MontageControls';
import {
  Advanced, Block, Choice, Group, Notice, NumberRow, Row, Select, SelectRow, SettingsPage, Toggle,
} from '../../components/SettingsParts';
import { optionLabel, useCapabilities, visibleOptions } from '../../helpers/capabilities';

interface Props {
  updateSettings: () => void;
  settings: CaptureSettings | undefined;
  device: Device | undefined;
}

// what App keeps when the settings arrive; without it, the one format that always works
function savedFormats(): FileFormat[] {
  const saved = localStorage.getItem('availableFileFormats');
  if (saved?.trim()) return JSON.parse(saved);
  return [{ title: 'Fragmented MPEG-4 (.mp4)', format: 'fragmented_mp4', isReplayBufferCompatible: false }];
}
const savedRateControls = () => (localStorage.getItem('availableRateControls') ?? '').split(',').filter(Boolean);

// a recording in these can be read even when it did not end well
const SAFE_FORMATS = ['mkv', 'fragmented_mp4', 'fragmented_mov'];

const PRESETS: { [id: string]: string } = {
  low: 'settingsCaptureItem07',
  medium: 'settingsCaptureItem08',
  high: 'settingsCaptureItem09',
  ultra: 'settingsCaptureItem10',
};

export const Capture: React.FC<Props> = ({ settings, updateSettings, device }) => {
  const { t } = useTranslation();
  // what this machine can offer (resolutions, frame rates, presets, source modes, the buffer capacity). The
  // settings object is changed in place, so the key says when to ask again
  const capabilitiesKey = [settings?.encoder, settings?.useReplayBuffer, settings?.replayBufferDuration, settings?.replayBufferSize, settings?.replayBufferSizeMode, settings?.bitRate, settings?.rateControl, settings?.resolution, settings?.frameRate].join('|');
  const capabilities = useCapabilities('global', capabilitiesKey);

  // a recording has at least the default device of each kind, for as long as no other was chosen
  useEffect(() => {
    if (!settings?.inputDevicesCache || !settings.outputDevicesCache) return;
    const input = settings.inputDevicesCache.find((d) => d.deviceId === 'default');
    const output = settings.outputDevicesCache.find((d) => d.deviceId === 'default');
    let changed = false;
    if (input && settings.inputDevices.length === 0) {
      settings.inputDevices.push({ deviceId: input.deviceId, deviceLabel: input.deviceLabel, deviceVolume: 100, denoiser: false, isInput: true });
      changed = true;
    }
    if (output && settings.outputDevices.length === 0) {
      settings.outputDevices.push({ deviceId: output.deviceId, deviceLabel: output.deviceLabel, deviceVolume: 100, isInput: false });
      changed = true;
    }
    if (changed) updateSettings();
  }, [settings, updateSettings]);

  if (!settings) return null;

  const set = (change: Partial<CaptureSettings>) => {
    Object.assign(settings, change);
    updateSettings();
  };

  const presets = capabilities?.presets ?? [];
  const preset =
    presets.find((p) => p.resolution === settings.resolution && p.fps === settings.frameRate && p.bitRate === settings.bitRate)?.id ?? 'custom';
  const presetNote = (p: (typeof presets)[number]) =>
    p.state === 'NeedsProbe' ? ` (${t('stage2NeedsTest')})` : p.state === 'Unverified' && !PRESETS[p.id] ? ` (${t('stage2NotVerified')})` : '';

  const buffer = settings.useReplayBuffer;
  const formats = savedFormats().filter((f) => !buffer || f.isReplayBufferCompatible);
  const safe = buffer || SAFE_FORMATS.includes(settings.fileFormat?.format);
  const rate = settings.rateControl ?? 'VBR';

  // the devices that can still be added, each kind apart
  const free = (kind: 'inputDevices' | 'outputDevices'): Choice[] =>
    (settings[kind === 'inputDevices' ? 'inputDevicesCache' : 'outputDevicesCache'] ?? [])
      .filter((d) => !settings[kind].some((x) => x.deviceId === d.deviceId))
      .map((d) => ({ value: d.deviceId, label: d.deviceLabel }));

  const devices = (kind: 'inputDevices' | 'outputDevices', name: string) => {
    const isInput = kind === 'inputDevices';
    const list = settings[kind] ?? [];
    const choices = free(kind);
    return (
      <Block>
        <div className='flex items-center justify-between gap-4'>
          <span className='font-medium'>{name}</span>
          {choices.length > 0 && (
            <Select
              label={`${t('settingsCaptureItem23')}: ${name}`}
              value=''
              options={[{ value: '', label: t('settingsAddDevice') }, ...choices]}
              onChange={(id) => {
                const found = choices.find((c) => c.value === id);
                if (!found) return;
                list.push({ deviceId: id, deviceLabel: found.label, deviceVolume: 100, isInput, ...(isInput && { denoiser: false }) });
                updateSettings();
              }}
            />
          )}
        </div>
        {list.map((item) => (
          <AudioDevice
            key={item.deviceId}
            item={item}
            isInput={isInput}
            device={device}
            hasNvidiaAudioSDK={settings.hasNvidiaAudioSDK}
            isRemovable={!(list.length === 1 && item.deviceId === 'default')}
            onVolume={(volume) => {
              item.deviceVolume = volume;
              updateSettings();
            }}
            onDenoiser={(denoiser) => {
              item.denoiser = denoiser;
              updateSettings();
            }}
            onRemove={() => {
              settings[kind] = list.filter((d) => d.deviceId !== item.deviceId);
              updateSettings();
            }}
          />
        ))}
      </Block>
    );
  };

  return (
    <SettingsPage>
      <Group title={t('settingsCaptureItem01')}>
        <Row as='div' label={t('settingsRecordGames')} note={t(`settingsMode_${settings.recordingMode}`)}>
          <Segmented fit
            label={t('settingsCaptureItem01')}
            value={settings.recordingMode}
            options={[
              ['automatic', t('settingsCaptureItem02')],
              ['whitelist', t('settingsCaptureItem03')],
              ['manual', t('settingsCaptureItem04')],
              ['off', t('settingsCaptureItem05')],
            ]}
            onChange={(recordingMode) => set({ recordingMode })}
          />
        </Row>
        <Toggle label={t('settingsCaptureItem28')} checked={settings.useRecordingStartSound} onChange={(useRecordingStartSound) => set({ useRecordingStartSound })} />
      </Group>

      <Group title={t('settingsCaptureItem06')}>
        <Block>
          <div role='radiogroup' aria-label={t('settingsCaptureItem06')} className='flex flex-wrap gap-x-5 gap-y-2'>
            {[...presets.map((p) => ({ id: p.id, label: (PRESETS[p.id] ? t(PRESETS[p.id]) : p.id) + presetNote(p), disabled: !p.selectable })), { id: 'custom', label: t('settingsCaptureItem11'), disabled: preset !== 'custom' }].map((p) => (
              <label key={p.id} className={`inline-flex items-center gap-2 ${p.disabled ? 'text-muted' : ''}`}>
                <input
                  type='radio'
                  name='quality'
                  className='m-0 h-4 w-4'
                  value={p.id}
                  disabled={p.disabled}
                  checked={preset === p.id}
                  onChange={() => {
                    const chosen = presets.find((x) => x.id === p.id);
                    if (chosen?.selectable) set({ resolution: chosen.resolution, frameRate: chosen.fps, bitRate: chosen.bitRate });
                  }}
                />
                {p.label}
              </label>
            ))}
          </div>
        </Block>
        <SelectRow
          label={t('settingsCaptureItem12')}
          value={String(settings.resolution)}
          options={visibleOptions(capabilities?.resolutions, settings.resolution).map((o) => ({ value: String(o.value), label: optionLabel(o, 'p', t), disabled: !o.selectable }))}
          onChange={(v) => set({ resolution: Number(v) })}
        />
        <SelectRow
          label={t('settingsCaptureItem13')}
          value={String(settings.frameRate)}
          options={visibleOptions(capabilities?.frameRates, settings.frameRate).map((o) => ({ value: String(o.value), label: optionLabel(o, ' FPS', t), disabled: !o.selectable }))}
          onChange={(v) => set({ frameRate: Number(v) })}
        />
        <SelectRow
          label={t('settingsCaptureItem17')}
          value={settings.fileFormat?.format ?? ''}
          options={formats.map((f) => ({ value: f.format, label: f.title }))}
          onChange={(format) => {
            const fileFormat = formats.find((f) => f.format === format);
            if (fileFormat) set({ fileFormat });
          }}
        />
        {!safe && (
          <Block>
            <Notice>
              <span className='block font-semibold'>
                {settings.fileFormat?.title} {t('settingsCaptureItem18')}
              </span>
              {t('settingsCaptureItem19')}
            </Notice>
          </Block>
        )}
      </Group>

      <Group title={t('settingsCaptureItem30')} note={t('settingsCaptureItem31')}>
        <Toggle label={t('settingsCaptureItem32')} note={t('settingsReplayBufferNote')} checked={settings.useReplayBuffer} onChange={(useReplayBuffer) => set({ useReplayBuffer })} />
        {buffer && (
          <Block>
            <Notice>{t('settingsReplayBufferOnly')}</Notice>
          </Block>
        )}
        {buffer && (
          <NumberRow
            label={t('settingsCaptureItem33')}
            note={
              capabilities && (
                <span data-testid='global-buffer-capacity'>
                  {t('stage2BufferCapacity', { seconds: Math.floor(capabilities.buffer.capacitySec), size: capabilities.buffer.maxSizeMb })}
                  {capabilities.buffer.uncertain ? ' ' + t('stage2CapacityUncertain') : ''}
                  {capabilities.buffer.warnings.includes('size_limits_buffer') ? ' ' + t('stage2SizeLimitsBuffer') : ''}
                </span>
              )
            }
            value={settings.replayBufferDuration}
            min={10}
            unit='s'
            onCommit={(replayBufferDuration) => set({ replayBufferDuration })}
          />
        )}
        {buffer && <Toggle label={t('stage2FieldBookmarkSavesClip')} checked={settings.bookmarkSavesClip !== false} onChange={(bookmarkSavesClip) => set({ bookmarkSavesClip })} />}
      </Group>

      <Group title={t('settingsCaptureItem20')}>
        <Toggle label={t('settingsCaptureItem37')} note={t('settingsGameAudioNote')} checked={settings.captureGameAudio} onChange={(captureGameAudio) => set({ captureGameAudio })} />
        {settings.captureGameAudio === false && devices('outputDevices', t('settingsCaptureItem21'))}
        {settings.captureGameAudio === false && devices('inputDevices', t('settingsCaptureItem22'))}
        {settings.captureGameAudio === false && capabilities?.features.appAudio && (
          <Block>
            <AudioApplications settings={settings} updateSettings={updateSettings} />
          </Block>
        )}
      </Group>

      <Advanced>
        {(capabilities?.sourceModes.length ?? 0) > 0 && (
          <SelectRow
            label={t('stage2FieldSourceMode')}
            value={settings.sourceMode ?? 'game'}
            options={capabilities!.sourceModes
              .filter((m) => m.selectable || m.mode === (settings.sourceMode ?? 'game'))
              .map((m) => ({ value: m.mode, label: t(`settingsSource_${m.mode}`, { defaultValue: m.mode }) + (m.selectable ? '' : ` (${t('stage2Unavailable')})`), disabled: !m.selectable }))}
            onChange={(sourceMode) => set({ sourceMode })}
          />
        )}
        <SelectRow label={t('settingsCaptureItem15')} value={settings.encoder} options={(settings.encodersCache ?? []).map((e) => ({ value: e, label: e }))} onChange={(encoder) => set({ encoder })} />
        <SelectRow label={t('settingsCaptureItem16')} value={rate} options={savedRateControls().map((r) => ({ value: r, label: r }))} onChange={(rateControl) => set({ rateControl })} />
        {(rate === 'CBR' || rate === 'VBR') && <NumberRow label={t('settingsCaptureItem14')} value={settings.bitRate} min={1} unit='Mb/s' onCommit={(bitRate) => set({ bitRate })} />}
        {rate === 'VBR' && <NumberRow label={t('settingsCaptureItem35')} value={settings.maxBitRate} min={1} unit='Mb/s' onCommit={(maxBitRate) => set({ maxBitRate })} />}
        {(rate === 'CQP' || rate === 'CRF') && <NumberRow label={t('settingsCaptureItem36')} value={settings.cqLevel} min={1} max={51} onCommit={(cqLevel) => set({ cqLevel })} />}
        {buffer && <NumberRow label={t('settingsCaptureItem34')} value={settings.replayBufferSize} min={10} unit='MB' onCommit={(replayBufferSize) => set({ replayBufferSize })} />}
        {buffer && <Toggle label={t('stage2SizeAuto')} checked={settings.replayBufferSizeMode === 'auto'} onChange={(auto) => set({ replayBufferSizeMode: auto ? 'auto' : 'manual' })} />}
        <Toggle label={t('settingsCaptureItem29')} checked={settings.useDisplayCapture} onChange={(useDisplayCapture) => set({ useDisplayCapture })} />
        <Toggle label={t('settingsCaptureItem38')} checked={settings.captureHdr} onChange={(captureHdr) => set({ captureHdr })} />
        {capabilities?.features.idleDesktop && <Toggle label={t('stage2IdleDesktop')} checked={settings.idleCapture === 'desktop'} onChange={(on) => set({ idleCapture: on ? 'desktop' : 'off' })} />}
      </Advanced>
    </SettingsPage>
  );
};

export default Capture;
