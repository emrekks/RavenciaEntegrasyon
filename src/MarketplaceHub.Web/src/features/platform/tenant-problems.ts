import { platformDisplayName, TRENDYOL_EFATURAM_CODE } from '../../shared/platform-names'
import type { UiIconName } from '../../shared/components/UiIcon'
import type { TenantDetail } from './platform-tenants'
import { count, listed, partOf, sinceText, suffixed, whenText } from './tenant-problem-text'

export type TenantProblem = TenantDetail['problems'][number]
export type TenantStore = TenantDetail['stores'][number]
export type StoreCells = NonNullable<TenantStore['cells']>
export type StoreCell = StoreCells['orders']

/** What passes by itself is one quiet line, no problem (PlatformProblemSolvers.Itself). */
export const isProblem = (problem: TenantProblem) => problem.solver !== 'ITSELF'
export const problemKey = (problem: TenantProblem) => [problem.kind, problem.connectionId, problem.ownerUserId, problem.area].join(':')

/** The marketplace's name; the store's own where a firm has two stores of one marketplace. */
export function storeName(store: { platformCode?: string | null; displayName?: string | null }, stores: readonly TenantStore[]) {
  const twice = stores.filter(other => other.platformCode === store.platformCode).length > 1
  return (twice && store.displayName) || platformDisplayName(store.platformCode, store.displayName ?? 'Mağaza')
}

const solvers: Record<string, string> = { ADMIN: 'Sen Çözersin', SOFTWARE: 'Yazılım Hatası' }
export const solverLabel = (problem: TenantProblem) => solvers[problem.solver] ?? problem.solver

/** "3’ünü sen çözersin, 1’i yazılımın kendi hatası." */
export function solversText(problems: readonly TenantProblem[]) {
  const software = problems.filter(problem => problem.solver === 'SOFTWARE').length
  const mine = problems.length - software
  if (software === 0) return 'Sen çözersin.'
  return mine === 0 ? 'Yazılımın kendi hatası.' : `${listed(mine)} sen çözersin, ${partOf(software)} yazılımın kendi hatası.`
}

const icons: Record<string, UiIconName> = { OWNER_LOCKED: 'lock', OWNER_MISSING: 'users', PACKAGE_FULL: 'package' }
/** For a problem of the whole firm; one of a store shows the marketplace's mark. */
export const problemIcon = (kind: string): UiIconName => icons[kind] ?? 'alert'

const areas: Record<string, [title: string, what: string]> = {
  ORDERS: ['Sipariş Okuması Durdu', 'Siparişler'], RETURNS: ['İade Okuması Durdu', 'İadeler'], QUESTIONS: ['Soru Okuması Durdu', 'Müşteri soruları'],
  PRODUCTS: ['Ürün Okuması Durdu', 'Ürünler'], REFERENCE: ['Kategori Okuması Durdu', 'Kategori, marka ve özellik listesi'], INVOICES: ['Fatura Kontrolü Durdu', 'Pazaryerindeki faturalar'],
  FINANCE: ['Hakediş Okuması Durdu', 'Hakediş ve kesintiler'], STOCK_CHECK: ['Stok Kontrolü Durdu', 'Pazaryerindeki stoklar']
}

// PlatformProblemCodes.Told: a sort of failure, a code the panel knows, or OTHER, which says nothing.
function reason(code: string | null | undefined, store: string) {
  if (!code || code === 'OTHER') return ''
  if (/(^|_)(CREDENTIALS?_(REJECTED|INVALID)|REJECTED_CREDENTIALS|AUTHENTICATION_FAILED)$/.test(code)) return ` ${store} o sırada anahtarı kabul etmiyordu.`
  if (/(^|_)(ACCESS_DENIED|ACCESS_FORBIDDEN|SCOPE_DENIED|OPERATION_FORBIDDEN|SHOP_NOT_PERMITTED)$/.test(code)) return ` ${store} bu anahtarla o işleme izin vermiyordu.`
  return code === 'NO_ANSWER' ? ` ${store} yanıt vermedi.` : code === 'RATE_LIMITED' ? ` ${store} istek sınırına takıldı.` : code === 'REQUEST_REFUSED' ? ` ${store} isteği kabul etmedi.` : ` Hata kodu: ${code}.`
}

