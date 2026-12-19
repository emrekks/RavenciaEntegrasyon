import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { bulkActions, bulkGroups, type BulkAction, type BulkContext, type BulkPanelProps } from './bulk-actions'
import { ProductFilterBulk, ProductSelectionMega, ProductSelectionPhone } from './ProductSelectionBar'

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
    open: { publish: vi.fn(), update: vi.fn(), resendStock: vi.fn(), compare: vi.fn(), editPrice: vi.fn(), editStock: vi.fn(), assignField: vi.fn(), activate: vi.fn(), archive: vi.fn(), remove: vi.fn(), updateSale: vi.fn() },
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
const button = () => container.querySelector<HTMLButtonElement>('.pbulk-open')!
const mega = () => container.querySelector<HTMLElement>('.pbulk-mega')
const items = () => Array.from(container.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
const item = (label: string) => items().find(entry => entry.querySelector('b')?.textContent === label)!
const labels = () => items().map(entry => entry.querySelector('b')?.textContent)
const open = () => act(() => button().click())
const key = (target: Element, name: string) => act(() => { target.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true })) })

describe('the selection bar', () => {
  it('shows one Toplu İşlemler button with the card count and nothing else until it is opened', () => {
    draw(<ProductSelectionMega context={contextFixture({ cardCount: 3 })} />)
    expect(container.querySelectorAll('button')).toHaveLength(1)
    expect(button().textContent).toBe('Toplu İşlemler (3)')
    expect(button().getAttribute('aria-haspopup')).toBe('menu')
    expect(button().getAttribute('aria-expanded')).toBe('false')
    expect(button().getAttribute('aria-controls')).toBeTruthy()
    expect(mega()).toBeNull()
  })

  it('opens a panel of four columns, a titled group per category, with every action and its description', () => {
    draw(<ProductSelectionMega context={contextFixture()} />)
    open()
    expect(button().getAttribute('aria-expanded')).toBe('true')
    expect(mega()!.id).toBe(button().getAttribute('aria-controls'))
    const menu = container.querySelector('[role="menu"]')!
    expect(menu.getAttribute('aria-label')).toBe('Toplu işlemler')
    const columns = Array.from(container.querySelectorAll('.pbulk-col'))
    const groupsOf = (column: Element) => Array.from(column.querySelectorAll('[role="group"]')).map(group => group.querySelector('.pbulk-cat-head b')?.textContent)
    expect(columns.map(groupsOf)).toEqual([['Düzenle'], ['Pazaryeri'], ['Durum'], ['Etiket', 'Diğer']])
    // Every group is named by its heading and says how many actions it holds.
    for (const group of Array.from(container.querySelectorAll('[role="group"]'))) {
      expect(document.getElementById(group.getAttribute('aria-labelledby')!)).toBe(group.querySelector('.pbulk-cat-head'))
    }
    expect(Array.from(container.querySelectorAll('.pbulk-cat-head em')).map(count => count.textContent)).toEqual(['3 İşlem', '4 İşlem', '3 İşlem', '1 İşlem', '1 İşlem'])
    expect(labels()).toEqual([
      'Fiyat Düzenle', 'Stok Düzenle', 'Değer Ata', 'Yayınla', 'Ürün Bilgilerini Güncelle', 'Stok ve Fiyatı Gönder', 'Karşılaştır',
      'Satışa Aç', 'Satış Durumunu Güncelle', 'Satışa Kapat', 'Etiketler', 'Seçili Ürünleri Sil'
    ])
    expect(item('Stok ve Fiyatı Gönder').querySelector('small')?.textContent).toBe('Pazaryerinde yanlış görünen stok ve fiyatı yeniden yaz')
    expect(item('Fiyat Düzenle').querySelector('svg')).not.toBeNull()
    // The foot: how many actions the selection has, and the key that closes the panel. No middle dot anywhere in the panel.
    expect(container.querySelector('.pbulk-foot')!.textContent).toBe('2 ürün kartı için 12 işlemEsc Kapat')
    expect(mega()!.textContent).not.toContain(' · ')
  })

  it('calls the very handler of each action once and closes the panel', () => {
    const handlerOf: Record<string, keyof BulkContext['open']> = {
      'Fiyat Düzenle': 'editPrice', 'Stok Düzenle': 'editStock', 'Değer Ata': 'assignField',
      Yayınla: 'publish', 'Ürün Bilgilerini Güncelle': 'update', 'Stok ve Fiyatı Gönder': 'resendStock', Karşılaştır: 'compare', 'Satışa Aç': 'activate', 'Satışa Kapat': 'archive',
      'Satış Durumunu Güncelle': 'updateSale', 'Seçili Ürünleri Sil': 'remove'
    }
    for (const [label, handler] of Object.entries(handlerOf)) {
      const context = contextFixture()
      draw(<ProductSelectionMega context={context} />)
      open()
      act(() => item(label).click())
      expect(context.open[handler], label).toHaveBeenCalledTimes(1)
      expect(Object.values(context.open).filter(spy => (spy as ReturnType<typeof vi.fn>).mock.calls.length).length).toBe(1)
      expect(mega()).toBeNull()
      expect(button().getAttribute('aria-expanded')).toBe('false')
    }
  })

  it('draws an action that is off faded, with its reason in place of the description, and does nothing on a press', () => {
    const context = contextFixture({ activate: { targets: 0, already: 2, drafts: 0 }, deleteDenied: true })
    draw(<ProductSelectionMega context={context} />)
    open()
    expect(item('Satışa Aç').disabled).toBe(true)
    expect(item('Satışa Aç').classList.contains('is-off')).toBe(true)
    expect(item('Satışa Aç').querySelector('small')?.textContent).toBe('Seçili ürünlerin hepsi zaten satışa açık')
    act(() => item('Satışa Aç').click())
    expect(context.open.activate).not.toHaveBeenCalled()
    expect(item('Seçili Ürünleri Sil').disabled).toBe(true)
    expect(item('Seçili Ürünleri Sil').querySelector('small')?.textContent).toContain('yalnız hesap sahibi ve yöneticiler silebilir')
    expect(mega()).not.toBeNull()
  })

  it('turns the actions only the owner and administrators may run off for a lower role, each with its reason', () => {
    draw(<ProductSelectionMega context={contextFixture({ elevatedDenied: true })} />)
    open()
    const reasons = Object.fromEntries(items().filter(entry => entry.disabled).map(entry => [entry.querySelector('b')!.textContent, entry.querySelector('small')!.textContent]))
    expect(reasons).toEqual({
      'Değer Ata': 'Toplu Değer Ata yalnız hesap sahibi ve yöneticiler içindir.',
      'Stok ve Fiyatı Gönder': 'Yalnız hesap sahibi ve yöneticiler gönderebilir.',
      Karşılaştır: 'Yalnız hesap sahibi ve yöneticiler karşılaştırabilir.',
      'Satış Durumunu Güncelle': 'Yalnız hesap sahibi ve yöneticiler değiştirebilir.'
    })
    // The owner sees all of them on.
    draw(<ProductSelectionMega context={contextFixture({ elevatedDenied: false })} />)
    expect(items().filter(entry => entry.disabled)).toHaveLength(0)
  })

  it('marks the danger actions red', () => {
    draw(<ProductSelectionMega context={contextFixture()} />)
    open()
    const danger = items().filter(entry => entry.classList.contains('is-danger')).map(entry => entry.querySelector('b')?.textContent)
    expect(danger).toEqual(['Satışa Kapat', 'Seçili Ürünleri Sil'])
  })

  it('closes on Escape and gives the focus back to the button', () => {
    draw(<ProductSelectionMega context={contextFixture()} />)
    open()
    key(document.activeElement!, 'Escape')
    expect(mega()).toBeNull()
    expect(document.activeElement).toBe(button())
  })

  it('closes on a press outside, but not on one inside the panel', () => {
    draw(<ProductSelectionMega context={contextFixture()} />)
    open()
    act(() => { container.querySelector('.pbulk-foot')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })) })
    expect(mega()).not.toBeNull()
    act(() => { document.body.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })) })
    expect(mega()).toBeNull()
  })

  it('closes when the selection is cleared and starts closed again with the next one', () => {
    draw(<ProductSelectionMega context={contextFixture()} />)
    open()
    draw(<ProductSelectionMega context={contextFixture({ ids: [], cardCount: 0 })} />)
    expect(mega()).toBeNull()
    draw(<ProductSelectionMega context={contextFixture()} />)
    expect(mega()).toBeNull()
  })

  it('opens from the keyboard with the focus on the first action and walks the enabled ones with the arrows', () => {
    draw(<ProductSelectionMega context={contextFixture({ elevatedDenied: true })} />)
    act(() => button().focus())
    key(button(), 'ArrowDown')
    expect(button().getAttribute('aria-expanded')).toBe('true')
    expect(document.activeElement).toBe(item('Fiyat Düzenle'))
    const menu = container.querySelector('[role="menu"]')!
    key(menu, 'ArrowDown')
    expect(document.activeElement).toBe(item('Stok Düzenle'))
    // Değer Ata is off for this role: the arrows pass it and go on to the next column.
    key(menu, 'ArrowDown')
    expect(document.activeElement).toBe(item('Yayınla'))
    key(menu, 'ArrowUp')
    expect(document.activeElement).toBe(item('Stok Düzenle'))
    key(menu, 'End')
    expect(document.activeElement).toBe(item('Seçili Ürünleri Sil'))
    key(menu, 'ArrowDown')
    expect(document.activeElement).toBe(item('Fiyat Düzenle'))
    key(menu, 'Home')
    expect(document.activeElement).toBe(item('Fiyat Düzenle'))
  })

  it('moves between the columns with Left and Right, to the same row or the last one of the next column', () => {
    draw(<ProductSelectionMega context={contextFixture()} />)
    open()
    const menu = container.querySelector('[role="menu"]')!
    key(menu, 'ArrowDown')
    key(menu, 'ArrowRight')
    expect(document.activeElement).toBe(item('Ürün Bilgilerini Güncelle'))
    key(menu, 'ArrowRight')
    expect(document.activeElement).toBe(item('Satış Durumunu Güncelle'))
    key(menu, 'ArrowRight')
    expect(document.activeElement).toBe(item('Seçili Ürünleri Sil'))
    key(menu, 'ArrowRight')
    expect(document.activeElement).toBe(item('Stok Düzenle'))
    key(menu, 'ArrowLeft')
    expect(document.activeElement).toBe(item('Seçili Ürünleri Sil'))
  })

  it('runs an action chosen from the keyboard and gives the focus back to the button', () => {
    const context = contextFixture()
    draw(<ProductSelectionMega context={context} />)
    open()
    act(() => { item('Yayınla').dispatchEvent(new MouseEvent('click', { bubbles: true, detail: 0 })) })
    expect(context.open.publish).toHaveBeenCalledTimes(1)
    expect(document.activeElement).toBe(button())
  })
})

