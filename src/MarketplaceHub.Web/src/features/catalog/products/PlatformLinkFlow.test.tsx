import { Suspense, act, useEffect, useState } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

type Row = { variantId: string }
const calls: Array<{ path: string; body: unknown }> = []
// Answers (or refusals) taken one by one before the server's standing answer, by the end of the path.
const next: Array<{ end: string; answer: unknown }> = []
const server = { lost: [] as Row[], notHeld: [] as Row[], lookup: { jobId: 'j1' as string | null, asked: 2, askedRecently: 0, notAskable: 0, nextAt: null as string | null }, removed: 2, job: { status: 'SUCCEEDED', lastErrorSummary: 'Eşleştirme denendi: 1 varyant bulundu, bağlı. 1 varyant bulunamadı, bağlantısı koparıldı.' as string | null }, gate: undefined as Promise<void> | undefined }

vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  loadAllPages: vi.fn(async () => ({ items: [
    { id: 'c-ty', platformCode: 'TRENDYOL', displayName: 'Trendyol', status: 'ACTIVE' }, { id: 'c-old', platformCode: 'TRENDYOL', displayName: 'Eski', status: 'PASSIVE' }, { id: 'c-hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', status: 'ACTIVE' },
    { id: 'c-ptt', platformCode: 'PTTAVM', displayName: 'PttAVM', status: 'ACTIVE' }, { id: 'c-shop', platformCode: 'SHOPIFY', displayName: 'Shopify', status: 'ACTIVE' }, { id: 'c-n11', platformCode: 'N11', displayName: 'N11', status: 'ACTIVE' }
  ], nextCursor: null, hasMore: false })),
  hubApi: vi.fn(async (path: string, init?: { body?: string }) => {
    calls.push({ path, body: init?.body ? JSON.parse(init.body) : null })
    if (path.includes('/lost-links?')) {
      const items = path.includes('UNLINKED_BY_LOOKUP') ? server.notHeld : server.lost
      return { items, page: 1, pageSize: 200, totalCount: items.length, unseenCount: 0 }
    }
    const at = next.findIndex(item => path.endsWith(item.end))
    if (at >= 0) { const { answer } = next.splice(at, 1)[0]; if (answer instanceof Error) throw answer; return answer }
    if (path.endsWith('/lookup')) return server.lookup
    return { removed: server.removed, notBroken: 0 }
  }),
  hubPoll: vi.fn(async () => { await server.gate; return ({ job: { id: 'j1', lastErrorCode: null, ...server.job }, variantResults: null }) })
}))

import { ToastStackContext } from '../../../shared/components/toast-stack-context'
import type { ToastInput } from '../../../shared/toast-stack'
import { byText, cleanup, click, render, waitFor } from '../../../test/render'
import { endLinkSearch, isLinkSearched, leftLinkSearch, linkWaitMinutes, startLinkSearch, type LinkSearch } from './link-wait'
import { PlatformSaleMark } from './PlatformSaleMark'
import type { LinkAction } from './PlatformLinkFlow'
import { ProductSaleFlow, type SaleIntent } from './ProductSaleFlow'
import { useSaleIntent } from './use-sale-intent'

const mayBeCut = 'O ana kadar bulunamayan varyantların bağlantısı koparılmış olabilir; simgenin menüsündeki Bağlantıyı Geri Al ile döner.'

const shown: ToastInput[] = []
const refresh = vi.fn()
function Harness({ link, code }: { link: LinkAction; code: string }) {
  const [intent, setIntent] = useState<SaleIntent | null>(null)
  return <><button type="button" onClick={() => setIntent({ productIds: ['p1', 'p2'], variantIds: ['v1', 'v2', 'v3'], link, mark: { model: 'MZ036YNC', platformCode: code } })}>bas</button>
    {intent && <Suspense fallback={null}><ProductSaleFlow intent={intent} refresh={refresh} onDone={() => setIntent(null)} /></Suspense>}</>
}
let client = new QueryClient()
const press = (link: LinkAction, code = 'TRENDYOL') => {
  client = new QueryClient()
  const { host } = render(<QueryClientProvider client={client}>
    <ToastStackContext.Provider value={{ show: (toast: ToastInput) => { shown.push(toast) }, dismiss: () => undefined } as never}><Harness link={link} code={code} /></ToastStackContext.Provider>
  </QueryClientProvider>)
  click(byText(host, 'button', 'bas'))
}
const dialog = () => document.querySelector<HTMLElement>('.rv-confirm-dialog')
const writes = () => calls.filter(call => !call.path.includes('/lost-links?'))
const toast = (title: string) => shown.find(item => item.title === title)
const shownAction = (title: string) => toast(title)!.action as { label: string; run: () => void }

