import { describe, expect, it } from 'vitest'
import { hepsiburadaNarrowContentBulkEnabled } from './hepsiburada-narrow-content'

// node:fs without @types/node, as validate-editor.test.ts reads files.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
const testFileUrl = import.meta.url

describe('Hepsiburada narrow content', () => {
  it('opens for the Ürünler list only when the API does', () => {
    const source = fs.readFileSync(new URL('../../../../../MarketplaceHub.Application/HepsiburadaNarrowContent.cs', testFileUrl), 'utf8')
    expect(/public const bool BulkEnabled = (true|false);/.exec(source)?.[1]).toBe(String(hepsiburadaNarrowContentBulkEnabled))
  })
})
