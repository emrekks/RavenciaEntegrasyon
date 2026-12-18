import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { bulkActions, bulkGroups, type BulkAction, type BulkContext, type BulkPanelProps } from './bulk-actions'
import { ProductSelectionGroups, ProductSelectionPhone } from './ProductSelectionBar'

function contextFixture(overrides: Partial<BulkContext> = {}): BulkContext {
  return {
    ids: ['p1', 'p2'],
    cardCount: 2,
    elevatedDenied: false,
    updateMenu: { disabled: false, detail: 'Seçili ürünlerin güncellemesini gönder' },
    activate: { targets: 1, already: 1, drafts: 0 },
    archive: { targets: 1, already: 1, drafts: 0 },
    deleteDenied: false,
    tagCards: [],
    open: { publish: vi.fn(), update: vi.fn(), resendStock: vi.fn(), compare: vi.fn(), editPrice: vi.fn(), editStock: vi.fn(), assignField: vi.fn(), activate: vi.fn(), archive: vi.fn(), remove: vi.fn(), openSale: vi.fn(), closeSale: vi.fn() },
    ...overrides
  }
}

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  container.className = 'rr-pbulk'
  document.body.append(container)
  root = createRoot(container)
})
afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

const draw = (node: React.ReactNode) => act(() => root.render(node))
// The wide bar's buttons (the medium bar's second Diğer and the narrow bar's İşlemler are drawn too, hidden by the stylesheet).
const wideTriggers = () => Array.from(container.querySelectorAll<HTMLButtonElement>('.pbulk-anchor:not(.pbulk-medium, .pbulk-narrow) > .pbulk-trigger'))
const trigger = (label: string) => wideTriggers().find(button => button.textContent === label)!
const items = () => Array.from(container.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
const item = (label: string) => items().find(button => button.querySelector('b')?.textContent === label)!
const labels = () => items().map(button => button.querySelector('b')?.textContent)
const key = (target: Element, name: string) => act(() => { target.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true })) })

