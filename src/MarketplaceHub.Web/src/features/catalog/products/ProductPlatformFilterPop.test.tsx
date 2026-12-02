import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ProductPlatformFilterPop } from './ProductPlatformFilterPop'

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  document.body.append(container)
})
afterEach(() => { act(() => root?.unmount()); container.remove() })

function render(value: string) {
  const onPick = vi.fn(); const close = vi.fn()
  root = createRoot(container)
  act(() => root.render(<ProductPlatformFilterPop value={value} platforms={[]} onPick={onPick} close={close} />))
  return { onPick, close }
}
const radio = (label: string) => [...container.querySelectorAll<HTMLButtonElement>('[role="radio"]')].find(node => node.getAttribute('title') === label || node.querySelector('.rr-pfp-name')?.textContent === label)!

describe('ProductPlatformFilterPop extra platforms', () => {
  it('lists one chip per unknown name and none for a known platform in any letter case', () => {
    root = createRoot(container)
    act(() => root.render(<ProductPlatformFilterPop value="" platforms={['HEPSIBURADA', 'hepsiburada', 'Shopify', 'SHOPIFY', 'trendyol', 'N11', 'Mağaza A', 'MAĞAZA A', 'mağaza a', ' ']} onPick={vi.fn()} close={vi.fn()} />))
    const scopes = [...container.querySelectorAll('.rr-pfp-scopes [role="radio"]')].map(node => node.getAttribute('title'))
    expect(scopes).toEqual(['Tüm Pazaryerleri', 'Trendyol', 'Hepsiburada', 'N11', 'Pazarama', 'PttAVM', 'Shopify', 'Mağaza A'])
  })
})

describe('ProductPlatformFilterPop', () => {
  it('offers Tümü and one named logo per platform in a radiogroup, and the statuses as one flat list', () => {
    render('')
    const scopes = [...container.querySelectorAll('.rr-pfp-scopes [role="radio"]')].map(node => node.getAttribute('title'))
    expect(scopes).toEqual(['Tüm Pazaryerleri', 'Trendyol', 'Hepsiburada', 'N11', 'Pazarama', 'PttAVM', 'Shopify'])
    expect(container.querySelector('.rr-acc')).toBeNull()
    expect(container.querySelector('.rr-pfp-head')?.textContent).toBe('Herhangi Bir Pazaryerinde')
    expect([...container.querySelectorAll('.rr-pfp-name')].map(node => node.textContent)).toEqual(['Tüm Durumlar', 'Aktif', 'Kısmi', 'Onay Bekliyor', 'Hatalı', 'Pasif', 'Bulunamadı', 'Satışa Kapalı'])
    expect(container.textContent).not.toContain('en az bir pazaryerinde')
  })

  it('applies a status pick at once on any marketplace, or on one after choosing its logo', () => {
    const { onPick, close } = render('')
    act(() => radio('Hatalı').click())
    expect(onPick).toHaveBeenLastCalledWith('ALL:ERROR')
    expect(close).toHaveBeenCalled()
    act(() => radio('N11').click())
    expect(container.querySelector('.rr-pfp-head')?.textContent).toBe('N11')
    act(() => radio('Pasif').click())
    expect(onPick).toHaveBeenLastCalledWith('N11:PASSIVE')
  })

  it('Tüm Durumlar clears the filter and the current value is the checked row', () => {
    const { onPick } = render('PAZARAMA:PARTIAL')
    expect(container.querySelector('.rr-pfp-head')?.textContent).toBe('Pazarama')
    expect(radio('Pazarama').getAttribute('aria-checked')).toBe('true')
    expect(radio('Kısmi').getAttribute('aria-checked')).toBe('true')
    act(() => radio('Tüm Durumlar').click())
    expect(onPick).toHaveBeenLastCalledWith('')
  })

  it('moves between radios with the arrow keys', () => {
    render('')
    const first = radio('Tüm Pazaryerleri'); first.focus()
    act(() => { first.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true })) })
    expect(document.activeElement).toBe(radio('Trendyol'))
  })
})
