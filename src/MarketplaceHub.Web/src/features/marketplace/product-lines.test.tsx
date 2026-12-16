import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { useProductLines } from './product-lines'

let container: HTMLDivElement
let root: Root
let originalMatchMedia: typeof window.matchMedia

function Harness({ total, all }: { total: number; all?: boolean }) {
  const view = useProductLines(total, { all })
  return <div>
    <div className="rr-plines">{Array.from({ length: view.limit }, (_, index) => <p key={index} className="line" />)}</div>
    {view.phone && view.hiddenOnPhone > 0 && <button type="button" id="more" onClick={view.toggleExpanded}>{view.expanded ? 'Daha Az Göster' : `${view.hiddenOnPhone} Ürün Daha`}</button>}
  </div>
}

async function show(total: number, phone: boolean, all = false) {
  window.matchMedia = (
    (query: string) => (
      {
        matches: phone && query === '(max-width: 760px)',
        media: query,
        addEventListener: () => undefined,
        removeEventListener: () => undefined,
        addListener: () => undefined,
        removeListener: () => undefined,
        onchange: null,
        dispatchEvent: () => false
      }
    )
  ) as unknown as typeof window.matchMedia
  root = createRoot(container)
  await act(async () => { root.render(<Harness total={total} all={all} />) })
}

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  originalMatchMedia = window.matchMedia
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  window.matchMedia = originalMatchMedia
  container.remove()
})

describe('useProductLines', () => {
  it('draws every product of a desktop row, with no scroll box and no hint', async () => {
    await show(7, false)
    expect(container.querySelectorAll('.line')).toHaveLength(7)
    expect(container.querySelector('.rr-plines-scroll')).toBeNull()
    expect(container.querySelector('[data-more]')).toBeNull()
  })

  it('shows three products on a phone card and opens the rest with a button, without a scroll box', async () => {
    await show(6, true)
    expect(container.querySelector('.rr-plines-scroll')).toBeNull()
    expect(container.querySelectorAll('.line')).toHaveLength(3)
    const button = container.querySelector<HTMLButtonElement>('#more')!
    expect(button.textContent).toBe('3 Ürün Daha')
    await act(async () => { button.click() })
    expect(container.querySelectorAll('.line')).toHaveLength(6)
    expect(container.querySelector<HTMLButtonElement>('#more')!.textContent).toBe('Daha Az Göster')
  })

  it('needs no button when a phone card has three products or fewer', async () => {
    await show(3, true)
    expect(container.querySelector('#more')).toBeNull()
    expect(container.querySelectorAll('.line')).toHaveLength(3)
  })
  it('draws every product on a phone card too when asked for all of them (Siparişler), with no button', async () => {
    await show(12, true, true)
    expect(container.querySelectorAll('.line')).toHaveLength(12)
    expect(container.querySelector('#more')).toBeNull()
  })
})
