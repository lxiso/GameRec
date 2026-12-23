import React from 'react';

interface Props {
  position?: ContextMenuPosition;
  items?: ContextMenuItem[];
}

export const ContextMenu: React.FC<Props> = ({ items, position = { x: 0, y: 0 } }) => {
  return (
    <div
      style={{ left: position.x, top: position.y }}
      className='menu absolute left-0 w-auto origin-bottom-left -translate-y-full transform outline-none'
      aria-labelledby='headlessui-menu-button-1'
      id='headlessui-menu-items-117'
      role='menu'
    >
      {items &&
        items.map((item) => {
          // @ts-ignore
          return (
            <div
              key={item.name}
              onClick={(e) => {
                if (item.onClick) item.onClick();
                if (document.activeElement) document.activeElement.blur();
              }}
              tabIndex={0}
              className='menu-item'
            >
              {item.name}
            </div>
          );
        })}
    </div>
  );
};

export default ContextMenu;
