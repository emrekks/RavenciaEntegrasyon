// Ürünler › the selection bar's actions (owner, 15 Dec 2026: "toplu seçimdeki menü çok kalabalık olacak"). One typed list:
// the bar's one Toplu İşlemler button opens a panel with a column per group (owner, 18 Dec 2026, draft E "Mega Menü"), and only from here;
// the list head's Toplu İşlemler opens the same panel over every product of the filter (owner, 19 Dec 2026). Adding an action is one entry below; a
// new group is one entry in bulkGroups. bulk-actions.test.ts fails when a group holds more than six actions (split it), an
// action names no group or no description, or an id is added or removed without the test's list being updated.
//
// An action either runs a command (`run`: the page's handler, exactly as the old Toplu İşlemler menu called it) or opens a
// panel of its own in place of the menu (`panel`: a component that gets the selection and a close/back, for a searchable
// list such as tag assignment). A group whose only action has a panel opens that panel straight from its button.
import type { ComponentType } from 'react'
import { BulkTagPanel } from './BulkTagPanel'
import type { TagCard } from './product-tags'

export type BulkGroupId = 'edit' | 'marketplace' | 'tags' | 'status' | 'more' | (string & {})
export type BulkIcon = 'price' | 'stock' | 'doc' | 'export' | 'refresh' | 'search' | 'on' | 'off' | 'trash' | 'edit' | 'check' | 'box' | 'upload' | 'download' | 'menu' | 'dots'
// What the actions reach: the cards picked in the list (the selection bar), or every product the list's filter holds, read from
// the server when the list head's Toplu İşlemler opens (owner, 19 Dec 2026). The items, their rules and limits are the same; a
// filter's texts say "Filtredeki" where the bar's say "Seçili".
export type BulkScope = 'selection' | 'filter'

// What the bar knows about the selection, and the page's handlers it may call. The handlers are the page's own closures
// (ProductsPage), so an action opens the same window with the same props as before.
export type BulkSelection = {
  // Left out: the selection bar.
  scope?: BulkScope
  // The catalog records (colour cards) the actions reach.
  ids: readonly string[]
  // The rows (models) those records make: the bar's "ürün kartı", the list head's "ürün".
  cardCount: number
  // The signed-in role is below the owner and administrators (useLacksElevatedRole).
  elevatedDenied: boolean
  // Platformlara Güncelle's own state (bulkPlatformUpdateMenuState): off with its reason while no selected product is on
  // a store that takes an update.
  updateMenu: { disabled: boolean; detail: string }
  // bulkStatusPlan of the selection for each target status: records that would change, are there already, are drafts.
  activate: { targets: number; already: number; drafts: number }
  archive: { targets: number; already: number; drafts: number }
  // Deleting for good is the owner's and administrators'; other roles may delete plain drafts only.
  deleteDenied: boolean
  // The selected records the list holds, with their model and tags: Etiketler starts its ticks from them (a tag only some
  // rows carry is mixed).
  tagCards: readonly TagCard[]
}
export type BulkHandlers = {
  publish: () => void
  update: () => void
  resendStock: () => void
  compare: () => void
  editPrice: () => void
  editStock: () => void
  assignField: () => void
  activate: () => void
  archive: () => void
  updateSale: () => void
  remove: () => void
}
export type BulkContext = BulkSelection & { open: BulkHandlers }

// enabled false: the item is drawn disabled and `text` (its reason) stands in place of the description; enabled true with
// `text`: a description that depends on the selection.
export type BulkAvailability = { enabled: boolean; text?: string }
export type BulkPanelProps = { context: BulkContext; close: () => void; back: () => void }

type BulkActionBase = {
  id: string
  group: BulkGroupId
  label: string
  description: string
  icon: BulkIcon
  tone?: 'default' | 'danger'
  order: number
  // A divider above the item (the read-only Karşılaştır after the actions that write).
  separated?: boolean
  availability: (context: BulkContext) => BulkAvailability
  // The most one request of the action's endpoint takes; the server refuses more (422), so the item is off before, saying so.
  limit?: BulkLimit
  // Why the action is not offered over a whole filter: it stays in the list there, off, with this reason.
  notInFilter?: string
}
export type BulkLimit = { models?: number; records?: number }
export type BulkAction = BulkActionBase & ({ run: (context: BulkContext) => void; panel?: never } | { panel: ComponentType<BulkPanelProps>; run?: never })
export type BulkGroup = { id: BulkGroupId; label: string; order: number; icon?: BulkIcon }

// Diğer is the last group: rare and destructive actions.
export const bulkOverflowGroup: BulkGroupId = 'more'
// The panel's columns on a desktop bar, left to right: Düzenle | Pazaryeri | Durum | Etiket with Diğer below it. A group named
// in none of them goes under the last column; a column whose groups are all absent is not drawn. (The phone sheet lists the
// groups one under another in bulkGroups order.)
export const bulkMegaColumns: readonly (readonly BulkGroupId[])[] = [['edit'], ['marketplace'], ['status'], ['tags', 'more']]

