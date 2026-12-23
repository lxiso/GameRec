import { ReactElement } from 'react';

interface Props {
  onClick?: (e: React.MouseEvent<HTMLButtonElement>) => void;
  text?: string;
  width?: string;
  icon?: ReactElement;
}

export const Button: React.FC<Props> = ({ onClick, text, icon, width = 'full' }) => {
  return (
    <div className='relative inline-block text-left dropdown'>
      <button className={`btn h-full w-${width}`} type='button' onClick={onClick}>
        {text}
        {icon && icon}
      </button>
    </div>
  );
};

export default Button;