const ownPages: ReadonlyArray<[path: string, todo: string]> = [
  ['/jobs?sekme=sorunlar', 'Nedeni İşlem Takibi’nde, Sorunlar sekmesinde yazıyor.'],
  ['/orders/unreadable', 'Okunamayan Siparişler sayfasında bekliyor.'],
  ['/returns/unreadable', 'Okunamayan İadeler sayfasında bekliyor.'],
  ['/integrations', 'Entegrasyonlar’da bilgilerini kontrol edip yeniden test et.']
]
/** Where his own panel shows the problem; undefined for one it has no page for. */
export const ownTodo = (href: string) => ownPages.find(([path]) => href.startsWith(path))?.[1]

export type ProblemText = { title: string; why: string; todo: string }

// What several lines ask for in the same words.
const checkAgain = 'Bilgilerini Entegrasyonlar’da kontrol edip yeniden test etmeleri gerekir.', testNow = 'Entegrasyonlar’da Bağlantıyı Test Et’e basmaları gerekir.'
const inProblems = 'Nedeni firmanın panelinde, Sorunlar’da yazıyor. Yeniden başlatma da oradadır.'
const biggerPackage = 'Paketini değiştir ya da sınırını artır.'

/** The invoice provider is an account, no store: nothing is read from it and its key is an e-mail and a password. */
function providerText({ kind, code }: TenantProblem, name: string, tell: string): ProblemText | null {
  switch (kind) {
    case 'KEY_REJECTED': return { title: 'E-Faturam Girişi Reddedildi', why: `${name} kayıtlı e-posta ve parolayı artık kabul etmiyor. Fatura kesilemiyor.`, todo: `${tell}Bilgilerini Entegrasyonlar’da yeniden girmeleri gerekir.` }
    case 'STORE_TEST_FAILED': return { title: 'E-Faturam Testi Geçmedi', why: `${name} hesabının son bağlantı testi geçmedi.${reason(code, name)}`, todo: tell + checkAgain }
    case 'STORE_UNTESTED': return { title: 'E-Faturam Test Edilmedi', why: `${name} hesabı test edilmediği için fatura kesilemiyor.`, todo: tell + testNow }
    case 'STORE_ELSEWHERE': return { title: 'E-Faturam Hesabı Başka Firmada Kayıtlı', why: `Bu ${name} hesabı başka bir firmada bağlı olduğu için burada çalışmıyor.`, todo: `${tell}Doğru hesabın bilgilerini girmeleri gerekir.` }
    case 'ACCESS_MISSING': return { title: 'E-Faturam Yetkisi Eksik', why: `${name} bu hesapla bazı işlemlere izin vermiyor.`, todo: `${tell}Hesabın yetkisini açıp bağlantıyı yeniden test etmeleri gerekir.` }
    default: return null
  }
}

