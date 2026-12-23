import { useTranslation } from 'react-i18next';
import { Segmented } from '../../components/MontageControls';
import { Group, Row, SelectRow, SettingsPage, Toggle } from '../../components/SettingsParts';

interface Props {
  updateSettings: () => void;
  settings: ClipSettings | undefined;
  device: Device | undefined;
}

const CODECS = {
  NVIDIA: [
    { label: 'H.264 (NVENC)', value: 'h264_nvenc' },
    { label: 'H.265 (NVENC)', value: 'hevc_nvenc' },
  ],
  AMD: [
    { label: 'H.264 (AMF)', value: 'h264_amf' },
    { label: 'H.265 (AMF)', value: 'hevc_amf' },
  ],
  Intel: [
    { label: 'H.264 (Quick Sync)', value: 'h264_qsv' },
    { label: 'H.265 (Quick Sync)', value: 'hevc_qsv' },
  ],
  CPU: [
    { label: 'H.264 (libx264)', value: 'libx264' },
    { label: 'H.265 (libx265)', value: 'libx265' },
  ],
};

const codecsOf = (hardware: 'CPU' | 'GPU', gpu?: 'NVIDIA' | 'AMD' | 'Intel') =>
  (hardware === 'GPU' && gpu && CODECS[gpu]) || CODECS.CPU;

// from the best to the smallest file
const QUALITIES = Array.from({ length: 12 }, (_, i) => 17 + i);
const QUALITY_NAMES: { [value: number]: string } = {
  17: 'settingsClipQualityHigh',
  23: 'settingsClipQualityNormal',
  28: 'settingsClipQualityLow',
};

export const Clip: React.FC<Props> = ({ settings, updateSettings, device }) => {
  const { t } = useTranslation();
  if (!settings) return null;

  const set = (change: Partial<ClipSettings>) => {
    Object.assign(settings, change);
    updateSettings();
  };

  return (
    <SettingsPage>
      <Group>
        <Toggle
          label={t('settingsClipItem01')}
          note={t('settingsClipReEncodeNote')}
          checked={settings.reEncode}
          onChange={(reEncode) => set({ reEncode })}
        />
        {settings.reEncode && (
          <SelectRow
            label={t('settingsClipItem04')}
            value={String(settings.renderQuality)}
            options={QUALITIES.map((q) => ({
              value: String(q),
              label: QUALITY_NAMES[q] ? `${q} (${t(QUALITY_NAMES[q])})` : String(q),
            }))}
            onChange={(q) => set({ renderQuality: Number(q) })}
          />
        )}
        {settings.reEncode && (
          <SelectRow
            label={t('settingsClipItem07')}
            value={settings.renderCustomFps ? String(settings.renderCustomFps) : ''}
            options={[
              { value: '', label: t('settingsClipOriginalFps') },
              ...[15, 30, 60, 120, 144].map((f) => ({ value: String(f), label: `${f} FPS` })),
            ]}
            onChange={(f) => set({ renderCustomFps: f ? Number(f) : undefined })}
          />
        )}
        {settings.reEncode && (
          <Row as='div' label={t('settingsClipItem02')} note={t('settingsClipItem03')}>
            <Segmented
              fit
              label={t('settingsClipItem02')}
              value={settings.renderHardware}
              options={[
                ['CPU', 'CPU'],
                ['GPU', 'GPU'],
              ]}
              onChange={(renderHardware) =>
                set({
                  renderHardware,
                  renderCodec: codecsOf(renderHardware, device?.gpuManufacturer)[0].value,
                })
              }
            />
          </Row>
        )}
        {settings.reEncode && (
          <SelectRow
            label={t('settingsClipItem05')}
            note={t('settingsClipCodecNote')}
            value={settings.renderCodec}
            options={codecsOf(settings.renderHardware, device?.gpuManufacturer)}
            onChange={(renderCodec) => set({ renderCodec })}
          />
        )}
      </Group>
    </SettingsPage>
  );
};

export default Clip;