beforeEach(() => {
  calls.length = 0; shown.length = 0; next.length = 0; refresh.mockClear()
  Object.assign(server, { lost: [{ variantId: 'v1' }, { variantId: 'v2' }], lookup: { jobId: 'j1', asked: 2, askedRecently: 0, notAskable: 0, nextAt: null }, removed: 2 })
  server.job = { status: 'SUCCEEDED', lastErrorSummary: 'Eşleştirme denendi: 1 varyant bulundu, bağlı. 1 varyant bulunamadı, bağlantısı koparıldı.' }
  server.gate = undefined
  server.notHeld = []
  sessionStorage.clear()
})
afterEach(cleanup)

describe('Eşleştirmeyi Dene on one marketplace', () => {
  it('asks about the product’s own lost variants on the active connection and tells what was found and what was cut', async () => {
    press('retry')
    await waitFor(() => toast('Eşleştirme Denendi'))
    expect(calls[0].path).toBe('/price-stock-monitor/c-ty/lost-links?productIds=p1%2Cp2&page=1&pageSize=200')
    expect(writes()).toEqual([{ path: '/price-stock-monitor/c-ty/lost-links/lookup', body: { variantIds: ['v1', 'v2'], cutNotFound: true } }])
    expect(toast('Eşleştirme Denendi')!.message).toBe('MZ036YNC: Trendyol’da 1 varyant bulundu, bağlı. 1 varyant bulunamadı, bağlantısı koparıldı. Sonra simgenin menüsünden geri alabilirsin.')
    expect(refresh).toHaveBeenCalledTimes(1)
    expect(dialog()).toBeNull()
    expect(toast('Eşleştirme Aranıyor')!.message).toContain('Bulunamayanların bağlantısı koparılır.')
    expect(toast('Eşleştirme Denendi')!.durationMs).toBe(15_000)
    // Its Geri Al gives the cut ones back.
    shownAction('Eşleştirme Denendi').run()
    await waitFor(() => toast('Bağlantı Geri Alındı'))
    expect(writes().at(-1)).toEqual({ path: '/price-stock-monitor/c-ty/lost-links/unlink/undo', body: { variantIds: ['v1', 'v2'] } })
  })

  it('offers no Geri Al when nothing was cut', async () => {
    server.job = { status: 'SUCCEEDED', lastErrorSummary: 'Eşleştirme denendi: 2 varyant için net yanıt gelmedi, bağlantısı olduğu gibi kaldı.' }
    press('retry')
    await waitFor(() => toast('Eşleştirme Denendi'))
    expect(toast('Eşleştirme Denendi')!.action).toBeUndefined()
  })

  it('keeps the mark turning until the answer and its new list are there', async () => {
    let end = () => {}
    server.gate = new Promise(resolve => { end = resolve })
    const { host } = render(<PlatformSaleMark productIds={['p2']} mark={{ code: 'TRENDYOL', name: 'Trendyol', state: 'err', tip: '**Trendyol** {{err|Pazaryerinde Bulunamadı}}' }} onSale={vi.fn()} onLink={vi.fn()} />)
    const other = render(<PlatformSaleMark productIds={['p2']} mark={{ code: 'N11', name: 'N11', state: 'on', tip: '**N11** {{on|Ürün Yayında}}' }} onSale={vi.fn()} onLink={vi.fn()} />).host
    const mark = (at: HTMLElement) => at.querySelector('.rr-pm')!
    expect(mark(host).classList.contains('rr-seek')).toBe(false)
    press('retry')
    await waitFor(() => mark(host).classList.contains('rr-seek'))
    expect(mark(host).getAttribute('aria-label')).toBe('Trendyol, eşleştirme aranıyor')
    expect(mark(other).classList.contains('rr-seek')).toBe(false)
    end()
    await waitFor(() => !mark(host).classList.contains('rr-seek'))
    expect(toast('Eşleştirme Denendi')).toBeTruthy()
  })

  it('takes up a search a reload cut off, with its result and Geri Al', async () => {
    const search: LinkSearch = { productIds: ['p1', 'p2'], platformCode: 'TRENDYOL', model: 'MZ036YNC', jobs: [{ jobId: 'j-left', platformName: 'Trendyol', what: 'eşleştirme araması', label: 'MZ036YNC' }], lost: [{ connectionId: 'c-ty', displayName: 'Trendyol', variantIds: ['v1'] }], lostJobs: ['j-left'] }
    // As the page before the reload left it: written, and followed by nobody here.
    sessionStorage.setItem('rv-link-searches@anonymous', JSON.stringify([search]))
    expect([isLinkSearched(['p1'], 'TRENDYOL'), leftLinkSearch()]).toEqual([true, search])
    press('follow')
    await waitFor(() => toast('Eşleştirme Denendi'))
    await waitFor(() => !isLinkSearched(['p1'], 'TRENDYOL'))
    expect(writes()).toEqual([])
    expect(shownAction('Eşleştirme Denendi').label).toBe('Geri Al')
  })

  it('shows a search only on its own marketplace and product', () => {
    const search = { productIds: ['p7'], platformCode: 'N11', model: 'M', jobs: [{ jobId: 'j7', platformName: 'N11', what: 'x' }], lost: [], lostJobs: [] }
    startLinkSearch(search)
    expect([isLinkSearched(['p7', 'p8'], 'N11'), isLinkSearched(['p8'], 'N11'), isLinkSearched(['p7'], 'TRENDYOL'), leftLinkSearch()]).toEqual([true, false, false, undefined])
    endLinkSearch(search)
    expect(isLinkSearched(['p7'], 'N11')).toBe(false)
  })

  it('says when it may be asked again instead of asking twice', async () => {
    server.lookup = { jobId: null, asked: 0, askedRecently: 2, notAskable: 0, nextAt: '2026-12-25T08:10:00Z' }
    press('retry')
    await waitFor(() => toast('Kısa Süre Önce Arandı'))
    expect(toast('Kısa Süre Önce Arandı')!.message).toBe('MZ036YNC: 2 varyant Trendyol’da kısa süre önce arandı. Yeniden deneyebileceğin saat: 25.12.2026 11:10.')
  })

  it('keeps the wait the server answered for this product on this marketplace, whatever order its cards come in', async () => {
    expect(linkWaitMinutes(['p1'], 'TRENDYOL')).toBe(0)
    server.lookup = { jobId: 'j1', asked: 2, askedRecently: 0, notAskable: 0, nextAt: new Date(Date.now() + 14.5 * 60_000).toISOString() }
    press('retry')
    await waitFor(() => toast('Eşleştirme Denendi'))
    expect(linkWaitMinutes(['p2', 'p1'], 'TRENDYOL')).toBe(15)
    expect(linkWaitMinutes(['p2', 'p1'], 'HEPSIBURADA')).toBe(0)
  })

  it('follows the parts that were queued when another part is refused, and holds nothing back', async () => {
    server.lost = Array.from({ length: 301 }, (_, index) => ({ variantId: `v${index}` }))
    next.push({ end: '/lookup', answer: { jobId: 'j1', asked: 300, askedRecently: 0, notAskable: 0, nextAt: new Date(Date.now() + 900_000).toISOString() } }, { end: '/lookup', answer: new Error('Çok sık denendi; biraz sonra yeniden deneyin.') })
    press('retry')
    await waitFor(() => toast('Eşleştirme Denendi'))
    expect(toast('Bazı Varyantlar Aranamadı')).toMatchObject({ kind: 'error', message: 'Çok sık denendi; biraz sonra yeniden deneyin.' })
    expect(writes()).toHaveLength(2)
  })

  it.each([['429', 'Çok sık denendi.'], ['409', 'Trendyol bağlantısı etkin değil.'], ['403', 'Bu işlem için yetkin yok.']])('says why when the request itself is refused (%s)', async (_, reason) => {
    next.push({ end: '/lookup', answer: new Error(reason) })
    press('retry')
    await waitFor(() => toast('Eşleştirme Denenemedi'))
    expect(toast('Eşleştirme Denenemedi')!.message).toBe(reason)
    expect(shown).toHaveLength(1)
  })

  it('gives the button back after a lookup that failed', async () => {
    server.lookup = { ...server.lookup, nextAt: new Date(Date.now() + 900_000).toISOString() }
    server.job = { status: 'DEAD', lastErrorSummary: 'Trendyol yanıt vermedi.' }
    press('retry')
    await waitFor(() => toast('Eşleştirme Denenemedi'))
    expect(linkWaitMinutes(['p1', 'p2'], 'TRENDYOL')).toBe(0)
  })

  it('tells a lookup that could not be made with its reason, never as not found', async () => {
    server.job = { status: 'DEAD', lastErrorSummary: 'Trendyol yanıt vermedi.' }
    press('retry')
    await waitFor(() => toast('Eşleştirme Denenemedi'))
    expect(toast('Eşleştirme Denenemedi')).toMatchObject({ kind: 'error', message: `Trendyol, MZ036YNC: Trendyol yanıt vermedi. ${mayBeCut}` })
    // An error stays until it is read, with its Geri Al too.
    expect(toast('Eşleştirme Denenemedi')!.durationMs).toBeUndefined()
    // The variants answered before it stopped are cut already.
    shownAction('Eşleştirme Denenemedi').run()
    await waitFor(() => toast('Bağlantı Geri Alındı'))
    expect(writes().at(-1)).toEqual({ path: '/price-stock-monitor/c-ty/lost-links/unlink/undo', body: { variantIds: ['v1', 'v2'] } })
  })

  it('asks again about what an earlier search cut, without a Geri Al for it', async () => {
    server.lost = []
    server.notHeld = [{ variantId: 'v8' }]
    server.job = { status: 'SUCCEEDED', lastErrorSummary: 'Eşleştirme denendi: 1 varyant yine bulunamadı, bağlantısı kopuk kaldı.' }
    press('retry')
    await waitFor(() => toast('Eşleştirme Denendi'))
    expect(writes()).toEqual([{ path: '/price-stock-monitor/c-ty/lost-links/lookup', body: { variantIds: ['v8'], cutNotFound: true } }])
    expect(toast('Eşleştirme Aranıyor')!.message).not.toContain('koparılır')
    expect(toast('Eşleştirme Denendi')).toMatchObject({ message: 'MZ036YNC: Trendyol’da 1 varyant yine bulunamadı, bağlantısı kopuk kaldı.' })
    expect(toast('Eşleştirme Denendi')!.action).toBeUndefined()
  })

  it('gives back only what this search cut when it asked about both, and nothing when a failed search had none to cut', async () => {
    server.notHeld = [{ variantId: 'v8' }]
    press('retry')
    await waitFor(() => toast('Eşleştirme Denendi'))
    expect(writes()[0].body).toEqual({ variantIds: ['v1', 'v2', 'v8'], cutNotFound: true })
    shownAction('Eşleştirme Denendi').run()
    await waitFor(() => toast('Bağlantı Geri Alındı'))
    expect(writes().at(-1)!.body).toEqual({ variantIds: ['v1', 'v2'] })
    cleanup()
    shown.length = 0
    server.lost = []
    server.job = { status: 'DEAD', lastErrorSummary: 'Trendyol yanıt vermedi.' }
    press('retry')
    await waitFor(() => toast('Eşleştirme Denenemedi'))
    expect(toast('Eşleştirme Denenemedi')).toMatchObject({ message: 'Trendyol, MZ036YNC: Trendyol yanıt vermedi.' })
    expect(toast('Eşleştirme Denenemedi')!.action).toBeUndefined()
  })

  it('opens the search a reload left behind, once', async () => {
    const search: LinkSearch = { productIds: ['p1'], platformCode: 'TRENDYOL', model: 'MZ036YNC', jobs: [{ jobId: 'j-reload', platformName: 'Trendyol', what: 'eşleştirme araması' }], lost: [], lostJobs: ['j-reload'] }
    sessionStorage.setItem('rv-link-searches@anonymous', JSON.stringify([search]))
    const seen: Array<ReturnType<typeof useSaleIntent>> = []
    function Page() { const sale = useSaleIntent(); useEffect(() => { seen.push(sale) }); return null }
    render(<Page />)
    await waitFor(() => seen.at(-1)?.saleIntent)
    expect(seen.at(-1)!.saleIntent).toMatchObject({ productIds: ['p1'], link: 'follow', mark: { model: 'MZ036YNC', platformCode: 'TRENDYOL' } })
    // Taken up: closing it opens nothing more.
    act(() => { startLinkSearch(search); seen.at(-1)!.closeSale(seen.at(-1)!.saleIntent) })
    expect(seen.at(-1)!.saleIntent).toBeNull()
    endLinkSearch(search)
  })
})

