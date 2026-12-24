import { testConnection } from '../../../test/connection'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { PlatformUpdateDialog, type PlatformUpdateTarget } from './PlatformUpdateDialog'
import type { PlatformUpdateField, PlatformUpdateGroupKey } from './platform-update-fields'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let root: Root | undefined
let host: HTMLDivElement | undefined

afterEach(() => {
  if (root) act(() => root?.unmount())
  host?.remove()
  document.body.innerHTML = ''
  root = undefined
  host = undefined
})

const target = (id: string, platformCode: string, writable = true): PlatformUpdateTarget => ({
  connection: testConnection({ id, platformCode, displayName: `${platformCode} Mağaza`, externalStoreId: `${id}-store`, status: 'ACTIVE' }),
  capabilities: { writable, content: writable }
})

const allGroups: PlatformUpdateGroupKey[] = ['product', 'shipping', 'sales']

function render(selectedIds: string[], fields: PlatformUpdateField[], openGroups: PlatformUpdateGroupKey[] = allGroups, onFieldsChange = vi.fn(), onOpenGroupsChange = vi.fn(), onSelectedIdsChange = vi.fn(), onSave = vi.fn(), onSend = vi.fn(), submitting = false) {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  act(() => root?.render(<PlatformUpdateDialog targets={[target('ty', 'TRENDYOL'), target('hb', 'HEPSIBURADA'), target('sh', 'SHOPIFY', false), target('pz', 'PAZARAMA')]} selectedIds={selectedIds} onSelectedIdsChange={onSelectedIdsChange} fields={fields} onFieldsChange={onFieldsChange} openGroups={openGroups} onOpenGroupsChange={onOpenGroupsChange} submitting={submitting} onClose={vi.fn()} onSave={onSave} onSend={onSend} />))
  return { onFieldsChange, onOpenGroupsChange, onSelectedIdsChange, onSave, onSend }
}

const fieldLabels = () => [...document.querySelectorAll('.platform-update-field:not(.is-linked) > span')].map(node => node.textContent)
const card = (store: string) => [...document.querySelectorAll('.publish-platform-card')].find(item => item.textContent?.includes(store))
const chipsOf = (store: string) => [...card(store)?.querySelectorAll('.platform-update-chips li') ?? []].map(node => node.textContent)
const extraChipsOf = (store: string) => [...card(store)?.querySelectorAll('.platform-update-chips li.is-extra') ?? []].map(node => node.textContent)
const sendsOf = (store: string) => card(store)?.querySelector('.platform-update-sends')?.textContent ?? ''
const bulk = (section: number, label: string) => [...document.querySelectorAll('.platform-update-bulk')[section]?.querySelectorAll<HTMLButtonElement>('button') ?? []].find(button => button.textContent === label)!
const groupCount = (index: number) => document.querySelectorAll('.platform-update-group-check small')[index]?.textContent