export const bulkGroups: readonly BulkGroup[] = [
  { id: 'edit', label: 'Düzenle', order: 10, icon: 'edit' },
  { id: 'marketplace', label: 'Pazaryeri', order: 20, icon: 'export' },
  { id: 'tags', label: 'Etiket', order: 25, icon: 'price' },
  { id: 'status', label: 'Durum', order: 30, icon: 'on' },
  { id: 'more', label: 'Diğer', order: 90, icon: 'dots' },
]

const always = (): BulkAvailability => ({ enabled: true })
const elevatedOnly = (reason: string) => (context: BulkContext): BulkAvailability => context.elevatedDenied ? { enabled: false, text: reason } : { enabled: true }
const count = (value: number) => value.toLocaleString('tr-TR')

// Satışa Aç / Satışa Kapat say what their confirmation window will do before it opens, in records as that window counts
// them: how many change, how many are there already, how many drafts stay as they are. A selection of drafts only was
// told "hepsi zaten satışa açık" before; it now says why nothing changes.
function saleStateAvailability(plan: BulkSelection['activate'], target: 'ACTIVE' | 'ARCHIVED'): BulkAvailability {
  const state = target === 'ACTIVE' ? 'açık' : 'kapalı'
  const rest = [plan.already ? `${count(plan.already)} kayıt zaten ${state}` : '', plan.drafts ? `${count(plan.drafts)} taslak değişmez` : ''].filter(Boolean)
  if (plan.targets) return { enabled: true, text: [`${count(plan.targets)} kayıt satışa ${target === 'ACTIVE' ? 'açılır' : 'kapatılır'}`, ...rest].join(', ') }
  if (!plan.drafts) return { enabled: false, text: `Seçili ürünlerin hepsi zaten satışa ${state}` }
  if (plan.already) return { enabled: false, text: rest.join(', ') }
  return { enabled: false, text: target === 'ACTIVE' ? draftsOpenText : 'Seçili kayıtlar taslak: satışta olmadıklarından kapatılmaz' }
}
const draftsOpenText = 'Seçili kayıtlar taslak: ürün düzenleme ekranında tamamlanıp Kaydet ile satışa açılır'

const deleteDeniedText = 'Satışa açılmış ürünleri yalnız hesap sahibi ve yöneticiler silebilir; taslakları silebilirsiniz.'
// Fiyat, Stok and Güncelle over a whole filter come in their own steps (owner's plan, 19 Dec 2026): until then they are off there.
const filterSoonText = 'Filtrede yakında; şimdilik ürünleri seçerek kullanın'
// The limits are the endpoints' own (StockResendPolicy, SaleStatusScope, MarketplaceComparisonPolicy); the other actions go in
// chunks of whole models and take any number.
export const bulkActions: readonly BulkAction[] = [
  // Düzenle: panel data only, nothing is sent from these windows until their own Kaydet.
  {
    id: 'edit.price', group: 'edit', label: 'Fiyat Düzenle', description: 'Fiyatları tek seferde güncelle', icon: 'price', order: 10,
    availability: always, notInFilter: filterSoonText, run: context => context.open.editPrice()
  },
  {
    id: 'edit.stock', group: 'edit', label: 'Stok Düzenle', description: 'Stokları artır, azalt veya eşitle', icon: 'stock', order: 20,
    availability: always, notInFilter: filterSoonText, run: context => context.open.editStock()
  },
  {
    id: 'edit.field', group: 'edit', label: 'Değer Ata', description: 'Seçili ürünlere tek bir alanın değerini ata', icon: 'doc', order: 30,
    availability: elevatedOnly('Toplu Değer Ata yalnız hesap sahibi ve yöneticiler içindir.'), run: context => context.open.assignField()
  },
  // Pazaryeri: each opens its window first; nothing goes to a marketplace before that window's own Gönder.
  {
    id: 'marketplace.publish', group: 'marketplace', label: 'Yayınla', description: 'Seçili ürünleri pazar yerlerine gönder', icon: 'export', order: 10,
    availability: always, run: context => context.open.publish()
  },
  // Güncelle already is "pick what goes, then send": Fiyat, Stok, KDV and the product information, per store, only what differs
  // from what the store last confirmed (BulkPlatformUpdateDialog). Its description says so (owner, 15 Dec 2026).
  {
    id: 'marketplace.update', group: 'marketplace', label: 'Ürün Bilgilerini Güncelle', description: 'Ürün bilgisi, kargo, fiyat ve stokta değişenleri pazaryerine gönder', icon: 'refresh', order: 20,
    availability: context => context.updateMenu.disabled ? { enabled: false, text: context.updateMenu.detail } : { enabled: true }, notInFilter: filterSoonText,
    run: context => context.open.update()
  },
  {
    id: 'marketplace.send', group: 'marketplace', label: 'Stok ve Fiyatı Gönder', description: 'Pazaryerinde yanlış görünen stok ve fiyatı yeniden yaz',
    icon: 'stock', order: 30, availability: elevatedOnly('Yalnız hesap sahibi ve yöneticiler gönderebilir.'), limit: { models: 50, records: 500 }, run: context => context.open.resendStock()
  },
  {
    id: 'marketplace.compare', group: 'marketplace', label: 'Karşılaştır', description: 'Seçili modelleri pazaryerindeki ilanlarla karşılaştır', icon: 'search',
    order: 40, separated: true, availability: elevatedOnly('Yalnız hesap sahibi ve yöneticiler karşılaştırabilir.'), limit: { models: 500 }, run: context => context.open.compare()
  },
  // Etiket: the group's only action is a panel, so the Etiket button opens the tag list itself (panel data only).
  {
    id: 'tags.edit', group: 'tags', label: 'Etiketler', description: 'Seçili ürünlere etiket ekle veya çıkar', icon: 'price', order: 10,
    availability: always, panel: BulkTagPanel
  },
  // Durum: each asks in its confirmation window first; the item already says how many records it changes.
  {
    id: 'status.activate', group: 'status', label: 'Satışa Aç', description: 'Seçili ürünleri satışa aç', icon: 'on', order: 10,
    availability: context => saleStateAvailability(context.activate, 'ACTIVE'), run: context => context.open.activate()
  },
  // On chosen marketplaces only (SaleStatusDialog): the panel product keeps its own state. The window says what changes where. Each
  // sits beside its panel twin, the two that open first (danger last).
  {
    id: 'status.sale-update', group: 'status', label: 'Satış Durumunu Güncelle', description: `Seçtiğiniz pazaryerinde satışa aç ya da kapat`, icon: 'refresh',
    order: 15, availability: elevatedOnly('Yalnız hesap sahibi ve yöneticiler değiştirebilir.'), limit: { models: 250, records: 1000 }, run: context => context.open.updateSale()
  },
  {
    id: 'status.archive', group: 'status', label: 'Satışa Kapat', description: 'Seçili ürünleri arşive al', icon: 'off', tone: 'danger', order: 20,
    availability: context => saleStateAvailability(context.archive, 'ARCHIVED'), run: context => context.open.archive()
  },
  // Diğer: rare and destructive.
  {
    id: 'more.delete', group: 'more', label: 'Seçili Ürünleri Sil', description: 'Yerel katalogdan kalıcı olarak kaldır', icon: 'trash', tone: 'danger', order: 90,
    availability: context => context.deleteDenied ? { enabled: false, text: deleteDeniedText } : { enabled: true },
    // Deleting for good cannot be undone: never over a whole filter, only over cards picked one by one.
    notInFilter: 'Filtreyle silinmez; silmek için ürünleri seçin', run: context => context.open.remove()
  },
]

