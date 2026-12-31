import { defineConfig } from 'vite';
import { cpSync, mkdirSync } from 'node:fs';
import { resolve } from 'node:path';

export default defineConfig({
  base: '/',
  plugins: [{
    name: 'local-three-decoders',
    transformIndexHtml(html) {
      return html.replace('</head>', `<meta name="scene3d-client-build-id" content="${new Date().toISOString()}"></head>`);
    },
    closeBundle() {
      for (const name of ['draco/gltf', 'basis']) {
        const destination = resolve('dist/decoders', name === 'draco/gltf' ? 'draco' : name);
        mkdirSync(destination, { recursive: true });
        cpSync(resolve('node_modules/three/examples/jsm/libs', name), destination, { recursive: true });
      }
    }
  }]
});
