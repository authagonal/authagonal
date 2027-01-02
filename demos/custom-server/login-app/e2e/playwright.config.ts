import { defineConfig } from '@playwright/test';

/**
 * The demo's browser test. It runs against the demo as you started it, not a dev server:
 *
 *   DEMO_SERVER_LOG  required: the file the server's output is written to. The test reads the links the demo
 *                    "emails" (it prints them) from there.
 *   DEMO_URL         optional: the server. Default http://localhost:8080, the Issuer the printed links carry.
 *
 * Run: npm run test:e2e   (`npx playwright install chromium` fetches the browser once). Each run registers one
 * account (the first against an empty store, two), and the server allows five registrations an hour from one
 * address.
 */
export default defineConfig({
  testDir: '.',
  testMatch: '*.spec.ts',
  workers: 1,
  retries: 0,
  timeout: 60_000,
  outputDir: '../node_modules/.tmp/e2e-results',
  reporter: [['list']],
  use: {
    baseURL: process.env.DEMO_URL ?? 'http://localhost:8080',
    headless: true,
    // Over ten seconds on purpose: on some hosts (WSL) Playwright's own first request to localhost takes that long.
    actionTimeout: 20_000,
    navigationTimeout: 15_000,
  },
});
