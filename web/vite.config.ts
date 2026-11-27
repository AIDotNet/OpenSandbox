import path from 'node:path';
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';

const CONTROL_PLANE_TARGET = process.env.VITE_CONTROL_PLANE_URL ?? 'http://localhost:5290';

export default defineConfig({
  plugins: [react(), tailwindcss()],
  resolve: {
    alias: {
      '@': path.resolve(__dirname, './src'),
    },
  },
  build: {
    rollupOptions: {
      output: {
        manualChunks: {
          react: ['react', 'react-dom'],
          xterm: ['@xterm/xterm', '@xterm/addon-fit'],
          icons: ['lucide-react'],
        },
      },
    },
  },
  server: {
    port: 5173,
    proxy: {
      '/api': {
        target: CONTROL_PLANE_TARGET,
        changeOrigin: true,
        ws: true,
        configure: (proxy) => {
          proxy.on('proxyReqWs', (proxyReq, req) => {
            try {
              const parsed = new URL(req.url ?? '', 'http://localhost');
              const apiKey = parsed.searchParams.get('api_key');
              const bearer = parsed.searchParams.get('access_token');
              if (apiKey) {
                proxyReq.setHeader('OPEN-SANDBOX-API-KEY', apiKey);
              } else if (bearer) {
                proxyReq.setHeader('Authorization', `Bearer ${bearer}`);
              }
            } catch {
              // ignore malformed URL
            }
          });
        },
      },
      '/health': {
        target: CONTROL_PLANE_TARGET,
        changeOrigin: true,
      },
      '/metrics': {
        target: CONTROL_PLANE_TARGET,
        changeOrigin: true,
      },
      '/preview': {
        target: CONTROL_PLANE_TARGET,
        changeOrigin: true,
        ws: true,
      },
      '/openapi': {
        target: CONTROL_PLANE_TARGET,
        changeOrigin: true,
      },
    },
  },
});
