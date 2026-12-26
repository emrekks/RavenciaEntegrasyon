import { afterEach, expect, it, vi } from 'vitest'
import { installApiMock } from './api-mock.mjs'
import { bootSessionKey, forgetSessionHint, hasSessionHint } from '../../src/shared/boot.ts'

// main.tsx loads the opened page's code ahead (preloadRoute) only in a browser that holds the session hint; without it a tool's page
// can be mounted again on its first filter pick (lazy-page.ts), which closes what a scenario's act opened.
async function openedWith(options) {
  const scripts = []
  await installApiMock({ addInitScript: async script => { scripts.push(script) }, route: async () => undefined }, options)
  for (const script of scripts) script()
}
afterEach(() => { vi.unstubAllGlobals() })
const storage = () => {
  const kept = new Map()
  vi.stubGlobal('localStorage', { getItem: key => kept.get(key) ?? null, setItem: (key, value) => kept.set(key, value), removeItem: key => kept.delete(key) })
  return kept
}

it('opens a signed-in page the way a reload does: with the session hint the panel reads', async () => {
  const kept = storage()
  forgetSessionHint()
  await openedWith()
  expect(kept.has(bootSessionKey)).toBe(true)
  expect(hasSessionHint()).toBe(true)
})

it('leaves a signed-out page without the hint', async () => {
  const kept = storage()
  await openedWith({ signedIn: false })
  expect(kept.size).toBe(0)
})
