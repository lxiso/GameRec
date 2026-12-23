import { useTranslation } from 'react-i18next';

import { postMessage } from '../helpers/messenger';
import { HotkeyConflict } from '../helpers/hotkeys';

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
    <div className='flex flex-col border-t border-line'>
      <div className='flex py-2 space-x-5 whitespace-nowrap'>
        <div className='flex-col w-1/2'>
          <span>{t('componentKeybindSelectorItem01')}</span>
          {onLabelChange ? (
            <input
              type='text'
              aria-label={t('componentKeybindSelectorItem01')}
              className='bg-raised text-ink border-line text-center w-full px-4 py-2 text-sm font-medium leading-5 border rounded-md'
              defaultValue={label}
              onBlur={(e) => onLabelChange(e.target.value)}
            />
          ) : (
            <div
              className={`bg-raised text-ink border-line
        text-center w-full px-4 py-2 text-sm font-medium leading-5 border rounded-md`}
            >
              {label}
            </div>
          )}
        </div>
        <div className='flex-col w-1/2'>
          <div>{t('componentKeybindSelectorItem02')}</div>
          <button
            className={`bg-raised text-ink border-line hover:text-ink hover:bg-pressed focus:border-accent focus:text-accent-text
          group w-full px-4 py-2 text-sm font-medium leading-5 transition duration-150 ease-in-out border rounded-md`}
            onFocus={() => postMessage('EnterEditKeybind', editId)}
            onBlur={() => postMessage('ExitEditKeybind', editId)}
          >
            {keys.length > 0 ? keys.join('+') : t('stage2NoKey')}
          </button>
        </div>
        <div className='flex-col w-auto'>
          <span>{t('componentKeybindSelectorItem03')}</span>
          <div className='px-4 py-2'>
            <input
              type='checkbox'
              aria-label={`${label} ${t('componentKeybindSelectorItem03')}`}
              className='h-4 w-4'
              checked={!keybind?.disabled}
              onChange={(e) => onToggleEnabled(e.target.checked)}
            />
          </div>
        </div>
        {onRemove && (
          <div className='flex-col w-auto'>
            <span>&nbsp;</span>
            <button
              type='button'
              aria-label={t('stage2Remove')}
              className='px-3 py-2 text-sm border rounded-md border-line hover:bg-raised hover:text-ink'
              onClick={onRemove}
            >
              {t('stage2Remove')}
            </button>
          </div>
        )}
      </div>
      {extra}
      {conflicts.length > 0 && (
        <ul className='pb-2 text-sm font-normal' data-testid={`conflicts-${editId}`}>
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