const byOrder = <T extends { order: number }>(left: T, right: T) => left.order - right.order

// The groups in bar order, each with its actions in menu order (frequency, then risk: danger last). A group without
// actions draws no button.
export function bulkMenu(actions: readonly BulkAction[] = bulkActions, groups: readonly BulkGroup[] = bulkGroups) {
  const entries = [...groups].sort(byOrder).map(group => ({ group, actions: actions.filter(action => action.group === group.id).sort(byOrder) }))
  return entries.filter(entry => entry.actions.length > 0)
}
export type BulkMenuGroup = ReturnType<typeof bulkMenu>[number]

// The registry's texts are the bar's ("Seçili ürünleri satışa aç"); over a filter they say "Filtredeki".
export function bulkScopedText(text: string, scope: BulkScope = 'selection') {
  return scope === 'filter' ? text.replace(/^Seçili(?= )/, 'Filtredeki') : text
}

// Over the endpoint's limit the item is off with the limit and what the scope holds, as the server would refuse it.
function limitState(limit: BulkLimit | undefined, context: BulkContext): BulkAvailability | null {
  if (!limit) return null
  const where = context.scope === 'filter' ? 'filtrede' : 'seçimde'
  if (limit.models != null && context.cardCount > limit.models) return { enabled: false, text: `En çok ${count(limit.models)} model; ${where} ${count(context.cardCount)} model var` }
  if (limit.records != null && context.ids.length > limit.records) return { enabled: false, text: `En çok ${count(limit.records)} kayıt; ${where} ${count(context.ids.length)} kayıt var` }
  return null
}

// An action as an item draws it: off for an empty selection (the bar is not shown then; kept as the old menu did); over a
// filter off when it is not offered there; then off by its own rule (a role, nothing to change) and last by its endpoint's limit.
export function bulkItemState(action: BulkAction, context: BulkContext): { enabled: boolean; text: string } {
  const notInFilter = context.scope === 'filter' && action.notInFilter ? { enabled: false, text: action.notInFilter } : null
  const availability = notInFilter ?? action.availability(context)
  const result = (availability.enabled ? limitState(action.limit, context) : null) ?? availability
  const enabled = context.ids.length > 0 && result.enabled
  return { enabled, text: bulkScopedText(result.text ?? action.description, context.scope) }
}

// The item's name over its scope: "Seçili Ürünleri Sil" is "Filtredeki Ürünleri Sil" over a filter.
export const bulkItemLabel = (action: BulkAction, context: Pick<BulkContext, 'scope'>) => bulkScopedText(action.label, context.scope)
