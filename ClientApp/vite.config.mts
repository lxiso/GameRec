import { readFileSync } from 'node:fs';
import { defineConfig, type Plugin } from 'vite';
import react from '@vitejs/plugin-react';
import { viteSingleFile } from 'vite-plugin-singlefile';
import svgr from 'vite-plugin-svgr';

// the font goes inside index.html, and its license (OFL 1.1) asks that the text goes with every copy. It is
// read from the package, so the build fails if it is ever not there
const fontLicense = (): Plugin => ({
  name: 'font-license',
  apply: 'build',
  generateBundle() {
    this.emitFile({
      type: 'asset',
      fileName: 'licenses/Archivo-OFL-1.1.txt',
      source: readFileSync(
        new URL('./node_modules/@fontsource-variable/archivo/LICENSE', import.meta.url),
      ),
    });
  },
});

// https://vitejs.dev/config/
export default defineConfig({
  plugins: [react(), viteSingleFile(), svgr(), fontLicense()],
  build: {
    outDir: 'build',
    assetsInlineLimit: 10000000000,
  },
});
