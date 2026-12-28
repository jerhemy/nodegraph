import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// In development the editor runs on :5173 and proxies the API to NodeGraph.Server on :5180.
// `npm run build` writes web/dist, which NodeGraph.Server serves directly.
export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': 'http://localhost:5180',
      '/hooks': 'http://localhost:5180',
    },
  },
});
