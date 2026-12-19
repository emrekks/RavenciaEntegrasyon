import { describe, expect, it, vi } from 'vitest'
import { bulkActions, bulkGroups, bulkItemLabel, bulkItemState, bulkMenu, bulkOverflowGroup, type BulkContext } from './bulk-actions'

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
    open: { publish: vi.fn(), update: vi.fn(), resendStock: vi.fn(), compare: vi.fn(), editPrice: vi.fn(), editStock: vi.fn(), assignField: vi.fn(), activate: vi.fn(), archive: vi.fn(), remove: vi.fn(), updateSale: vi.fn() },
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
      'status.activate', 'status.sale-update', 'status.archive',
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
      ['Pazaryeri', ['Yayınla', 'Ürün Bilgilerini Güncelle', 'Stok ve Fiyatı Gönder', 'Karşılaştır']],
      ['Etiket', ['Etiketler']],
      ['Durum', ['Satışa Aç', 'Satış Durumunu Güncelle', 'Satışa Kapat']],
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
    expect(state('marketplace.update', open).text).toBe('Ürün bilgisi, kargo, fiyat ve stokta değişenleri pazaryerine gönder')

    const limited = bulkContextFixture({ elevatedDenied: true, deleteDenied: true })
    expect(state('edit.field', limited)).toEqual({ enabled: false, text: 'Toplu Değer Ata yalnız hesap sahibi ve yöneticiler içindir.' })
    expect(state('marketplace.send', limited)).toEqual({ enabled: false, text: 'Yalnız hesap sahibi ve yöneticiler gönderebilir.' })
    expect(state('marketplace.compare', limited)).toEqual({ enabled: false, text: 'Yalnız hesap sahibi ve yöneticiler karşılaştırabilir.' })
    expect(state('status.sale-update', limited)).toEqual({ enabled: false, text: 'Yalnız hesap sahibi ve yöneticiler değiştirebilir.' })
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
    expect(state('status.activate', mixed)).toEqual({ enabled: true, text: '1.200 kayıt satışa açılır, 3 kayıt zaten açık, 2 taslak değişmez' })
    expect(state('status.archive', mixed)).toEqual({ enabled: true, text: '4 kayıt satışa kapatılır' })
    // Drafts are neither opened nor closed from here: the item says so instead of "hepsi zaten satışa açık".
    const drafts = bulkContextFixture({ activate: { targets: 0, already: 0, drafts: 2 }, archive: { targets: 0, already: 0, drafts: 2 } })
    expect(state('status.activate', drafts)).toEqual({ enabled: false, text: 'Seçili kayıtlar taslak: ürün düzenleme ekranında tamamlanıp Kaydet ile satışa açılır' })
    expect(state('status.archive', drafts)).toEqual({ enabled: false, text: 'Seçili kayıtlar taslak: satışta olmadıklarından kapatılmaz' })
    const draftsAndOpen = bulkContextFixture({ activate: { targets: 0, already: 1, drafts: 2 } })
    expect(state('status.activate', draftsAndOpen)).toEqual({ enabled: false, text: '1 kayıt zaten açık, 2 taslak değişmez' })

    // An empty selection offers nothing (the bar is closed then).
    expect(bulkActions.some(action => bulkItemState(action, bulkContextFixture({ ids: [] })).enabled)).toBe(false)
  })

  it('runs each action through its own handler', () => {
    const expected: Record<string, keyof BulkContext['open']> = {
      'edit.price': 'editPrice', 'edit.stock': 'editStock', 'edit.field': 'assignField',
      'marketplace.publish': 'publish', 'marketplace.update': 'update', 'marketplace.send': 'resendStock', 'marketplace.compare': 'compare',
      'status.activate': 'activate', 'status.archive': 'archive', 'status.sale-update': 'updateSale', 'more.delete': 'remove'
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

describe('the limits the endpoints set', () => {
  // The server refuses more than these in one request (StockResendPolicy, SaleStatusScope, MarketplaceComparisonPolicy): the item
  // is off before, saying the limit and how many the selection holds.
  it('turns an action off over its limit, with the limit and the count', () => {
    const many = bulkContextFixture({ cardCount: 60, ids: Array.from({ length: 60 }, (_, index) => `p${index}`) })
    expect(state('marketplace.send', many)).toEqual({ enabled: false, text: 'En çok 50 model; seçimde 60 model var' })
    expect(state('status.sale-update', many).enabled).toBe(true)
    expect(state('marketplace.compare', many).enabled).toBe(true)
    // Few models of many colours: the record limit.
    const colours = bulkContextFixture({ cardCount: 10, ids: Array.from({ length: 600 }, (_, index) => `p${index}`) })
    expect(state('marketplace.send', colours)).toEqual({ enabled: false, text: 'En çok 500 kayıt; seçimde 600 kayıt var' })
    const catalogue = bulkContextFixture({ cardCount: 1200, ids: Array.from({ length: 4000 }, (_, index) => `p${index}`) })
    expect(state('status.sale-update', catalogue)).toEqual({ enabled: false, text: 'En çok 250 model; seçimde 1.200 model var' })
    expect(state('marketplace.compare', catalogue)).toEqual({ enabled: false, text: 'En çok 500 model; seçimde 1.200 model var' })
    // The actions that go in chunks take any number.
    for (const id of ['edit.price', 'edit.stock', 'edit.field', 'marketplace.publish', 'marketplace.update', 'tags.edit', 'status.archive', 'more.delete']) expect(state(id, catalogue).enabled, id).toBe(true)
    // A role's reason comes first.
    expect(state('marketplace.send', bulkContextFixture({ cardCount: 60, elevatedDenied: true })).text).toBe('Yalnız hesap sahibi ve yöneticiler gönderebilir.')
  })
})

describe('the list head’s Toplu İşlemler over a filter', () => {
  const filter = (overrides: Partial<BulkContext> = {}) => bulkContextFixture({ scope: 'filter', ...overrides })

  it('says "Filtredeki" where the bar says "Seçili"', () => {
    expect(state('status.activate', filter({ activate: { targets: 0, already: 2, drafts: 0 } })).text).toBe('Filtredeki ürünlerin hepsi zaten satışa açık')
    expect(state('edit.field', filter()).text).toBe('Filtredeki ürünlere tek bir alanın değerini ata')
    expect(state('marketplace.send', filter({ cardCount: 223 })).text).toBe('En çok 50 model; filtrede 223 model var')
    expect(bulkActions.map(action => bulkItemLabel(action, { scope: 'filter' }))).toContain('Filtredeki Ürünleri Sil')
    expect(bulkActions.map(action => bulkItemLabel(action, {}))).toContain('Seçili Ürünleri Sil')
  })

  it('keeps every action in the list and turns off, with the reason, what is not offered over a filter', () => {
    const open = filter()
    expect(bulkMenu().flatMap(entry => entry.actions)).toHaveLength(bulkActions.length)
    const off = bulkActions.filter(action => !bulkItemState(action, open).enabled).map(action => action.id)
    expect(off).toEqual(['edit.price', 'edit.stock', 'marketplace.update', 'more.delete'])
    expect(state('more.delete', open).text).toBe('Filtreyle silinmez; silmek için ürünleri seçin')
    expect(state('edit.price', open).text).toBe('Filtrede yakında; şimdilik ürünleri seçerek kullanın')
    // Not offered comes before a role's reason.
    expect(state('more.delete', filter({ deleteDenied: true })).text).toBe('Filtreyle silinmez; silmek için ürünleri seçin')
    expect(state('edit.field', filter({ elevatedDenied: true })).text).toBe('Toplu Değer Ata yalnız hesap sahibi ve yöneticiler içindir.')
  })
})
