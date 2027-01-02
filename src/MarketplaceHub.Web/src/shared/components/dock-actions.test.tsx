import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render } from '../../test/render'
import { DockActions, DockContext, type DockHost } from './dock-actions'

// The task bar's row in a 200 px bar (152 px beside the Diğer button): every button takes 90 px, and each reading of the row's width is counted.
let readings = 0
beforeEach(() => {
  readings = 0
  vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockImplementation(() => document.querySelector('.rv-taskbar-more') ? 152 : 200)
  vi.spyOn(HTMLElement.prototype, 'scrollWidth', 'get').mockImplementation(function (this: HTMLElement) {
    readings++
    return this.querySelectorAll('button:not([data-dock-other])').length * 90
  })
})
afterEach(() => { cleanup(); vi.restoreAllMocks(); document.body.replaceChildren() })

function dock() {
  const actionsEl = document.body.appendChild(document.createElement('div'))
  let id = ''
  const host = (own = true): DockHost => ({ phone: true, actionsEl, infoEl: null, topId: own ? id : null, register: value => { id = value; return () => {} } })
  const page = (names: string[], own = true) => <DockContext.Provider value={host(own)}><DockActions label="Ürün">{names.map(name => <button key={name} type="button">{name}</button>)}</DockActions></DockContext.Provider>
  const view = render(page([], false))
  return { actionsEl, show: (names: string[], own = true) => view.rerender(page(names, own)) }
}
const shown = (element: HTMLElement) => [...element.querySelectorAll('.rv-taskbar-group button:not([data-dock-other])')].map(button => button.textContent)

describe('DockActions', () => {
  it('measures the row again only when it changed', () => {
    const { actionsEl, show } = dock()
    show(['Kaydet', 'Yayınla'])
    expect(readings).toBeGreaterThan(0)
    const first = readings
    show(['Kaydet', 'Yayınla'])
    show(['Kaydet', 'Yayınla'])
    expect(readings).toBe(first)
    expect(shown(actionsEl)).toEqual(['Kaydet', 'Yayınla'])
    show(['Kaydet', 'Yayınla', 'Sil'])
    expect(readings).toBeGreaterThan(first)
    expect(shown(actionsEl)).toHaveLength(1)
    expect(actionsEl.querySelector('.rv-taskbar-more-button')).not.toBeNull()
    show(['Kaydet'])
    expect(shown(actionsEl)).toEqual(['Kaydet'])
    expect(actionsEl.querySelector('.rv-taskbar-more-button')).toBeNull()
  })

  it('fits the row again after a turned screen and when the bar comes back', () => {
    const { actionsEl, show } = dock()
    show(['Kaydet', 'Yayınla', 'Sil'])
    const fit = () => actionsEl.querySelector('.rv-taskbar-group')?.getAttribute('data-dock-fit')
    expect(fit()).toBe('2')
    const before = readings
    window.dispatchEvent(new Event('resize'))
    show(['Kaydet', 'Yayınla', 'Sil'])
    expect(readings).toBeGreaterThan(before)
    show(['Kaydet', 'Yayınla', 'Sil'], false)
    expect(fit()).toBeUndefined()
    show(['Kaydet', 'Yayınla', 'Sil'])
    expect(fit()).toBe('2')
  })
})
