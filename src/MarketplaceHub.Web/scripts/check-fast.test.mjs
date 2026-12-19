// @vitest-environment node
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'
import { fastChecks, nodeArguments, testCodeLeaks } from './check-fast.mjs'
import { FIXTURE_SENTINEL } from '../tests/visual/fixtures/sentinel.mjs'

const scripts = JSON.parse(readFileSync(resolve(import.meta.dirname, '..', 'package.json'), 'utf8')).scripts

describe('check:fast', () => {
  it('runs each listed check exactly as its npm script, a plain node command, and is an npm script itself', () => {
    for (const name of fastChecks) expect(nodeArguments(scripts[name] ?? ''), name).not.toBeNull()
    expect(nodeArguments(scripts['check:api-types'])).toEqual(['scripts/generate-api-types.mjs', '--check'])
    expect(scripts['check:fast']).toBe('node scripts/check-fast.mjs')
  })

  it('leaves out what needs a build or a browser: a command that is not a plain node call is refused', () => {
    expect(nodeArguments('vite build --logLevel warn && node tests/visual/smoke.mjs')).toBeNull()
    expect(nodeArguments('tsc -b')).toBeNull()
    expect(fastChecks).not.toContain('check:no-test-code')
    expect(fastChecks).not.toContain('check:bundle')
  })
})

describe('test code in the shipped source', () => {
  it('finds a fixture marker, the API mock, a Playwright route and an import from tests/ in a non-test source file', () => {
    expect(testCodeLeaks({
      'src/features/a/A.tsx': `const marker = '${FIXTURE_SENTINEL}'`,
      'src/features/b/b.ts': "import { installApiMock } from './mock'",
      'src/features/c/c.ts': "await page.route('**/api/**', route => route.fulfill())",
      'src/features/d/d.ts': "import { orders } from '../../../tests/visual/fixtures/sales.mjs'",
      'src/features/e/e.ts': "const fixtures = await import('../../tests/visual/fixtures/catalog.mjs')",
    })).toEqual([
      `src/features/a/A.tsx: "${FIXTURE_SENTINEL}"`,
      'src/features/b/b.ts: "installApiMock"',
      'src/features/c/c.ts: "page.route"',
      'src/features/d/d.ts: imports ../../../tests/visual/fixtures/sales.mjs',
      'src/features/e/e.ts: imports ../../tests/visual/fixtures/catalog.mjs',
    ])
  })

  it('leaves test files, test helpers and look-alike names alone', () => {
    expect(testCodeLeaks({
      'src/features/a/A.test.tsx': "import { orders } from '../../../tests/visual/fixtures/sales.mjs'; installApiMock()",
      'src/test/render.tsx': "await page.route('x')",
      'src/a/__tests__/b.ts': "import x from '../tests/x'",
      'src/features/f/f.ts': "import { contests } from './contests'; import { pageRoute } from '../latest/routes'",
    })).toEqual([])
  })
})
