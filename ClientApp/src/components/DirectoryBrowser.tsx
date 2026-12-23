import { postMessage } from '../helpers/messenger';
import { Icon } from './Icon';

interface Props {
  id?: string;
  path?: string;
  onClick?: (e: React.MouseEvent<HTMLButtonElement>) => void;
}

export const DirectoryBrowser: React.FC<Props> = ({ id = '', path = 'C:/FakePath', onClick }) => {
  return (
    <button
      className='field w-full text-left hover:bg-pressed'
      type='button'
      onClick={(e) => {
        if (onClick) onClick(e);
        postMessage('SelectFolder', id);
      }}
    >
      <span className='flex items-center gap-2'>
        <Icon name='folder' size={18} />
        <span className='truncate'>{path}</span>
      </span>
    </button>
  );
};

export default DirectoryBrowser;
