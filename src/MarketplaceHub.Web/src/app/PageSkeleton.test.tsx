import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { cleanup, render } from '../test/render'
import { bootLayoutKey } from '../shared/boot'
import { PageSkeleton, ShellSkeleton, skeletonKindFor } from './PageSkeleton'

beforeEach(() => { localStorage.clear(); window.history.replaceState(null, '', '/orders') })
afterEach(() => { cleanup(); localStorage.clear(); window.history.replaceState(null, '', '/') })

const blocksOf = (host: HTMLElement) => [...host.querySelectorAll<HTMLElement>('[data-route-skeleton] .rv-sk')]

describe('PageSkeleton', () => {
  it('draws the blocks this address showed last in a window this wide, each where it stood', () => {
    localStorage.setItem(bootLayoutKey, JSON.stringify({ '/orders': { width: window.innerWidth, pinned: true, blocks: [[0, 52], [16, 90], [16, 160], [16, 2912]] } }))
    const { host } = render(<PageSkeleton kind="orders" />)
    // One column of their own: the content area's gap (set !important on phones) does not come between them.
    expect(host.querySelectorAll('[data-route-skeleton] > *')).toHaveLength(1)
    expect(blocksOf(host).map(block => [block.className, block.style.marginTop, block.style.height])).toEqual([
      ['rv-sk rv-sk-head', '0px', '52px'], ['rv-sk rv-sk-orders-cards', '16px', '90px'], ['rv-sk rv-sk-filters', '16px', '160px'], ['rv-sk rv-sk-panel', '16px', '2912px'],
    ])
  })

  it('draws its fixed blocks without a kept layout, or with one kept at another width or menu state', () => {
    localStorage.setItem(bootLayoutKey, JSON.stringify({ '/orders': { width: window.innerWidth + 1, pinned: true, blocks: [[0, 52]] } }))
    const { host } = render(<PageSkeleton kind="orders" />)
    expect(blocksOf(host).map(block => block.className)).toEqual(['rv-sk rv-sk-head', 'rv-sk rv-sk-orders-cards', 'rv-sk rv-sk-filters', 'rv-sk rv-sk-panel'])
    expect(blocksOf(host).every(block => block.style.height === '')).toBe(true)
    cleanup()
    localStorage.setItem('ravencia.sidebarPinned', 'false')
    localStorage.setItem(bootLayoutKey, JSON.stringify({ '/orders': { width: window.innerWidth, pinned: true, blocks: [[0, 52]] } }))
    expect(blocksOf(render(<PageSkeleton kind="orders" />).host)).toHaveLength(4)
  })

  it('picks the blocks of the main pages by address', () => {
    expect(['/orders', '/products/', '/returns', '/invoices', '/', '/dashboard', '/reports', '/jobs'].map(skeletonKindFor)).toEqual(['orders', 'products', 'list', 'list', 'dashboard', 'dashboard', 'reports', 'plain'])
  })

  it('frames the workspace at the menu width the shell opens with', () => {
    localStorage.setItem('ravencia.sidebarPinned', 'false')
    const { host } = render(<ShellSkeleton pathname="/reports" />)
    expect(host.querySelector('[data-shell-skeleton]')!.className).toContain('sidebar-collapsed')
    expect(host.querySelector('main > header.rv-topbar')).not.toBeNull()
    expect(blocksOf(host)[0].className).toBe('rv-sk rv-sk-head-tall')
  })
})