describe('the selection bar on a phone', () => {
  // StickyActionBar puts the bar's buttons in the dock's task bar; the sheet is drawn on the page body.
  const Phone = ({ context, active = true }: { context: BulkContext; active?: boolean }) => <div className="rv-taskbar-actions">{active && <ProductSelectionPhone context={context} />}</div>
  const sheet = () => document.body.querySelector('.rr-layer > .pbulk-sheet')

  it('opens every group as a titled section of one sheet from İşlemler, and closes on Escape', () => {
    draw(<Phone context={contextFixture()} />)
    const button = container.querySelector<HTMLButtonElement>('.rv-taskbar-actions button')!
    expect(button.textContent).toBe('Toplu İşlemler (2)')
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
// in the registry's place, so the panel's way of opening one is pinned apart from the tag list itself.
describe('an action that opens a panel', () => {
  const otherActions = bulkActions.filter(action => action.group !== 'tags')
  const otherGroups = bulkGroups.filter(group => group.id !== 'tags')
  function TagPanel({ context, close, back }: BulkPanelProps) {
    return <div><span>{context.ids.length} ürün</span><button type="button" onClick={back}>Geri</button><button type="button" onClick={close}>Kapat</button></div>
  }
  const tagGroup = { id: 'tags', label: 'Etiket', order: 25 }
  const tags: BulkAction = { id: 'tags.edit', group: 'tags', label: 'Etiketler', description: 'Etiket ekle veya çıkar', icon: 'price', order: 10, availability: () => ({ enabled: true }), panel: TagPanel }
  const panelButton = (label: string) => Array.from(container.querySelectorAll<HTMLButtonElement>('[role="dialog"] button')).find(entry => entry.textContent === label)!

  it('shows the panel in place of the columns, and Geri brings the columns back', () => {
    draw(<ProductSelectionMega context={contextFixture()} actions={[...otherActions, tags]} groups={[...otherGroups, tagGroup]} />)
    open()
    expect(item('Etiketler').getAttribute('aria-haspopup')).toBe('dialog')
    act(() => item('Etiketler').click())
    expect(container.querySelector('[role="dialog"][aria-label="Etiketler"]')?.textContent).toContain('2 ürün')
    expect(container.querySelector('[role="menu"]')).toBeNull()
    expect(mega()!.classList.contains('is-panel')).toBe(true)
    act(() => panelButton('Geri').click())
    expect(container.querySelector('[role="dialog"]')).toBeNull()
    expect(item('Etiketler')).toBeDefined()
    expect(document.activeElement).toBe(items()[0])
  })

  it('closes the whole panel when the stand-in panel closes', () => {
    draw(<ProductSelectionMega context={contextFixture()} actions={[...otherActions, tags]} groups={[...otherGroups, tagGroup]} />)
    open()
    act(() => item('Etiketler').click())
    act(() => panelButton('Kapat').click())
    expect(mega()).toBeNull()
  })

  it('puts a group the layout does not name under the last column', () => {
    const extra: BulkAction = { id: 'extra.one', group: 'extra', label: 'Ek İşlem', description: 'Ek', icon: 'box', order: 10, availability: () => ({ enabled: true }), run: () => undefined }
    draw(<ProductSelectionMega context={contextFixture()} actions={[...bulkActions, extra]} groups={[...bulkGroups, { id: 'extra', label: 'Ek', order: 95 }]} />)
    open()
    const columns = Array.from(container.querySelectorAll('.pbulk-col'))
    expect(columns).toHaveLength(4)
    expect(Array.from(columns[3].querySelectorAll('.pbulk-cat-head b')).map(title => title.textContent)).toEqual(['Etiket', 'Diğer', 'Ek'])
  })
})

// The list head's Toplu İşlemler (owner, 19 Dec 2026): the same panel over every product of the filter, read when it is pressed.
describe('the list head’s Toplu İşlemler', () => {
  const filterContext = () => contextFixture({ scope: 'filter', cardCount: 223, ids: Array.from({ length: 1000 }, (_, index) => `p${index}`) })
  function Head({ context, prepare, off, phone }: { context: BulkContext | null; prepare: () => Promise<boolean>; off?: string; phone?: boolean }) {
    return <ProductFilterBulk count={223} off={off} phone={phone} context={context} prepare={prepare} />
  }

  it('is off with its reason and reads nothing', () => {
    const prepare = vi.fn(async () => true)
    draw(<Head context={null} prepare={prepare} off="Önce Filtre Seçin" />)
    expect(button().textContent).toBe('Toplu İşlemler (223)')
    expect(button().disabled).toBe(true)
    expect(button().title).toBe('Önce Filtre Seçin')
    act(() => button().click())
    expect(prepare).not.toHaveBeenCalled()
    expect(mega()).toBeNull()
  })

  it('reads the filter first and opens the same four columns over it, its foot naming the filter', async () => {
    const context = filterContext()
    let ready: (value: boolean) => void = () => undefined
    const prepare = vi.fn(() => new Promise<boolean>(resolve => { ready = resolve }))
    draw(<Head context={null} prepare={prepare} />)
    await act(async () => { button().click() })
    // While it reads, the button says so and nothing opens.
    expect(button().getAttribute('aria-busy')).toBe('true')
    expect(mega()).toBeNull()
    draw(<Head context={context} prepare={prepare} />)
    await act(async () => { ready(true) })
    expect(button().getAttribute('aria-busy')).toBeNull()
    expect(button().getAttribute('aria-expanded')).toBe('true')
    expect(container.querySelectorAll('.pbulk-col')).toHaveLength(4)
    expect(labels()).toHaveLength(bulkActions.length)
    expect(container.querySelector('.pbulk-foot')!.textContent).toBe('Filtredeki 223 ürün için 12 işlemEsc Kapat')
    expect(item('Stok ve Fiyatı Gönder').disabled).toBe(true)
    expect(item('Stok ve Fiyatı Gönder').querySelector('small')!.textContent).toBe('En çok 50 model; filtrede 223 model var')
    act(() => item('Satışa Kapat').click())
    expect(context.open.archive).toHaveBeenCalledTimes(1)
    expect(mega()).toBeNull()
  })

  it('opens nothing when the filter could not be read, and closes when the filter changes', async () => {
    draw(<Head context={null} prepare={vi.fn(async () => false)} />)
    await act(async () => { button().click() })
    expect(mega()).toBeNull()
    const context = filterContext()
    draw(<Head context={context} prepare={vi.fn(async () => true)} />)
    await act(async () => { button().click() })
    expect(mega()).not.toBeNull()
    draw(<Head context={null} prepare={vi.fn(async () => true)} />)
    expect(mega()).toBeNull()
  })

  it('opens the bottom sheet on a phone, titled with the filter', async () => {
    draw(<Head context={filterContext()} prepare={vi.fn(async () => true)} phone />)
    await act(async () => { button().click() })
    const sheet = document.body.querySelector('.rr-layer > .pbulk-sheet')!
    expect(sheet.querySelector('[role="menu"]')!.getAttribute('aria-label')).toBe('Filtredeki 223 ürün için toplu işlemler')
    expect(Array.from(sheet.querySelectorAll('[role="menuitem"] b')).map(label => label.textContent)).toContain('Filtredeki Ürünleri Sil')
    act(() => Array.from(sheet.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(entry => entry.textContent?.includes('Satışa Aç'))!.click())
    expect(document.body.querySelector('.rr-layer > .pbulk-sheet')).toBeNull()
  })
})
