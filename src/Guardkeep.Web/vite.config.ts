import { svelte } from '@sveltejs/vite-plugin-svelte';
import { defineConfig, type Plugin } from 'vite';

// Bits UI writes this style into its HTML, which the rules for the browser in Dashboard.cs do not allow. The class in app.css does the same.
const noInlineStyle: Plugin = {
  name: 'no-inline-style', enforce: 'pre',
  transform: (code, id) => id.includes('bits-ui') && id.endsWith('.svelte') && code.includes('style="display: contents;"') ? { code: code.replaceAll('style="display: contents;"', 'class="contents"'), map: null } : null,
};

// One script, one style sheet and one font with fixed names, because Guardkeep compiles them in and serves each under its own route.
export default defineConfig(({ mode }) => ({
  plugins: [noInlineStyle, svelte()],
  publicDir: false,
  build: {
    outDir: process.env.WEB_OUT || 'dist',
    emptyOutDir: true,
    target: 'es2023',
    minify: mode === 'production',
    assetsInlineLimit: 0,
    cssCodeSplit: false,
    modulePreload: false,
    license: { fileName: 'web-packages.txt' },
    rollupOptions: {
      input: 'src/main.ts',
      output: { entryFileNames: 'app.js', codeSplitting: false, assetFileNames: asset => (asset.names[0]?.endsWith('.css') ? 'app.css' : '[name][extname]') },
    },
  },
}));
