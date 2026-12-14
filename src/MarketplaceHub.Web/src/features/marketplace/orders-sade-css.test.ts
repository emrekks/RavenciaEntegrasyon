import { describe, expect, it } from 'vitest'

// node:fs without @types/node, the way job-categories.test.ts reads files.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
// The URL is built from a variable so the bundler does not turn it into an asset address.
const testFileUrl = import.meta.url

// The card CSS (the late shipping line, the Detayları Aç button drawn on phones only) is measured in a browser: tests/visual/css-contracts.mjs, contract orders-cards.
describe('order cards on phones open their detail from a button', () => {
  // the order row moved out of OrdersPage.tsx into orders-page/OrderReferenceRow.tsx
  const page = fs.readFileSync(new URL('./orders/orders-page/OrderReferenceRow.tsx', testFileUrl), 'utf8')
  it('no longer open the detail sheet from a tap anywhere on the card', () => {
    expect(page).toContain('<tr ref={rowRef} className={rowClasses || undefined}>')
    expect(page).not.toMatch(/<tr ref=\{rowRef\}[^>]*onClick/)
  })
  it('put a Detayları Aç button in the action row (shown on phones only: contract orders-cards)', () => {
    expect(page).toMatch(/className="rr-btn rr-detail-open"[^>]*onClick=\{\(\) => setDetailOpen\(true\)\}>Detayları Aç</)
    expect(page.match(/\{detailOpenButton\}/g)).toHaveLength(2)
  })
})