describe('the selection bar', () => {
  it('shows the five group buttons, each a menu button (Etiket opens its tag list, a dialog)', () => {
    draw(<ProductSelectionGroups context={contextFixture()} />)
    expect(wideTriggers().map(button => button.textContent)).toEqual(['Düzenle', 'Pazaryeri', 'Etiket', 'Durum', 'Diğer'])
    for (const button of wideTriggers()) {
      expect(button.getAttribute('aria-haspopup')).toBe(button.textContent === 'Etiket' ? 'dialog' : 'menu')
      expect(button.getAttribute('aria-expanded')).toBe('false')
    }
    expect(items()).toHaveLength(0)
  })

  it('lists each group\'s actions in order, with their descriptions', () => {
    draw(<ProductSelectionGroups context={contextFixture()} />)
    const expected: Record<string, string[]> = {
      Düzenle: ['Fiyat Düzenle', 'Stok Düzenle', 'Değer Ata'], Pazaryeri: ['Yayınla', 'Güncelle', 'Stok ve Fiyatı Yeniden Gönder', 'Karşılaştır'],
      Durum: ['Satışa Aç', 'Pazaryerinde Satışa Aç', 'Satışa Kapat', 'Pazaryerinde Satışa Kapat'], Diğer: ['Seçili Ürünleri Sil']
    }
    for (const [group, actions] of Object.entries(expected)) {
      act(() => trigger(group).click())
      expect(trigger(group).getAttribute('aria-expanded')).toBe('true')
      expect(labels()).toEqual(actions)
      expect(container.querySelector('[role="menu"]')?.getAttribute('aria-label')).toBe(`${group} işlemleri`)
      act(() => trigger(group).click())
    }
    act(() => trigger('Pazaryeri').click())
    // The read-only Karşılaştır sits apart, below the actions that write.
    expect(item('Karşılaştır').previousElementSibling?.tagName).toBe('HR')
    expect(item('Stok ve Fiyatı Yeniden Gönder').querySelector('small')?.textContent).toBe('Pazaryerinde yanlış görünen stok ve fiyatı yeniden yaz')
  })

  it('calls the very handler of each action once and closes the menu', () => {
    const handlerOf: Record<string, keyof BulkContext['open']> = {
      'Fiyat Düzenle': 'editPrice', 'Stok Düzenle': 'editStock', 'Değer Ata': 'assignField',
      Yayınla: 'publish', Güncelle: 'update', 'Stok ve Fiyatı Yeniden Gönder': 'resendStock', Karşılaştır: 'compare', 'Satışa Aç': 'activate', 'Satışa Kapat': 'archive', 'Seçili Ürünleri Sil': 'remove'
    }
    const groupOf = Object.fromEntries(bulkActions.map(action => [action.label, bulkGroups.find(group => group.id === action.group)!.label]))
    for (const [label, handler] of Object.entries(handlerOf)) {
      const context = contextFixture()
      draw(<ProductSelectionGroups context={context} />)
      act(() => trigger(groupOf[label]).click())
      act(() => item(label).click())
      expect(context.open[handler], label).toHaveBeenCalledTimes(1)
      expect(Object.values(context.open).filter(spy => (spy as ReturnType<typeof vi.fn>).mock.calls.length).length).toBe(1)
      expect(items()).toHaveLength(0)
    }
  })

  it('draws a disabled action with its reason and does nothing on a press', () => {
    const context = contextFixture({ activate: { targets: 0, already: 2, drafts: 0 }, elevatedDenied: true, deleteDenied: true })
    draw(<ProductSelectionGroups context={context} />)
    act(() => trigger('Durum').click())
    expect(item('Satışa Aç').disabled).toBe(true)
    expect(item('Satışa Aç').querySelector('small')?.textContent).toBe('Seçili ürünlerin hepsi zaten satışa açık')
    act(() => item('Satışa Aç').click())
    expect(context.open.activate).not.toHaveBeenCalled()
    act(() => trigger('Durum').click())
    act(() => trigger('Diğer').click())
    expect(item('Seçili Ürünleri Sil').disabled).toBe(true)
    expect(item('Seçili Ürünleri Sil').textContent).toContain('yalnız hesap sahibi ve yöneticiler silebilir')
  })

  it('marks the danger actions red', () => {
    draw(<ProductSelectionGroups context={contextFixture()} />)
    act(() => trigger('Durum').click())
    expect(item('Satışa Kapat').classList.contains('rr-danger')).toBe(true)
    expect(item('Satışa Aç').classList.contains('rr-danger')).toBe(false)
    act(() => trigger('Durum').click())
    act(() => trigger('Diğer').click())
    expect(item('Seçili Ürünleri Sil').classList.contains('rr-danger')).toBe(true)
  })

  // selection-bar.css: below 920 px of bar the .pbulk-wide buttons hide and the .pbulk-medium Diğer shows.
  it('keeps the first two groups on a medium bar and puts the rest into Diğer under their titles', () => {
    draw(<ProductSelectionGroups context={contextFixture()} />)
    const anchors = Array.from(container.querySelectorAll('.pbulk-anchor'))
    const tier = (anchor: Element) => ['wide', 'medium', 'narrow'].find(name => anchor.classList.contains(`pbulk-${name}`)) ?? 'always'
    expect(anchors.map(anchor => [anchor.querySelector('.pbulk-trigger')?.textContent, tier(anchor)])).toEqual([
      ['Düzenle', 'always'], ['Pazaryeri', 'always'], ['Etiket', 'wide'], ['Durum', 'wide'], ['Diğer', 'wide'], ['Diğer', 'medium'], ['İşlemler', 'narrow']
    ])
    act(() => container.querySelector<HTMLButtonElement>('.pbulk-medium > .pbulk-trigger')!.click())
    expect(Array.from(container.querySelectorAll('.pbulk-title')).map(title => title.textContent)).toEqual(['Etiket', 'Durum', 'Diğer'])
    expect(labels()).toEqual(['Etiketler', 'Satışa Aç', 'Pazaryerinde Satışa Aç', 'Satışa Kapat', 'Pazaryerinde Satışa Kapat', 'Seçili Ürünleri Sil'])
    // Etiketler is a panel item: it stays in the menu's place (the list comes back with the panel's own close).
    expect(item('Etiketler').getAttribute('aria-haspopup')).toBe('dialog')
  })

  // selection-bar.css: below 700 px inside the bar every group button hides and the one .pbulk-narrow İşlemler shows.
  it('puts every group under its title into the one İşlemler button of a narrow bar', () => {
    draw(<ProductSelectionGroups context={contextFixture()} />)
    act(() => container.querySelector<HTMLButtonElement>('.pbulk-narrow > .pbulk-trigger')!.click())
    expect(Array.from(container.querySelectorAll('.pbulk-title')).map(title => title.textContent)).toEqual(['Düzenle', 'Pazaryeri', 'Etiket', 'Durum', 'Diğer'])
    expect(labels()).toEqual(bulkActions.map(action => action.label))
  })

  it('opens from the keyboard, walks the enabled items with the arrows and gives the focus back on Escape', () => {
    draw(<ProductSelectionGroups context={contextFixture({ elevatedDenied: true })} />)
    const edit = trigger('Düzenle')
    act(() => edit.focus())
    key(edit, 'ArrowDown')
    expect(edit.getAttribute('aria-expanded')).toBe('true')
    expect(document.activeElement).toBe(item('Fiyat Düzenle'))
    const menu = container.querySelector('[role="menu"]')!
    key(menu, 'ArrowDown')
    expect(document.activeElement).toBe(item('Stok Düzenle'))
    // Değer Ata is off for this role: the arrows pass it and come round to the first item.
    key(menu, 'ArrowDown')
    expect(document.activeElement).toBe(item('Fiyat Düzenle'))
    key(menu, 'End')
    expect(document.activeElement).toBe(item('Stok Düzenle'))
    key(menu, 'Home')
    expect(document.activeElement).toBe(item('Fiyat Düzenle'))
    key(document.activeElement!, 'Escape')
    expect(items()).toHaveLength(0)
    expect(document.activeElement).toBe(trigger('Düzenle'))
  })

  it('runs an item chosen from the keyboard and gives the focus back to its group button', () => {
    const context = contextFixture()
    draw(<ProductSelectionGroups context={context} />)
    act(() => trigger('Pazaryeri').click())
    act(() => { item('Yayınla').dispatchEvent(new MouseEvent('click', { bubbles: true, detail: 0 })) })
    expect(context.open.publish).toHaveBeenCalledTimes(1)
    expect(document.activeElement).toBe(trigger('Pazaryeri'))
  })
})

