import { describe, expect, it } from 'vitest'

// A versioned Idempotency-Key (one per record version) must go through sendWithVersionedIdempotencyKey: sent raw, a
// retry after any HTTP answer reuses the key and gets the stored refusal back, or 409 IDEMPOTENCY_RESULT_UNKNOWN after a
// 5xx (G4, 20 Oct; six calls were still raw on 24 Oct). Every source file is read as text and checked.
const sources = import.meta.glob(['../**/*.ts', '../**/*.tsx', '!../**/*.test.ts', '!../**/*.test.tsx'], { query: '?raw', import: 'default', eager: true }) as Record<string, string>
const raw = /'Idempotency-Key':\s*(versionedIdempotencyKey\(|`[^`]*:v\$\{)/
// A key fixed for a window's life (a ref) replays the first refusal on every retry and refuses a changed choice (scan O-5):
// a window sends through sendWindowRequest instead.
// The same for a key written as a text (directly or through a constant of the file): it is the same on every press
// unless it is made with newIdempotencyKey, randomUUID or the clock.
const header = /["']Idempotency-Key["']\s*[:,]\s*(\w+\.current\b|'[^'\n]*'|"[^"\n]*"|`[^`]*`|\w+\b)/g
const fresh = /newIdempotencyKey|randomUUID|Date\.now/
const isFixed = (value: string, text: string): boolean => {
  if (value.endsWith('.current')) return true
  if (/^['"`]/.test(value)) return !fresh.test(value)
  const constant = new RegExp(`const ${value}\\s*=\\s*(['"\`][^\\n]*)`).exec(text)
  return !!constant && !fresh.test(constant[1])
}
// Cancel requests keyed by the run alone, not fixed yet. Entries are only ever removed.
const knownFixed = ['../features/catalog/products/ProductsPage.tsx', '../features/operations/MarketplaceComparisonResult.tsx']

describe('versioned idempotency keys', () => {
  it('are never written straight into a request header', () => {
    expect(Object.keys(sources).length).toBeGreaterThan(50)
    const offenders = Object.entries(sources).filter(([, text]) => raw.test(text)).map(([file]) => file)
    expect(offenders).toEqual([])
  })

  it("are never fixed for a window's life or written as an unchanging text", () => {
    const offenders = Object.entries(sources).flatMap(([file, text]) =>
      [...text.matchAll(header)].filter(match => isFixed(match[1], text)).map(() => file))
    expect(offenders.filter(file => !knownFixed.includes(file))).toEqual([])
  })
})
