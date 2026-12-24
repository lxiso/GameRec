import { useTranslation } from 'react-i18next';

import { postMessage } from '../helpers/messenger';
import { HotkeyConflict } from '../helpers/hotkeys';
import { IconButton } from './Icon';

interface Props {
  // what is shown as the name of the action
  label: string;
  // the id the backend knows the action by; with a scope it is "<game>::<id>"
  editId: string;
  keybind?: { keys: string[]; disabled: boolean };
  onToggleEnabled: (enabled: boolean) => void;
  conflicts?: HotkeyConflict[];
  // the label can be edited (a clip shortcut), the name of a fixed action cannot
  onLabelChange?: (label: string) => void;
  onRemove?: () => void;
  extra?: React.ReactNode;
}

const COLOR = {
  Block: 'text-danger',
  Warning: 'text-warn',
  Info: 'text-muted',
} as const;

export const KeybindSelector: React.FC<Props> = ({
  label,
  editId,
  keybind,
  onToggleEnabled,
  conflicts = [],
  onLabelChange,
  onRemove,
  extra,
}) => {
  const { t } = useTranslation();
  const keys = keybind?.keys ?? [];

  return (
    <div className='flex flex-col gap-2 py-3'>
      <div className='flex flex-wrap items-center gap-3'>
        {onLabelChange ? (
          <input
            type='text'
            aria-label={t('componentKeybindSelectorItem01')}
            className='field min-w-0 flex-1'
            defaultValue={label}
            onBlur={(e) => onLabelChange(e.target.value)}
          />
        ) : (
          <span className='min-w-[8rem] flex-1 font-medium'>{label}</span>
        )}
        <button
          type='button'
          title={t('componentKeybindSelectorItem02')}
          className={`field w-56 truncate text-center hover:bg-pressed focus:border-accent focus:text-accent-text ${
            keybind?.disabled || keys.length === 0 ? 'text-muted' : ''
          }`}
          onFocus={() => postMessage('EnterEditKeybind', editId)}
          onBlur={() => postMessage('ExitEditKeybind', editId)}
        >
          {keys.length > 0 ? keys.join('+') : t('stage2NoKey')}
        </button>
        <input
          type='checkbox'
          aria-label={`${label} ${t('componentKeybindSelectorItem03')}`}
          title={t('componentKeybindSelectorItem03')}
          className='toggle'
          checked={!keybind?.disabled}
          onChange={(e) => onToggleEnabled(e.target.checked)}
        />
        {onRemove && (
          <IconButton
            icon='trash'
            label={t('stage2Remove')}
            className='-mr-2 text-muted'
            onClick={onRemove}
          />
        )}
      </div>
      {extra}
      {conflicts.length > 0 && (
        <ul className='text-[13px]' data-testid={`conflicts-${editId}`}>
          {conflicts.map((c, i) => (
            <li key={i} className={COLOR[c.severity]}>
              {c.severity === 'Block' && t('stage2ConflictBlock')}
              {c.severity === 'Warning' && t('stage2ConflictWarning')}
              {c.severity === 'Info' && t('stage2ConflictInfo')} {c.chord}
              {c.otherActionId && c.kind === 'Duplicate' ? ` (${c.otherActionId})` : ''}
              {c.note ? `: ${c.note}` : ''}
            </li>
          ))}
        </ul>
      )}
    </div>
  );
};

export default KeybindSelector;