describe('PlatformUpdateDialog', () => {
  // Owner, 23 Dec 2026: Hepsiburada's name and description go on their own from the editor; the Ürünler list's window says they do not from there.
  it('shows Hepsiburada’s description alone in the editor, and the whole package with its reason in the Ürünler list’s window', () => {
    const draw = (fromList: boolean) => {
      host = document.createElement('div')
      document.body.append(host)
      root = createRoot(host)
      act(() => root?.render(<PlatformUpdateDialog targets={[target('hb', 'HEPSIBURADA')]} selectedIds={['hb']} onSelectedIdsChange={vi.fn()} fields={['DESCRIPTION']} onFieldsChange={vi.fn()} openGroups={allGroups} onOpenGroupsChange={vi.fn()}
        submitting={false} fromList={fromList} onClose={vi.fn()} onSend={vi.fn()} />))
      const sends = sendsOf('HEPSIBURADA')
      act(() => root?.unmount()); root = undefined; document.body.innerHTML = ''
      return sends
    }
    expect(draw(false)).toBe('GönderilecekAçıklama')
    const list = draw(true)
    expect(list).toContain('Kategori Özellikleri')
    expect(list).toContain('Ürün Adı ve Açıklama buradan tek başına gitmez')
  })

  it('shows only the fields the selected stores take, grouped, without naming stores beside a field (the cards below say what goes where)', () => {
    const groupNames = () => [...document.querySelectorAll('.platform-update-group-check strong')].map(node => node.textContent)
    const shownFor = (ids: string[]) => {
      render(ids, ['PRICE'])
      const shown = { groups: groupNames(), fields: fieldLabels() }
      expect(document.querySelector('.platform-update-field:not(.is-linked) small')).toBeNull()
      act(() => root?.unmount()); root = undefined; document.body.innerHTML = ''
      return shown
    }
    expect(shownFor(['hb'])).toEqual({ groups: ['Ürün Bilgileri', 'Kargo ve Teslimat', 'Satış Bilgileri'], fields: ['Ürün Adı', 'Açıklama', 'Görseller', 'Kategori Özellikleri', 'Garanti Süresi', 'Desi', 'Teslimat Süresi', 'Fiyat', 'Stok', 'KDV Oranı'] })
    // Pazarama takes the VAT rate, price and stock: no content or shipping field, so those groups are not drawn.
    expect(shownFor(['pz'])).toEqual({ groups: ['Satış Bilgileri'], fields: ['Fiyat', 'Stok', 'KDV Oranı'] })
    // Two stores show the union of what each takes.
    expect(shownFor(['ty', 'pz'])).toEqual({ groups: ['Ürün Bilgileri', 'Kargo ve Teslimat', 'Satış Bilgileri'], fields: ['Ürün Adı', 'Açıklama', 'Görseller', 'Kategori Özellikleri', 'Desi', 'Teslimat Süresi', 'Fiyat', 'Stok', 'KDV Oranı'] })
  })

  it('shows a linked field as a locked box that follows the field it rides with', () => {
    render(['ty'], ['ATTRIBUTES'])
    const linked = [...document.querySelectorAll<HTMLLabelElement>('.platform-update-field.is-linked')]
    expect(linked.map(node => node.textContent)).toEqual(['Renk / BedenKategori Özellikleri ile', 'MenşeiKategori Özellikleri ile'])
    const box = linked[0].querySelector('input')!
    expect(box.disabled).toBe(true)
    expect(box.checked).toBe(true)
    // A linked box is not a pick of the group.
    expect(groupCount(0)).toBe('1/4 seçili')
  })

  it('counts and sends only the fields shown', () => {
    const { onSave } = render(['ty'], ['TITLE', 'DELIVERY', 'PRICE', 'WARRANTY'])
    expect(groupCount(0)).toBe('1/4 seçili')
    act(() => root?.unmount()); root = undefined
    const hepsiburada = render(['hb'], ['TITLE', 'DELIVERY', 'PRICE'], allGroups, vi.fn(), vi.fn(), vi.fn(), onSave)
    expect(groupCount(0)).toBe('1/5 seçili')
    act(() => [...document.querySelectorAll('button')].find(button => button.textContent === 'Kaydet')!.click())
    expect(hepsiburada.onSave).toHaveBeenLastCalledWith(['TITLE', 'DELIVERY', 'PRICE'])
    act(() => root?.unmount()); root = undefined
    const pazarama = render(['pz'], ['TITLE', 'DELIVERY', 'PRICE', 'VAT_RATE'])
    act(() => [...document.querySelectorAll('button')].find(button => button.textContent === 'Kaydet')!.click())
    expect(pazarama.onSave).toHaveBeenLastCalledWith(['PRICE', 'VAT_RATE'])
  })

  it('ticks a field a newly selected store adds, and drops one no selected store takes any more', () => {
    const { onFieldsChange, onSelectedIdsChange } = render(['pz'], ['PRICE'])
    const trendyolCard = [...document.querySelectorAll<HTMLButtonElement>('.publish-platform-card-head')].find(button => button.textContent?.includes('TRENDYOL'))!
    act(() => trendyolCard.click())
    expect(onSelectedIdsChange).toHaveBeenLastCalledWith(['pz', 'ty'])
    expect(onFieldsChange).toHaveBeenLastCalledWith(['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'DESI', 'DELIVERY', 'PRICE'])
    act(() => root?.unmount()); root = undefined
    const second = render(['hb', 'ty'], ['TITLE', 'WARRANTY', 'DELIVERY', 'PRICE'])
    act(() => [...document.querySelectorAll<HTMLButtonElement>('.publish-platform-card-head')].find(button => button.textContent?.includes('HEPSIBURADA'))!.click())
    expect(second.onFieldsChange).toHaveBeenLastCalledWith(['TITLE', 'DELIVERY', 'PRICE'])
  })

  it('lists on each card exactly what goes, including what rides along', () => {
    render(['ty', 'hb'], ['TITLE', 'PRICE'])
    // Trendyol's approved content request carries only the picked content fields.
    expect(chipsOf('TRENDYOL Mağaza')).toEqual(['Ürün Adı', 'Liste Fiyatı', 'Satış Fiyatı'])
    expect(extraChipsOf('TRENDYOL Mağaza')).toEqual([])
    expect(card('TRENDYOL Mağaza')?.querySelector('.platform-update-sends dd')?.getAttribute('title')).toBe('Ürün Adı, Liste Fiyatı, Satış Fiyatı')
    expect(sendsOf('TRENDYOL Mağaza')).not.toContain('aynı istekte birlikte gider')
    // Hepsiburada's price takes the panel stock with it (inventory-uploads needs both, review of 18 Dec 2026): Stok rides along.
    expect(chipsOf('HEPSIBURADA Mağaza')).toEqual(['Ürün Adı', 'Satış Fiyatı', 'Stok'])
    expect(chipsOf('SHOPIFY Mağaza')).toEqual([])
    expect(sendsOf('SHOPIFY Mağaza')).toContain('—')
    act(() => root?.unmount()); root = undefined
    // Another product field beside the name makes Hepsiburada's update the whole package.
    render(['hb'], ['TITLE', 'DESI', 'PRICE'])
    expect(chipsOf('HEPSIBURADA Mağaza')).toEqual(['Ürün Adı', 'Açıklama', 'Görseller', 'Kategori Özellikleri', 'Garanti Süresi', 'Desi', 'KDV Oranı', 'Satış Fiyatı', 'Renk / Beden', 'Menşei', 'Barkod', 'Stok'])
    act(() => root?.unmount()); root = undefined
    // A picked field the store does not take stays on its card, struck through, after what goes.
    render(['ty', 'pz'], ['TITLE', 'PRICE'])
    expect(chipsOf('PAZARAMA Mağaza')).toEqual(['Liste Fiyatı', 'Satış Fiyatı', 'Stok', 'Ürün Adı'])
    expect([...card('PAZARAMA Mağaza')!.querySelectorAll('.platform-update-chips li.is-skipped s')].map(node => node.textContent)).toEqual(['Ürün Adı'])
    expect(card('TRENDYOL Mağaza')!.querySelector('.is-skipped')).toBeNull()
  })

  it('sends only the picked desi or VAT rate to Trendyol, with no stock code or origin riding along', () => {
    const { onSave } = render(['ty'], ['VAT_RATE'])
    expect(chipsOf('TRENDYOL Mağaza')).toEqual(['KDV Oranı'])
    expect(extraChipsOf('TRENDYOL Mağaza')).toEqual([])
    expect(sendsOf('TRENDYOL Mağaza')).not.toContain('Menşei')
    expect(sendsOf('TRENDYOL Mağaza')).not.toContain('Stok Kodu')
    act(() => [...document.querySelectorAll('button')].find(button => button.textContent === 'Kaydet')!.click())
    expect(onSave).toHaveBeenLastCalledWith(['VAT_RATE'])
    act(() => root?.unmount()); root = undefined
    render(['ty'], ['DESI'])
    expect(chipsOf('TRENDYOL Mağaza')).toEqual(['Desi'])
    expect(extraChipsOf('TRENDYOL Mağaza')).toEqual([])
  })

  it('keeps the bar out of the scrolling body, as the window footer', () => {
    render(['ty'], ['TITLE'])
    expect(document.querySelector('.platform-update-modal > footer.publish-selection-footer')).not.toBeNull()
    expect(document.querySelector('.product-publish-popup-body .publish-selection-footer')).toBeNull()
  })

  it('blocks Kaydet when nothing picked goes to the selected stores', () => {
    render(['pz'], ['DELIVERY'])
    const update = [...document.querySelectorAll('button')].find(button => button.textContent === 'Kaydet')!
    expect(update.disabled).toBe(true)
    expect(document.body.textContent).toContain('En az bir bilgi seçin')
  })

  it('ticks a whole group, shows a partly picked group as mixed, and folds a group away', () => {
    const { onFieldsChange, onOpenGroupsChange } = render(['ty'], ['TITLE'])
    const groupBoxes = [...document.querySelectorAll<HTMLInputElement>('.platform-update-group-check input')]
    expect(groupBoxes[0].indeterminate).toBe(true)
    expect(groupBoxes[2].checked).toBe(false)
    act(() => groupBoxes[2].click())
    expect(onFieldsChange).toHaveBeenLastCalledWith(['TITLE', 'PRICE', 'STOCK', 'VAT_RATE'])
    const toggle = document.querySelector<HTMLButtonElement>('.platform-update-group-toggle')!
    expect(toggle.getAttribute('aria-expanded')).toBe('true')
    act(() => toggle.click())
    expect(onOpenGroupsChange).toHaveBeenLastCalledWith(['shipping', 'sales'])
  })

  it('keeps a folded group folded', () => {
    render(['ty'], ['TITLE'], ['sales'])
    expect(document.querySelectorAll('.platform-update-group-body')).toHaveLength(1)
    expect(fieldLabels()).toEqual(['Fiyat', 'Stok', 'KDV Oranı'])
  })

  it('parts the fields from the stores under their own titles', () => {
    render(['ty'], ['TITLE'])
    expect([...document.querySelectorAll('.platform-update-section-head h3')].map(node => node.textContent)).toEqual(['Gönderilecek Bilgiler', 'Platformlar'])
    expect(document.querySelectorAll('.platform-update-section-head small')[1]?.textContent).toBe('1/3 Mağaza Seçili, 1 Mağaza Güncellenemez')
  })

  it('picks every shown field or none, leaving the linked fields to follow theirs', () => {
    const { onFieldsChange } = render(['ty'], ['TITLE', 'STOCK'])
    act(() => bulk(0, 'Tümünü Seç').click())
    expect(onFieldsChange).toHaveBeenLastCalledWith(['TITLE', 'STOCK', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'DESI', 'DELIVERY', 'PRICE', 'VAT_RATE'])
    act(() => bulk(0, 'Temizle').click())
    expect(onFieldsChange).toHaveBeenLastCalledWith([])
    act(() => root?.unmount()); root = undefined
    // A field no selected store takes is kept for later: only the shown ones are cleared.
    render(['pz'], ['TITLE', 'PRICE'], allGroups, onFieldsChange)
    act(() => bulk(0, 'Temizle').click())
    expect(onFieldsChange).toHaveBeenLastCalledWith(['TITLE'])
  })

  it('greys out a bulk field pick that would change nothing, and blocks Kaydet with nothing picked', () => {
    render(['pz'], ['PRICE', 'STOCK', 'VAT_RATE'])
    expect(bulk(0, 'Tümünü Seç').disabled).toBe(true)
    expect(bulk(0, 'Temizle').disabled).toBe(false)
    act(() => root?.unmount()); root = undefined
    render(['pz'], [])
    expect(bulk(0, 'Temizle').disabled).toBe(true)
    expect([...document.querySelectorAll('button')].find(button => button.textContent === 'Kaydet')!.disabled).toBe(true)
  })

  it('picks every store that can be updated, or none, and ticks the fields they bring', () => {
    const { onSelectedIdsChange, onFieldsChange } = render(['pz'], ['PRICE'])
    act(() => bulk(1, 'Tümünü Seç').click())
    // Shopify is read-only here: it is never picked.
    expect(onSelectedIdsChange).toHaveBeenLastCalledWith(['ty', 'hb', 'pz'])
    expect(onFieldsChange).toHaveBeenLastCalledWith(['TITLE', 'DESCRIPTION', 'IMAGES', 'ATTRIBUTES', 'WARRANTY', 'DESI', 'DELIVERY', 'PRICE'])
    act(() => bulk(1, 'Hiçbirini Seçme').click())
    expect(onSelectedIdsChange).toHaveBeenLastCalledWith([])
    act(() => root?.unmount()); root = undefined
    render(['ty', 'hb', 'pz'], ['PRICE'])
    expect(bulk(1, 'Tümünü Seç').disabled).toBe(true)
    act(() => root?.unmount()); root = undefined
    render([], ['PRICE'])
    expect(bulk(1, 'Hiçbirini Seçme').disabled).toBe(true)
  })

  it('says before the send which colours of the model family the product information reaches on each store', () => {
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
    const familyReach = (connection: { platformCode: string }) => connection.platformCode === 'TRENDYOL' ? '7 rengin tamamı (21 varyant) güncellenir.' : '7 renkten 5 renk (15 varyant) güncellenir; bu mağazada olmayan 2 renk gönderilmez: Bej, Siyah.'
    act(() => root?.render(<PlatformUpdateDialog targets={[target('ty', 'TRENDYOL'), target('hb', 'HEPSIBURADA')]} selectedIds={['ty', 'hb']} onSelectedIdsChange={vi.fn()} fields={['TITLE']} onFieldsChange={vi.fn()} openGroups={allGroups} onOpenGroupsChange={vi.fn()} submitting={false} familyReach={familyReach} onClose={vi.fn()} onSave={vi.fn()} onSend={vi.fn()} />))
    expect(card('TRENDYOL')?.querySelector('.platform-update-family-reach')?.textContent).toBe('Model Ailesi7 rengin tamamı (21 varyant) güncellenir.')
    expect(card('HEPSIBURADA')?.querySelector('.platform-update-family-reach')?.textContent).toContain('Bej, Siyah')
    // Price and stock alone are not the family's product information: no line then.
    act(() => root?.render(<PlatformUpdateDialog targets={[target('ty', 'TRENDYOL')]} selectedIds={['ty']} onSelectedIdsChange={vi.fn()} fields={['PRICE']} onFieldsChange={vi.fn()} openGroups={allGroups} onOpenGroupsChange={vi.fn()} submitting={false} familyReach={familyReach} onClose={vi.fn()} onSave={vi.fn()} onSend={vi.fn()} />))
    expect(card('TRENDYOL')?.querySelector('.platform-update-family-reach')).toBeNull()
  })

  // 9.3.9: a store whose write switch is closed is shown closed before Gönder, naming the switch and where it is turned
  // on; it can still be picked so Kaydet keeps the choice, and Gönder waits while it is picked.
  it('names the closed Dış Yazma Ana Anahtarı on a store, keeps Kaydet and holds Gönder while it is picked', () => {
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
    const closed: PlatformUpdateTarget = { connection: testConnection({ id: 'n11', platformCode: 'N11', displayName: 'N11 Mağaza', externalStoreId: 'n11-store', status: 'ACTIVE', externalWritesEnabled: false }), capabilities: { writable: true, content: true } }
    const open: PlatformUpdateTarget = { connection: { ...target('ty', 'TRENDYOL').connection, externalWritesEnabled: true }, capabilities: { writable: true, content: true } }
    const onSave = vi.fn()
    const draw = (selectedIds: string[]) => act(() => root?.render(<PlatformUpdateDialog targets={[open, closed]} selectedIds={selectedIds} onSelectedIdsChange={vi.fn()} fields={['PRICE', 'STOCK']} onFieldsChange={vi.fn()} openGroups={allGroups} onOpenGroupsChange={vi.fn()} submitting={false} onClose={vi.fn()} onSave={onSave} onSend={vi.fn()} />))
    draw(['ty', 'n11'])
    const n11 = card('N11 Mağaza')!
    expect(n11.textContent).toContain('Dış Yazma Ana Anahtarı kapalı, Entegrasyonlar › mağaza › Pazaryerine Yazma’dan açılır')
    expect(n11.className).toContain('is-write-closed')
    expect(n11.querySelector<HTMLButtonElement>('.publish-platform-card-head')!.disabled).toBe(false)
    expect(document.body.textContent).toContain('2/2 Mağaza Seçili')
    expect(document.querySelector('.platform-update-footer small')?.textContent).toBe('N11 Mağaza için pazaryerine yazma kapalı; Gönder bekler, Kaydet seçimi saklar.')
    expect(button('Gönder').disabled).toBe(true)
    expect(button('Kaydet').disabled).toBe(false)
    act(() => button('Kaydet').click())
    expect(onSave).toHaveBeenCalledWith(['PRICE', 'STOCK'])
    // Without the closed store, Gönder goes.
    draw(['ty'])
    expect(button('Gönder').disabled).toBe(false)
  })

  it('names PttAVM’s closed Manuel Dış Yazmalar, and leaves an unread switch to the server', () => {
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
    const ptt = (manualWritesEnabled?: boolean): PlatformUpdateTarget => ({ connection: testConnection({ id: 'ptt', platformCode: 'PTTAVM', displayName: 'PttAVM Mağaza', externalStoreId: 'ptt-store', status: 'ACTIVE', externalWritesEnabled: true }), capabilities: { writable: true, content: true }, manualWritesEnabled })
    const draw = (store: PlatformUpdateTarget) => act(() => root?.render(<PlatformUpdateDialog targets={[store]} selectedIds={['ptt']} onSelectedIdsChange={vi.fn()} fields={['TITLE']} onFieldsChange={vi.fn()} openGroups={allGroups} onOpenGroupsChange={vi.fn()} submitting={false} onClose={vi.fn()} onSave={vi.fn()} onSend={vi.fn()} />))
    draw(ptt(false))
    expect(card('PttAVM Mağaza')?.textContent).toContain('Manuel Dış Yazmalar kapalı, Entegrasyonlar › mağaza › Pazaryerine Yazma’dan açılır')
    expect(button('Gönder').disabled).toBe(true)
    draw(ptt(undefined))
    expect(card('PttAVM Mağaza')?.textContent).not.toContain('kapalı')
    expect(button('Gönder').disabled).toBe(false)
    draw(ptt(true))
    expect(button('Gönder').disabled).toBe(false)
  })

  // Owner, 12 Nov 2026: a price or stock sent by hand goes although the automatic price/stock writes are off.
  it('says a hand-started price or stock send goes although Otomatik Dış Yazmalar is off, only when one goes', () => {
    render(['hb'], ['TITLE'])
    expect(document.querySelector('.platform-update-manual-note')).toBeNull()
    render(['hb'], ['TITLE', 'STOCK'])
    expect(document.querySelector('.platform-update-manual-note')?.textContent).toBe('Elle gönderim: Otomatik Dış Yazmalar kapalı olsa da seçili fiyat ve stok pazaryerine gider.')
  })

  // 9.3.10: Shopify takes the whole model card in one request, so the pick does not narrow what goes there.
  it('says on the Shopify card that the pick does not narrow its send', () => {
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
    act(() => root?.render(<PlatformUpdateDialog targets={[target('sh', 'SHOPIFY'), target('ty', 'TRENDYOL')]} selectedIds={['sh', 'ty']} onSelectedIdsChange={vi.fn()} fields={['TITLE']} onFieldsChange={vi.fn()} openGroups={allGroups} onOpenGroupsChange={vi.fn()} submitting={false} onClose={vi.fn()} onSave={vi.fn()} onSend={vi.fn()} />))
    expect(card('SHOPIFY')?.querySelector('.platform-update-whole-card')?.textContent).toContain('Shopify seçime bakmaz')
    expect(card('TRENDYOL')?.querySelector('.platform-update-whole-card')).toBeNull()
    // Shopify's whole card carries price and stock: the manual send note shows though only Ürün Adı is picked.
    expect(document.querySelector('.platform-update-manual-note')).not.toBeNull()
  })

  const button = (label: string) => [...document.querySelectorAll('button')].filter(item => item.textContent === label).at(-1) as HTMLButtonElement

  it('Gönder hands the visible choice to onSend once, Kaydet stays secondary', () => {
    const { onSend, onSave } = render(['hb'], ['TITLE', 'DELIVERY', 'PRICE'])
    expect(button('Kaydet').className).toContain('secondary')
    expect(button('Gönder').className).not.toContain('secondary')
    act(() => button('Gönder').click())
    expect(onSend).toHaveBeenCalledTimes(1)
    expect(onSend).toHaveBeenCalledWith(['TITLE', 'DELIVERY', 'PRICE'])
    expect(onSave).not.toHaveBeenCalled()
  })

  it('disables Gönder with no store, no info, or while submitting', () => {
    render([], ['PRICE'])
    expect(button('Gönder').disabled).toBe(true)
    render(['pz'], [])
    expect(button('Gönder').disabled).toBe(true)
    render(['hb'], ['TITLE', 'PRICE'], allGroups, vi.fn(), vi.fn(), vi.fn(), vi.fn(), vi.fn(), true)
    expect(button('Gönder').disabled).toBe(true)
    render(['hb'], ['TITLE', 'PRICE'])
    expect(button('Gönder').disabled).toBe(false)
  })
})
