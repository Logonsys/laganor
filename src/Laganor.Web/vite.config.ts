import { defineConfig } from 'vitest/config';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import { svelteTesting } from '@testing-library/svelte/vite';

const defaultApi = ['https:', '', 'localhost:8443'].join('/');
const api = process.env.LAGANOR_DEV_API ?? defaultApi;

export default defineConfig({
  plugins: [svelte(), svelteTesting()],
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    assetsDir: 'assets',
    assetsInlineLimit: 0,
    modulePreload: { polyfill: false },
    sourcemap: false,
    target: 'es2023',
    reportCompressedSize: false
  },
  server: {
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': { target: api, changeOrigin: true, secure: false },
      '/healthz': { target: api, changeOrigin: true, secure: false }
    }
  },
  test: {
    environment: 'jsdom',
    dir: 'src',
    restoreMocks: true,
    reporters: ['default']
  }
});
