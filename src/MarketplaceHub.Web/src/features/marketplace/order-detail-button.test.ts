import { describe, expect, it } from 'vitest'

// node:fs without @types/node, the way job-categories.test.ts reads files.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
// The URL is built from a variable so the bundler does not turn it into an asset address.
const testFileUrl = import.meta.url

// Which card lines show and where the Detayları Aç button is drawn (phones only) is measured in a browser by
// tests/visual/css-contracts.mjs (orders-cards); this file keeps the markup half of that rule.
describe('order cards on phones open their detail from a button', () => {
  // the order row moved out of OrdersPage.tsx into orders-page/OrderReferenceRow.tsx
  const page = fs.readFileSync(new URL('./orders/orders-page/OrderReferenceRow.tsx', testFileUrl), 'utf8')
  it('no longer open the detail sheet from a tap anywhere on the card', () => {
    expect(page).toContain('<tr ref={rowRef} className={rowClasses || undefined}>')
    expect(page).not.toMatch(/<tr ref=\{rowRef\}[^>]*onClick/)
  })
  it('put a Detayları Aç button in the action row', () => {
    expect(page).toMatch(/className="rr-btn rr-detail-open"[^>]*onClick=\{\(\) => setDetailOpen\(true\)\}>Detayları Aç</)
    expect(page.match(/\{detailOpenButton\}/g)).toHaveLength(2)
  })
})
