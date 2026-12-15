import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'
import pkg from './package.json'

export default defineConfig({
  plugins: [react()],
  define: {
    __APP_VERSION__: JSON.stringify(process.env.APP_VERSION?.trim().replace(/^v/i, '') || pkg.version),
  },
  server: {
    proxy: {
      '/api': 'http://localhost:3600',
      '/ws': {
        target: 'ws://localhost:3600',
        ws: true,
      },
    },
  },
})
