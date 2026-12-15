import react from '@vitejs/plugin-react';
import { defineConfig } from 'vitest/config';

// the app's own vite config bundles into a single file; tests only need react and a dom
export default defineConfig({
  plugins: [react()],
  test: {
    environment: 'jsdom',
    include: ['src/**/*.test.{ts,tsx}'],
    setupFiles: ['src/test/setup.ts'],
  },
});
