import { describe, expect, it, vi } from 'vitest'
import { bulkActions, bulkGroups, bulkItemState, bulkMenu, bulkOverflowGroup, type BulkContext } from './bulk-actions'

function bulkContextFixture(overrides: Partial<BulkContext> = {}): BulkContext {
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

const state = (id: string, context: BulkContext) => bulkItemState(bulkActions.find(action => action.id === id)!, context)

describe('the selection bar registry', () => {
  // A removed or added action is noticed here (and in the owner's report): update this list on purpose.
  it('holds exactly these actions', () => {
    expect(bulkActions.map(action => action.id)).toEqual([
      'edit.price', 'edit.stock', 'edit.field',
      'marketplace.publish', 'marketplace.update', 'marketplace.send', 'marketplace.compare',
      'tags.edit',
      'status.activate', 'status.sale-open', 'status.archive', 'status.sale-close',
      'more.delete'
    ])
  })

  it('keeps every group short: more than six actions in one group means split it', () => {
    for (const { group, actions } of bulkMenu()) expect(actions.length, `${group.label}: böl`).toBeLessThanOrEqual(6)
  })

  it('gives every action a known group, a label, a description and a unique id', () => {
    const groupIds = new Set(bulkGroups.map(group => group.id))
    for (const action of bulkActions) {
      expect(groupIds.has(action.group), `${action.id}: grup yok`).toBe(true)
      expect(action.label.trim(), `${action.id}: etiket yok`).not.toBe('')
      expect(action.description.trim(), `${action.id}: açıklama yok`).not.toBe('')
      // Inside a group the bar already says what is selected and where it goes.
      expect(action.label).not.toMatch(/^Toplu /)
      if (action.group === 'marketplace') expect(action.label).not.toMatch(/Platformlara|Pazaryerlerine/)
    }
    expect(new Set(bulkActions.map(action => action.id)).size).toBe(bulkActions.length)
    expect(new Set(bulkGroups.map(group => group.id)).size).toBe(bulkGroups.length)
  })

  it('orders the groups and their items, danger last, Diğer at the end', () => {
    expect(bulkMenu().map(entry => [entry.group.label, entry.actions.map(action => action.label)])).toEqual([
      ['Düzenle', ['Fiyat Düzenle', 'Stok Düzenle', 'Değer Ata']],
      ['Pazaryeri', ['Yayınla', 'Güncelle', 'Stok ve Fiyatı Yeniden Gönder', 'Karşılaştır']],
      ['Etiket', ['Etiketler']],
      ['Durum', ['Satışa Aç', 'Pazaryerinde Satışa Aç', 'Satışa Kapat', 'Pazaryerinde Satışa Kapat']],
      ['Diğer', ['Seçili Ürünleri Sil']]
    ])
    expect(bulkMenu().at(-1)?.group.id).toBe(bulkOverflowGroup)
    for (const { actions } of bulkMenu()) {
      const firstDanger = actions.findIndex(action => action.tone === 'danger')
      if (firstDanger >= 0) expect(actions.slice(firstDanger).every(action => action.tone === 'danger')).toBe(true)
    }
  })

  // The texts and rules of the old Toplu İşlemler menu, unchanged.
  // The rules of the old Toplu İşlemler menu; the texts of step 2 (15 Dec 2026): Güncelle says it carries the price and stock
  // choice, Karşılaştır says why it is off, Satışa Aç / Kapat count the records.
  it('keeps each rule and says why an action is off', () => {
    const open = bulkContextFixture()
    expect(bulkActions.every(action => bulkItemState(action, open).enabled)).toBe(true)
    expect(state('marketplace.update', open).text).toBe('Yalnız değişenleri gönder: fiyat, stok, ürün bilgisi')

    const limited = bulkContextFixture({ elevatedDenied: true, deleteDenied: true })
    expect(state('edit.field', limited)).toEqual({ enabled: false, text: 'Toplu Değer Ata yalnız hesap sahibi ve yöneticiler içindir.' })
    expect(state('marketplace.send', limited)).toEqual({ enabled: false, text: 'Yalnız hesap sahibi ve yöneticiler gönderebilir.' })
    expect(state('marketplace.compare', limited)).toEqual({ enabled: false, text: 'Yalnız hesap sahibi ve yöneticiler karşılaştırabilir.' })
    expect(state('status.sale-open', limited)).toEqual({ enabled: false, text: 'Yalnız hesap sahibi ve yöneticiler açabilir.' })
    expect(state('status.sale-close', limited)).toEqual({ enabled: false, text: 'Yalnız hesap sahibi ve yöneticiler kapatabilir.' })
    expect(state('more.delete', limited)).toEqual({ enabled: false, text: 'Satışa açılmış ürünleri yalnız hesap sahibi ve yöneticiler silebilir; taslakları silebilirsiniz.' })
    expect(state('edit.price', limited).enabled).toBe(true)
    expect(state('marketplace.publish', limited).enabled).toBe(true)

    const notListed = bulkContextFixture({ updateMenu: { disabled: true, detail: 'Seçili ürünlerin hiçbiri pazar yerinde yayında değil' } })
    expect(state('marketplace.update', notListed)).toEqual({ enabled: false, text: 'Seçili ürünlerin hiçbiri pazar yerinde yayında değil' })

    const settled = bulkContextFixture({ activate: { targets: 0, already: 2, drafts: 0 }, archive: { targets: 0, already: 2, drafts: 0 } })
    expect(state('status.activate', settled)).toEqual({ enabled: false, text: 'Seçili ürünlerin hepsi zaten satışa açık' })
    expect(state('status.archive', settled)).toEqual({ enabled: false, text: 'Seçili ürünlerin hepsi zaten satışa kapalı' })

    // What the confirmation window will do, counted before it opens.
    const mixed = bulkContextFixture({ activate: { targets: 1200, already: 3, drafts: 2 }, archive: { targets: 4, already: 0, drafts: 0 } })
    expect(state('status.activate', mixed)).toEqual({ enabled: true, text: '1.200 kayıt satışa açılır · 3 kayıt zaten açık · 2 taslak değişmez' })
    expect(state('status.archive', mixed)).toEqual({ enabled: true, text: '4 kayıt satışa kapatılır' })
    // Drafts are neither opened nor closed from here: the item says so instead of "hepsi zaten satışa açık".
    const drafts = bulkContextFixture({ activate: { targets: 0, already: 0, drafts: 2 }, archive: { targets: 0, already: 0, drafts: 2 } })
    expect(state('status.activate', drafts)).toEqual({ enabled: false, text: 'Seçili kayıtlar taslak: ürün düzenleme ekranında tamamlanıp Kaydet ile satışa açılır' })
    expect(state('status.archive', drafts)).toEqual({ enabled: false, text: 'Seçili kayıtlar taslak: satışta olmadıklarından kapatılmaz' })
    const draftsAndOpen = bulkContextFixture({ activate: { targets: 0, already: 1, drafts: 2 } })
    expect(state('status.activate', draftsAndOpen)).toEqual({ enabled: false, text: '1 kayıt zaten açık · 2 taslak değişmez' })

    // An empty selection offers nothing (the bar is closed then).
    expect(bulkActions.some(action => bulkItemState(action, bulkContextFixture({ ids: [] })).enabled)).toBe(false)
  })

  it('runs each action through its own handler', () => {
    const expected: Record<string, keyof BulkContext['open']> = {
      'edit.price': 'editPrice', 'edit.stock': 'editStock', 'edit.field': 'assignField',
      'marketplace.publish': 'publish', 'marketplace.update': 'update', 'marketplace.send': 'resendStock', 'marketplace.compare': 'compare',
      'status.activate': 'activate', 'status.archive': 'archive', 'status.sale-open': 'openSale', 'status.sale-close': 'closeSale', 'more.delete': 'remove'
    }
    // Etiketler runs no handler of the page: it opens its own panel (the group's only action, so straight from the button).
    expect(bulkActions.filter(action => action.panel).map(action => action.id)).toEqual(['tags.edit'])
    expect(bulkMenu().find(entry => entry.group.id === 'tags')?.actions).toHaveLength(1)
    for (const action of bulkActions.filter(candidate => candidate.run)) {
      const context = bulkContextFixture()
      action.run?.(context)
      const called = Object.entries(context.open).filter(([, handler]) => (handler as ReturnType<typeof vi.fn>).mock.calls.length > 0).map(([name]) => name)
      expect(called, action.id).toEqual([expected[action.id]])
    }
  })
})