describe('Eşleştirmeyi Dene on a product without a link there', () => {
  const answered = 'Eşleştirme denendi: 2 varyant bağlandı, 1 varyant Trendyol\'da bulunamadı.'
  const yes = async () => { await waitFor(dialog); click(byText(dialog()!, 'button', 'Eşleştirmeyi Dene')) }

  it('says what follows a link, asks only after the yes, and tells what was linked', async () => {
    server.lost = []
    server.job = { status: 'SUCCEEDED', lastErrorSummary: answered }
    press('match')
    await waitFor(dialog)
    expect(dialog()!.textContent).toContain('Trendyol Eşleştirmesi Denensin mi?')
    expect(dialog()!.textContent).toContain('yalnız Trendyol’da bağlı olmayan varyantlar')
    expect(dialog()!.textContent).toContain('Bulunan varyantlar bağlanır ve gönderime girer. Stok, sonraki değişiklikte ya da Stok ve Fiyat Kontrolü fark görürse ondan önce gider. Panelde stoğu 0 olan pazaryerinde de 0 olur. Fiyat, sonraki stok ya da fiyat değişikliğinde gider.')
    expect(dialog()!.textContent).not.toContain('koparılır')
    expect(writes()).toEqual([])
    await yes()
    await waitFor(() => toast('Eşleştirme Denendi'))
    expect(writes()).toEqual([{ path: '/price-stock-monitor/c-ty/unmatched-variants/lookup', body: { variantIds: ['v1', 'v2', 'v3'] } }])
    expect(toast('Eşleştirme Denendi')!.message).toBe('Trendyol, MZ036YNC: 2 varyant bağlandı, 1 varyant Trendyol\'da bulunamadı.')
    expect(refresh).toHaveBeenCalledTimes(1)
  })

  it('asks about the lost variants in the same press', async () => {
    press('match')
    await waitFor(dialog)
    expect(dialog()!.textContent).toContain('Bulunamayan varyantların bağlantısı koparılır; Bağlantıyı Geri Al ile geri gelir.')
    await yes()
    await waitFor(() => toast('Eşleştirme Denendi') ?? toast('Eşleştirme Denenemedi'))
    expect(writes().map(call => call.path)).toEqual(['/price-stock-monitor/c-ty/lost-links/lookup', '/price-stock-monitor/c-ty/unmatched-variants/lookup'])
  })

  it('says by the marketplace what a new link sends by itself', async () => {
    const said = async (code: string) => { press('match', code); await waitFor(dialog); const text = dialog()!.textContent!; cleanup(); return text }
    expect(await said('PTTAVM')).toContain('bağlanır. Ürün, paneldeki stok ve fiyatıyla bütün olarak gider. Panelde stoğu 0 olan pazaryerinde de 0 olur.')
    expect(await said('N11')).toContain('bağlanır. Paneldeki stok kendiliğinden, fiyat sonraki stok ya da fiyat değişikliğinde gider.')
    for (const code of ['HEPSIBURADA', 'SHOPIFY']) expect(await said(code)).toContain('Bulunan varyantlar bağlanır ve gönderime girer. Stok, sonraki değişiklikte ya da Stok ve Fiyat Kontrolü fark görürse ondan önce gider. Panelde stoğu 0 olan pazaryerinde de 0 olur. Fiyat, sonraki stok ya da fiyat değişikliğinde gider.')
  })

  it('asks nothing on Vazgeç, and says so when nothing can be looked for', async () => {
    press('match')
    await waitFor(dialog)
    click(byText(dialog()!, 'button', 'Vazgeç'))
    await waitFor(() => !dialog())
    expect(writes()).toEqual([])
    cleanup()
    server.lost = []
    server.lookup = { jobId: null, asked: 0, askedRecently: 0, notAskable: 3, nextAt: null }
    press('match')
    await yes()
    await waitFor(() => toast('Aranacak Varyant Yok'))
    expect(toast('Aranacak Varyant Yok')!.message).toBe('MZ036YNC: aranabilecek varyant yok. Taslak ürünler ve Trendyol gönderimi süren varyantlar aranmaz.')
  })
})