/** What one line of Dikkat İsteyenler says (PlatformProblemKinds). A kind this page does not know yet is shown by its code. */
export function problemText(problem: TenantProblem, stores: readonly TenantStore[], now = new Date()): ProblemText {
  const store = problem.connectionId ? storeName({ platformCode: problem.platformCode, displayName: problem.storeName }, stores) : 'Pazaryeri'
  const n = count(problem.count)
  const tell = problem.notice ? 'Firmaya bildir. ' : ''
  const why = reason(problem.code, store)
  const provider = problem.platformCode === TRENDYOL_EFATURAM_CODE && providerText(problem, store, tell)
  if (provider) return provider
  switch (problem.kind) {
    case 'KEY_REJECTED': return { title: 'Anahtar Reddedildi', why: `${store} kayıtlı anahtarı artık kabul etmiyor. Bu mağazada hiçbir aktarım çalışmıyor.`, todo: `${tell}${store} panelinden yeni anahtarı alıp Entegrasyonlar’da girmeleri gerekir.` }
    case 'STORE_TEST_FAILED': return { title: 'Bağlantı Testi Geçmedi', why: `${store} bağlantısının son testi geçmedi.${why}`, todo: tell + checkAgain }
    case 'STORE_UNTESTED': return { title: 'Bağlantı Test Edilmedi', why: `${store} mağazası test edilmediği için siparişleri okunmuyor.`, todo: tell + testNow }
    case 'STORE_ELSEWHERE': return { title: 'Mağaza Başka Firmada Kayıtlı', why: `Bu ${store} mağazası başka bir firmada bağlı olduğu için burada çalışmıyor.`, todo: `${tell}Doğru mağazanın bilgilerini girmeleri gerekir.` }
    case 'ACCESS_MISSING': return { title: 'Erişim İzni Eksik', why: `${store} bu anahtarla bazı bilgilere erişim vermiyor.`, todo: `${tell}${store} panelinde anahtarın izinlerini açmaları gerekir.` }
    case 'ORDERS_STALLED': return { title: 'Sipariş Okuması Durdu', why: `${store} siparişleri okunamıyor. Yeni siparişler panele düşmüyor.`, todo: 'Panel okumayı kendiliğinden yeniden dener. Sürerse pazaryerinin düzelmesi beklenir.' }
    case 'READ_STOPPED': {
      const [title, what] = areas[problem.area ?? ''] ?? ['Okuma Durdu', 'Bilgiler']
      // Ürün Çek is started by hand: no later read takes its place.
      if (problem.code === 'TENANT_QUOTA_REACHED') return { title: 'Ürünler Pakete Sığmadı', why: `${store} ürünleri firmanın ürün sınırına sığmadığı için hiçbiri aktarılmadı.`, todo: `${biggerPackage} Sonra firma Ürün Çek’i yeniden başlatır.` }
      if (problem.area === 'PRODUCTS') return { title, why: `${what} ${store} mağazasından okunamadı.${why}`, todo: 'Firma Ürün Çek’i yeniden başlatır. Okuma geçince bu satır kalkar.' }
      return { title, why: `${what} ${store} mağazasından okunamadı.${why}`, todo: 'Panel sonraki okumada yeniden dener. Okuma geçince bu satır kalkar.' }
    }
    case 'SENDS_HELD': return { title: 'Gönderimler Bekliyor', why: 'Firma yeniden açıldı ama siparişleri hâlâ okunamadı. O zamana kadar stok, fiyat ve ürün gönderilmez.', todo: 'Mağazaların bağlantısı ve sipariş okuması kontrol edilir.' }
    case 'OWNER_LOCKED': return { title: 'Sahibin Girişi Engelli', why: `${problem.ownerName ?? 'Sahip'} hesabına bir ağdan art arda yanlış parola ya da kod girildi. Deneyen kendisi olmayabilir.`,
      todo: problem.until ? `Kilidi aç ya da bekle, ${suffixed(whenText(problem.until, now), 'at')} kendiliğinden açılır.` : 'Kilidi aç.' }
    case 'OWNER_MISSING': return { title: 'Firmanın Sahibi Yok', why: 'Bu firmanın etkin sahibi yok, bekleyen daveti de yok.', todo: 'Aşağıdaki Sahip bölümünden bir sahip ata.' }
    case 'PACKAGE_FULL': return problem.area === 'STORAGE'
      ? { title: 'Dosya Alanı Doldu', why: `Paketindeki ${n} GB dosya alanının hepsi dolu. Yeni resim ve belge yüklenemez.`, todo: biggerPackage }
      : { title: 'Ürün Sınırı Doldu', why: `Paketindeki ${n} ürünün hepsi kullanılıyor. Yeni ürün eklenemez.`, todo: biggerPackage }
    case 'PANEL_FAULT': return { title: 'Panel Hatası', why: `Panelin kendi hatası yüzünden ${n} iş durdu.`, todo: 'Ekrandan çözülmez, yazılımın düzeltilmesi gerekir.' }
    case 'SENDS_FAILED': return { title: 'Stok ve Fiyat Gönderilemedi', why: `${store} mağazasına ${n} stok ve fiyat gönderimi tamamlanamadan durdu.${why}`, todo: inProblems }
    case 'PRODUCT_SEND_FAILED': return { title: `${n} Ürün Gönderilemedi`, why: `${store} mağazasına ${n} ürün gönderimi tamamlanamadan durdu.${why}`, todo: inProblems }
    case 'ORDERS_UNREADABLE': return { title: `${n} Sipariş İçeri Alınamadı`, why: `${store} siparişi geldi ama panele alınamadı.`, todo: 'Nedeni firmanın panelinde, Okunamayan Siparişler’de yazıyor.' }
    case 'RETURNS_UNREADABLE': return { title: `${n} İade İçeri Alınamadı`, why: `${store} iadesi geldi ama panele alınamadı.`, todo: 'Nedeni firmanın panelinde, Okunamayan İadeler’de yazıyor.' }
    case 'WORK_FAILED': return { title: `${n} İş Tamamlanamadı`, why: `${n} iş tamamlanamadan durdu.${why}`, todo: inProblems }
    default: return { title: problem.kind, why: `${n} kayıt.${why}`, todo: 'Bu satırın açıklaması için sayfayı yenile.' }
  }
}

