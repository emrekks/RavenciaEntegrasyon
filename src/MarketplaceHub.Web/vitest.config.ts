import { defineConfig } from 'vitest/config'

// Node's types are not installed; this file only reads and sets environment variables.
declare const process: { env: Record<string, string | undefined> }

// The tests run in one fixed time zone whatever machine runs them (QA-011): UTC, as on the CI runner, and a zone other
// than the panel's own, so code that relies on the machine being in Istanbul instead of passing
// timeZone: 'Europe/Istanbul' shows up here. The suite must also pass in Istanbul: VITEST_TZ=Europe/Istanbul npx vitest run
process.env.TZ = process.env.VITEST_TZ || 'UTC'

export default defineConfig({
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test/setup.ts'],
    isolate: true,
    pool: 'vmThreads',
    env: { TZ: process.env.TZ },
  },
})
