import { describe, expect, it } from 'vitest'

// A versioned Idempotency-Key (one per record version) must go through sendWithVersionedIdempotencyKey: sent raw, a
// retry after any HTTP answer reuses the key and gets the stored refusal back, or 409 IDEMPOTENCY_RESULT_UNKNOWN after a
// 5xx (G4, 20 Oct; six calls were still raw on 24 Oct). Every source file is read as text and checked.
const sources = import.meta.glob(['../**/*.ts', '../**/*.tsx', '!../**/*.test.ts', '!../**/*.test.tsx'], { query: '?raw', import: 'default', eager: true }) as Record<string, string>
const raw = /'Idempotency-Key':\s*(versionedIdempotencyKey\(|`[^`]*:v\$\{)/
// A key fixed for a window's life (a ref) replays the first refusal on every retry and refuses a changed choice (scan O-5):
// a window sends through sendWindowRequest instead.
const fixed = /'Idempotency-Key':\s*\w+\.current\b/

describe('versioned idempotency keys', () => {
  it('are never written straight into a request header', () => {
    expect(Object.keys(sources).length).toBeGreaterThan(50)
    const offenders = Object.entries(sources).filter(([, text]) => raw.test(text)).map(([file]) => file)
    expect(offenders).toEqual([])
  })

  it("are never fixed for a window's life", () => {
    expect(Object.entries(sources).filter(([, text]) => fixed.test(text)).map(([file]) => file)).toEqual([])
  })
})
