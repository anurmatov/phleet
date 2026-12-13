import { defineConfig } from '@playwright/test'

// Redraws the README / phleet.org screenshots in .github/assets from public demo data
// (tests/readme-screenshots.capture.ts). Not part of CI: run `npm run capture:readme` and look at
// the pictures before committing them.
export default defineConfig({
  testDir: './tests',
  testMatch: 'readme-screenshots.capture.ts',
  workers: 1,
  retries: 0,
  timeout: 60_000,
  reporter: 'list',
  outputDir: './test-results/readme-capture',
  use: { baseURL: 'http://127.0.0.1:5183', browserName: 'chromium', colorScheme: 'dark', deviceScaleFactor: 2 },
  webServer: [
    // The production build, as visitors see it, not the dev server.
    { command: 'npm run build && npm run preview -- --host 127.0.0.1 --port 5183 --strictPort', url: 'http://127.0.0.1:5183',
      env: { VITE_TEMPORAL_UI_URL: '' }, reuseExistingServer: false, timeout: 180_000 },
  ],
})