describe('the selection bar on a phone', () => {
  // StickyActionBar puts the bar's buttons in the dock's task bar; the sheet is drawn on the page body.
  const Phone = ({ context, active = true }: { context: BulkContext; active?: boolean }) => <div className="rv-taskbar-actions">{active && <ProductSelectionPhone context={context} />}</div>
  const sheet = () => document.body.querySelector('.rr-layer > .pbulk-sheet')

  it('opens every group as a titled section of one sheet from İşlemler, and closes on Escape', () => {
    draw(<Phone context={contextFixture()} />)
    const button = container.querySelector<HTMLButtonElement>('.rv-taskbar-actions button')!
    expect(button.textContent).toBe('İşlemler')
    expect(button.getAttribute('aria-haspopup')).toBe('menu')
    act(() => button.click())
    expect(button.getAttribute('aria-expanded')).toBe('true')
    expect(container.contains(sheet())).toBe(false)
    expect(sheet()!.classList.contains('rr-anchor')).toBe(true)
    expect(sheet()!.querySelector(':scope > .rr-menu[role="menu"]')).not.toBeNull()
    expect(Array.from(sheet()!.querySelectorAll('.pbulk-title')).map(title => title.textContent)).toEqual(['Düzenle', 'Pazaryeri', 'Etiket', 'Durum', 'Diğer'])
    const sheetItems = Array.from(sheet()!.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
    expect(sheetItems.map(button => button.querySelector('b')?.textContent)).toEqual(bulkActions.map(action => action.label))
    expect(document.activeElement).toBe(sheetItems[0])
    key(document.activeElement!, 'Escape')
    expect(sheet()).toBeNull()
    expect(document.activeElement).toBe(button)
  })

  it('runs an item and closes the sheet; an emptied selection takes the sheet with it', () => {
    const context = contextFixture()
    draw(<Phone context={context} />)
    act(() => container.querySelector<HTMLButtonElement>('.rv-taskbar-actions button')!.click())
    act(() => Array.from(sheet()!.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(button => button.textContent?.includes('Satışa Kapat'))!.click())
    expect(context.open.archive).toHaveBeenCalledTimes(1)
    expect(sheet()).toBeNull()
    act(() => container.querySelector<HTMLButtonElement>('.rv-taskbar-actions button')!.click())
    draw(<Phone context={context} active={false} />)
    expect(sheet()).toBeNull()
    draw(<Phone context={context} />)
    expect(sheet()).toBeNull()
  })
})

// A searchable list is a panel (the registry's own Etiket group is one: BulkTagPanel.test.tsx). These draw a stand-in panel
// in the registry's place, so the bar's two ways of opening one are pinned apart from the tag list itself.
describe('a group that opens a panel', () => {
  const otherActions = bulkActions.filter(action => action.group !== 'tags')
  const otherGroups = bulkGroups.filter(group => group.id !== 'tags')
  function TagPanel({ context, close, back }: BulkPanelProps) {
    return <div><span>{context.ids.length} ürün</span><button type="button" onClick={back}>Geri</button><button type="button" onClick={close}>Kapat</button></div>
  }
  const tagGroup = { id: 'tags', label: 'Etiket', order: 25 }

  it('opens the panel straight from the group button when it is the group\'s only action', () => {
    const tags: BulkAction = { id: 'tags.edit', group: 'tags', label: 'Etiketler', description: 'Etiket ekle veya çıkar', icon: 'price', order: 10, availability: () => ({ enabled: true }), panel: TagPanel }
    draw(<ProductSelectionGroups context={contextFixture()} actions={[...otherActions, tags]} groups={[...otherGroups, tagGroup]} />)
    expect(wideTriggers().map(button => button.textContent)).toEqual(['Düzenle', 'Pazaryeri', 'Etiket', 'Durum', 'Diğer'])
    expect(trigger('Etiket').getAttribute('aria-haspopup')).toBe('dialog')
    act(() => trigger('Etiket').click())
    expect(container.querySelector('[role="dialog"][aria-label="Etiketler"]')?.textContent).toContain('2 ürün')
    act(() => Array.from(container.querySelectorAll<HTMLButtonElement>('[role="dialog"] button')).find(button => button.textContent === 'Kapat')!.click())
    expect(container.querySelector('[role="dialog"]')).toBeNull()
  })

  it('shows a panel item\'s panel in place of the list and comes back to the list', () => {
    const assign: BulkAction = { id: 'tags.assign', group: 'tags', label: 'Etiket Ata', description: 'Seçili ürünlere etiket ekle', icon: 'price', order: 10, availability: () => ({ enabled: true }), panel: TagPanel }
    const remove: BulkAction = { ...assign, id: 'tags.remove', label: 'Etiket Kaldır', description: 'Seçili ürünlerden etiket çıkar', order: 20 }
    draw(<ProductSelectionGroups context={contextFixture()} actions={[...otherActions, assign, remove]} groups={[...otherGroups, tagGroup]} />)
    act(() => trigger('Etiket').click())
    expect(labels()).toEqual(['Etiket Ata', 'Etiket Kaldır'])
    act(() => item('Etiket Ata').click())
    expect(container.querySelector('[role="dialog"][aria-label="Etiket Ata"]')).not.toBeNull()
    act(() => Array.from(container.querySelectorAll<HTMLButtonElement>('[role="dialog"] button')).find(button => button.textContent === 'Geri')!.click())
    expect(labels()).toEqual(['Etiket Ata', 'Etiket Kaldır'])
  })
})
