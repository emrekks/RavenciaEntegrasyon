import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { testProduct, testVariant } from '../../../test/product'
import { BulkStatusModal } from './BulkStatusModal'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(() => { act(() => root.unmount()); container.remove() })

// One card per model; the window draws the first six and counts the rest.
const models = (count: number) => Array.from({ length: count }, (_, index) => testProduct({ id: `p${index}`, title: `Ürün ${index}`, modelCode: `M${index}`, variants: [testVariant({ id: `v${index}`, modelCode: `M${index}` })] }))
function render(count: number, progress: { done: number; total: number } | null = null) {
  const records = models(count)
  act(() => root.render(<BulkStatusModal request={{ productIds: records.map(record => record.id), status: 'ACTIVE', records }} recordOf={() => undefined} progress={progress} onClose={() => undefined} onConfirm={() => undefined} />))
}
const leads = () => Array.from(document.body.querySelectorAll('.rr-lead')).map(line => line.textContent)

describe('BulkStatusModal texts', () => {
  it('counts the models past the sixth', () => {
    render(1006)
    expect(leads()).toContain('ve 1.000 model daha')
  })

  it('has no such line for six models', () => {
    render(6)
    expect(leads().filter(line => line?.includes('model daha'))).toEqual([])
  })

  it('counts models when the records are known and colour cards when none is', () => {
    render(2)
    expect(document.body.textContent).toContain('2 model satışa açılacak.')
    act(() => root.render(<BulkStatusModal request={{ productIds: ['x1', 'x2', 'x3'], status: 'ACTIVE' }} recordOf={() => undefined} progress={null} onClose={() => undefined} onConfirm={() => undefined} />))
    expect(document.body.textContent).toContain('3 renk kartı satışa açılacak.')
    expect(document.body.textContent).not.toContain('model satışa açılacak.')
  })

  it('says how many colour cards are done while it runs', () => {
    render(1, { done: 1500, total: 2000 })
    expect(document.body.querySelector('.rr-note[role="status"]')?.textContent).toBe('1.500 / 2.000 renk kartı güncellendi')
  })
})