describe('Bağlantıyı Kopar on one marketplace', () => {
  it('names the count and what stays, sends only after the yes, and takes it back with Geri Al', async () => {
    press('unlink')
    await waitFor(dialog)
    expect(dialog()!.textContent).toContain('Trendyol Bağlantısı Koparılsın mı?')
    expect(dialog()!.textContent).toContain('MZ036YNC: Trendyol’da bulunamayan 2 varyantın bağlantısı koparılır.')
    expect(dialog()!.textContent).toContain('Pazaryerindeki ilana dokunulmaz')
    expect(dialog()!.textContent).toContain('sonra da aynı menüdeki Bağlantıyı Geri Al ile geri bağlayabilirsin.')
    const invalidated = vi.spyOn(client, 'invalidateQueries')
    expect(writes()).toEqual([])
    click(byText(dialog()!, 'button', 'Bağlantıyı Kopar'))
    await waitFor(() => toast('Bağlantı Koparıldı'))
    expect(writes()).toEqual([{ path: '/price-stock-monitor/c-ty/lost-links/unlink', body: { variantIds: ['v1', 'v2'] } }])
    expect(toast('Bağlantı Koparıldı')!.action!.label).toBe('Geri Al')
    // Sorunlar and its counters are read again with the list.
    expect(invalidated.mock.calls.map(call => call[0]!.queryKey![0])).toEqual(expect.arrayContaining(['operational-issues', 'price-stock-monitor']))
    toast('Bağlantı Koparıldı')!.action!.run()
    await waitFor(() => toast('Bağlantı Geri Alındı'))
    expect(writes()[1]).toEqual({ path: '/price-stock-monitor/c-ty/lost-links/unlink/undo', body: { variantIds: ['v1', 'v2'] } })
    expect(refresh).toHaveBeenCalledTimes(2)
  })

  it('says nothing about the whole model where a cut variant is left out of a send', async () => {
    press('unlink')
    await waitFor(dialog)
    expect(dialog()!.textContent).not.toContain('tek ürün olarak alır')
    click(byText(dialog()!, 'button', 'Vazgeç'))
  })

  it.each([['PTTAVM', 'PttAVM'], ['SHOPIFY', 'Shopify']])('warns that a cut variant may go again with its model (%s)', async (code, name) => {
    press('unlink', code)
    await waitFor(dialog)
    expect(dialog()!.textContent).toContain(`${name} modeli tek ürün olarak alır: modelin başka bir varyantını yayınlarsan kopardığın varyant da yeniden gidebilir.`)
    click(byText(dialog()!, 'button', 'Vazgeç'))
  })

  it('offers Geri Al again when the taking back itself failed', async () => {
    press('unlink')
    await waitFor(dialog)
    click(byText(dialog()!, 'button', 'Bağlantıyı Kopar'))
    await waitFor(() => toast('Bağlantı Koparıldı'))
    next.push({ end: '/undo', answer: new TypeError('Failed to fetch') })
    toast('Bağlantı Koparıldı')!.action!.run()
    await waitFor(() => toast('Bağlantı Geri Alınamadı'))
    expect(toast('Bağlantı Geri Alınamadı')).toMatchObject({ kind: 'error', action: { label: 'Geri Al' } })
    toast('Bağlantı Geri Alınamadı')!.action!.run()
    await waitFor(() => toast('Bağlantı Geri Alındı'))
  })

  it('gives the cut links back later from the menu, without a question', async () => {
    press('relink')
    await waitFor(() => toast('Bağlantı Geri Alındı'))
    expect(calls[0].path).toBe('/price-stock-monitor/c-ty/lost-links?productIds=p1%2Cp2&page=1&pageSize=200&health=UNLINKED')
    expect(writes()).toEqual([{ path: '/price-stock-monitor/c-ty/lost-links/unlink/undo', body: { variantIds: ['v1', 'v2'] } }])
    expect(dialog()).toBeNull()
  })

  it('changes nothing on Vazgeç, and says so when no variant is lost any more', async () => {
    press('unlink')
    await waitFor(dialog)
    click(byText(dialog()!, 'button', 'Vazgeç'))
    await waitFor(() => !dialog())
    expect(writes()).toEqual([])
    cleanup()
    server.lost = []
    press('unlink')
    await waitFor(() => toast('Değişen Bir Şey Yok'))
    expect(writes()).toEqual([])
  })
})