/** What the panel tries again by itself. That the marketplace is silent is said only when it was; a job waits for other things too. */
export const retryingText = (problem: TenantProblem, stores: readonly TenantStore[]) =>
  `${storeName({ platformCode: problem.platformCode, displayName: problem.storeName }, stores)} ${problem.code === 'NO_ANSWER' ? 'şu an yanıt vermiyor' : 'için bekleyen bir iş var'}, panel kendiliğinden yeniden deniyor.`

/** The columns of Mağazalar, in its order. */
export const flows: ReadonlyArray<[key: keyof StoreCells, label: string]> = [['orders', 'Sipariş'], ['returns', 'İade'], ['questions', 'Soru'], ['products', 'Ürün'], ['stock', 'Stok'], ['price', 'Fiyat'], ['invoices', 'Fatura']]

const cellWords: Record<string, (n: string) => string> = { STOPPED: () => 'Durdu', UNREADABLE: n => `${n} Alınamadı`, FAILED: n => `${n} Hata` }
/** The time of the last transfer, or in a word what is wrong with it; "—" when there is none. */
export function cellText(cell: StoreCell, now = new Date()): { text: string; bad: boolean } {
  const word = cellWords[cell.state]
  return word ? { text: word(count(cell.count)), bad: true } : { text: cell.at ? whenText(cell.at, now) : '—', bad: false }
}

/** What stands in place of the cells of a store that does not work as a whole (PlatformStoreStates). */
export function storeStateText(store: TenantStore, now = new Date()): { text: string; bad: boolean } {
  switch (store.state) {
    case 'KEY_REJECTED': return { text: store.since ? `Anahtar reddedildi, ${sinceText(store.since, now)} aktarım yok` : 'Anahtar reddedildi, aktarım yok', bad: true }
    case 'ACCESS_MISSING': return { text: 'Erişim izni eksik, aktarım yok', bad: true }
    case 'UNTESTED': return { text: 'Bağlantısı test edilmedi, aktarım yok', bad: true }
    case 'TEST_FAILED': return { text: 'Bağlantı testi geçmedi, aktarım yok', bad: true }
    case 'ELSEWHERE': return { text: 'Başka bir firmada kayıtlı, aktarım yok', bad: true }
    case 'TESTING': return { text: 'Bağlantısı deneniyor', bad: false }
    case 'OFF': return { text: 'Firma kapatmış', bad: false }
    case 'CLOSED': return { text: 'Çalışma alanı kapalı', bad: false }
    default: return { text: '—', bad: false }
  }
}
