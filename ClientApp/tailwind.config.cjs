/** @type {import('tailwindcss').Config} */

// the colors of the interface by what they are for. Their values, for the light and the dark theme, are in src/index.css
const color = (name) => `rgb(var(--${name}) / <alpha-value>)`;

module.exports = {
  content: ['./src/**/*.{js,jsx,ts,tsx}', './index.html'],
  darkMode: 'class', // or 'media' or 'class'
  theme: {
    extend: {
      colors: {
        // the page, what lies on it (bars, cards), what can be pressed or filled in, and what is pressed
        ground: color('ground'),
        panel: color('panel'),
        raised: color('raised'),
        pressed: color('pressed'),
        line: color('line'),
        ink: color('ink'),
        muted: color('muted'),
        // the main action and the recording. As text it needs accent-text, which can be read in both themes
        accent: color('accent'),
        'accent-hover': color('accent-hover'),
        'accent-text': color('accent-text'),
        'on-accent': color('on-accent'),
        danger: color('danger'),
        warn: color('warn'),
        good: color('good'),
        // on pictures and timelines, the same in both themes: a kill or a favorite, and what the app marked by itself
        gold: '#FFC24A',
        steel: '#9DB6D6',
      },
      borderColor: { DEFAULT: color('line') },
      fontFamily: {
        sans: ["'Archivo Variable'", "'Segoe UI'", 'system-ui', 'sans-serif'],
      },
    },
    cursor: {
      'col-resize': 'col-resize',
      'ew-resize': 'ew-resize',
      grab: 'grab',
      grabbing: 'grabbing',
      pointer: 'pointer',
    },
  },
  variants: {
    extend: {
      cursor: ['active'],
    },
  },
  plugins: [],
};
