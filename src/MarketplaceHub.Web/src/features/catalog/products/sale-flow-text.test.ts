import { describe, expect, it } from 'vitest'
import type { FollowedJob, FollowedJobDetail, JobOutcome } from '../../../shared/job-outcome'
import { saleChanges, saleConfirmation, saleNothingText, saleOutcomeFeedback, saleRow, saleSendLabel } from './sale-flow-text'
import { pazaramaStore, pttStore } from './sale-request.fixture'

describe('what the owner is asked', () => {
  it('on Trendyol says what an archive is, pauses price and stock while closed and sends what is owed before opening', () => {
    const trendyol = { ...pazaramaStore, platformCode: 'TRENDYOL', displayName: 'Trendyol', reportsSaleState: true, closesByArchive: true, stockBeforeOpening: true, open: { ...pazaramaStore.close } }
    const closing = saleConfirmation('MZ036YNC', trendyol, true).lines
    const opening = saleConfirmation('MZ036YNC', trendyol, false).lines
    expect(closing).toContain('Trendyol’da kapatmak ürünü arşive alır; ürün silinmez, Trendyol’da görünmez olur.')
    expect(closing.some(line => line.startsWith('Kapalıyken Trendyol’a fiyat ve stok gönderilmez.'))).toBe(true)
    expect(opening).toContain('Bekleyen fiyat ve stok değişikliği varsa önce o gönderilir, ürün sonra açılır.')
    expect(opening.join(' ')).not.toContain('açılıştan hemen sonra')
    expect([...closing, ...opening].join(' ')).not.toContain(' · ')
  })

  it('on Shopify says that closing takes the whole product to a draft and price and stock keep flowing', () => {
    const shopify = { ...pttStore, platformCode: 'SHOPIFY', displayName: 'Shopify', closesAsDraft: true }
    const closing = saleConfirmation('MZ036YNC', shopify, true).lines
    const opening = saleConfirmation('MZ036YNC', shopify, false).lines
    expect(closing).toContain('Shopify’da kapatmak ürünü taslağa alır; ürün silinmez ama Online Store, POS ve bağlı öteki satış kanallarının hepsinden çekilir.')
    expect(closing.some(line => line.startsWith('Shopify’da bir ürün modelin tüm renklerini taşır; renklerin hepsi birlikte taslağa alınır ya da açılır.'))).toBe(true)
    expect(closing).toContain('Kapalıyken fiyat ve stok güncellemeleri sürer.')
    expect(opening).toContain('Shopify’da açmak ürünü taslaktan çıkarıp yeniden etkin yapar; ürün yayınlı olduğu satış kanallarına döner.')
    expect([...closing, ...opening].join(' ')).not.toContain(' · ')
    expect(opening).toContain('Bekleyen fiyat ve stok değişikliği varsa önce o gönderilir, ürün sonra açılır.')
    expect(saleRow(shopify, true).note).toContain('taslağa alır')
  })

  it('on Hepsiburada pauses price and stock while closed and sends what is owed before opening; n11 opens first', () => {
    const hepsiburada = { ...pazaramaStore, platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', reportsSaleState: true, stockBeforeOpening: true, codeLabel: 'SKU’su', open: pazaramaStore.close }
    expect(saleConfirmation('MZ036YNC', hepsiburada, true).lines.some(line => line.startsWith('Kapalıyken Hepsiburada’ya fiyat ve stok gönderilmez.'))).toBe(true)
    expect(saleConfirmation('MZ036YNC', hepsiburada, false).lines).toContain('Bekleyen fiyat ve stok değişikliği varsa önce o gönderilir, ürün sonra açılır.')
    const n11 = { ...pazaramaStore, platformCode: 'N11', displayName: 'N11', reportsSaleState: true, codeLabel: 'stok kodu', withoutCodeVariants: 3, open: pazaramaStore.close }
    const opening = saleConfirmation('MZ036YNC', n11, false).lines
    expect(opening).toContain('Kapalıyken değişen fiyat ve stok açılıştan hemen sonra gönderilir; o gelene kadar N11’de eski stokla satılabilir.')
    expect(opening).toContain('3 varyantın N11 stok kodu panelde yok; bunlar gönderilmez. Platformdan Ürün Çek ile eşleştirin.')
  })

  it('names the model, the marketplace, what is affected and what is not', () => {
    const question = saleConfirmation('MZ036YNC', { ...pttStore, open: { ...pttStore.open, models: 1, cards: 1, variants: 24, extraCards: 3 } }, false)
    expect(question.title).toBe('PttAVM’de Satışa Açılsın mı?')
    expect(question.lines).toEqual([
      'MZ036YNC: 4 renk kartındaki 24 varyant PttAVM’de satışa açılacak.',
      'PttAVM bir modelin tüm renklerini birlikte açar ya da kapatır. Bu satırda olmayan 3 renk kartı da birlikte açılacak.',
      'Bekleyen fiyat ve stok değişikliği varsa önce o gönderilir, ürün sonra açılır.',
      'Diğer pazaryerleri ve ürünün paneldeki satış durumu değişmez.'
    ])
  })

  it('says what happens to price and stock while closed, and when the marketplace will not report the result', () => {
    expect(saleConfirmation('MZ036YNC', pttStore, true).lines).toContain('Kapalıyken fiyat ve stok güncellemeleri sürer.')
    const pazarama = saleConfirmation('MZ036YNC', pazaramaStore, true).lines
    expect(pazarama).toContain('Kapalıyken Pazarama’ya fiyat ve stok gönderilmez. Yeniden buradan açın: Pazarama panelinden açılan ürüne stok gitmez.')
    // Pazarama opens first and takes the stock after: said before he confirms.
    expect(saleConfirmation('MZ036YNC', { ...pazaramaStore, open: pazaramaStore.close }, false).lines)
      .toContain('Kapalıyken değişen fiyat ve stok açılıştan hemen sonra gönderilir; o gelene kadar Pazarama’da eski stokla satılabilir.')
    expect(saleRow({ ...pazaramaStore, open: pazaramaStore.close }, false).note).toContain('o gelene kadar Pazarama’da eski stokla satılabilir.')
    expect(pazarama.at(-1)).toBe('Pazarama satış durumunu bildirmez; sonucu Pazarama panelinden kontrol edin.')
    expect(pazarama.join(' ')).not.toContain('tüm renklerini')
  })

  it('says why nothing would change', () => {
    expect(saleNothingText(pazaramaStore, false)).toBe('Pazarama’da zaten satışa açık.')
    expect(saleNothingText({ ...pttStore, open: { ...pttStore.open, models: 0, waitingModels: 1 } }, false)).toBe('PttAVM’de aynı istek sürüyor; sonuç gelince bildirilecek.')
    expect(saleNothingText({ ...pttStore, close: { ...pttStore.close, models: 0, alreadyModels: 0 } }, true)).toBe('Bu ürün PttAVM’ye bağlı değil.')
  })
})

describe('a store in the bulk window', () => {
  it('counts what changes, what is there already, what is not linked and the colour cards that come along', () => {
    const row = saleRow(pttStore, false)
    expect(row).toMatchObject({ main: '2 model satışa açılacak', detail: '8 renk kartı, 48 varyant', facts: [['Zaten Satışta', 4], ['Bağlı Değil', 1]] })
    expect(row.note).toBe('Seçiminizde olmayan 5 renk kartı da birlikte açılacak: PttAVM bir modelin tüm renklerini birlikte açar ya da kapatır.')
    expect(saleRow(pazaramaStore, true)).toMatchObject({
      main: '7 model satışa kapatılacak', facts: [],
      note: 'Kapalıyken Pazarama’ya fiyat ve stok gönderilmez. Yeniden buradan açın: Pazarama panelinden açılan ürüne stok gitmez. Pazarama satış durumunu bildirmez; sonucu Pazarama panelinden kontrol edin.'
    })
    // Nothing to do there: no note about what would happen.
    expect(saleRow(pazaramaStore, false)).toMatchObject({ main: 'Satışa açılacak model yok', facts: [['Zaten Satışta', 7]], note: undefined })
  })

  it('keeps a store that takes no request out, with its reason', () => {
    const off = { ...pttStore, ready: false, notReadyReason: 'Pazaryerine gönderim kapalı.' }
    expect(saleChanges(off, false)).toBe(0)
    expect(saleRow(off, false)).toMatchObject({ main: 'Pazaryerine gönderim kapalı.', detail: '' })
  })

  it('names the button after what it does', () => {
    expect(saleSendLabel([], true)).toBe('Satışa Kapat')
    expect(saleSendLabel([pttStore], false)).toBe('2 Modeli Satışa Aç')
    expect(saleSendLabel([pttStore, pazaramaStore], true)).toBe('2 Mağazada Satışa Kapat')
  })
})

describe('the result', () => {
  const job: FollowedJob = { jobId: 'j1', platformName: 'PttAVM', what: 'satışa açma isteği', label: 'MZ036YNC' }
  const detail = (status: string, lastErrorSummary: string | null = null) => new Map([['j1', { job: { id: 'j1', status, lastErrorSummary } } as unknown as FollowedJobDetail]])
  const feedback = (outcome: JobOutcome, details = detail('SUCCEEDED')) => saleOutcomeFeedback([outcome], [job], details, false)

  it('says an unread result as the bell does, never as opened', () => {
    const note = 'PttAVM isteği kabul etti ama ürünün yeni durumu okunamadı.'
    expect(feedback({ state: 'unconfirmed', line: 'x' }, detail('SUCCEEDED', note))).toMatchObject({
      kind: 'info', title: 'Satışa Açma Sonucu Bilinmiyor', unconfirmed: true, lines: [`PttAVM: MZ036YNC için istek gönderildi ama sonucu bilinmiyor. ${note}`]
    })
  })

  it('says opened only when the job ended without a note, that is when the list showed it', () => {
    expect(feedback({ state: 'succeeded', line: 'x' })).toMatchObject({ kind: 'success', title: 'PttAVM’de Satışa Açıldı', lines: ['PttAVM: MZ036YNC satışa açıldı.'], settled: true })
    const note = 'Pazarama isteği kabul etti; yeni satış durumunu bildirmiyor.'
    expect(feedback({ state: 'succeeded', line: 'x' }, detail('SUCCEEDED', note))).toMatchObject({ kind: 'info', title: 'PttAVM’de İstek Kabul Edildi', lines: [note] })
  })

  it('shows the marketplace’s own words of a refusal, and an unclear answer as waiting for a check', () => {
    expect(feedback({ state: 'failed', line: 'x', reason: 'PttAVM: Ürün bulunamadı' })).toMatchObject({ kind: 'error', title: 'PttAVM’de Satışa Açılamadı', lines: ['PttAVM: Ürün bulunamadı.'] })
    expect(feedback({ state: 'review', line: 'x', reason: 'Yanıt alınamadı' })).toMatchObject({ kind: 'warning', title: 'Satışa Açma Kontrol Bekliyor' })
  })

  it('never reads a running or unreadable job as done', () => {
    expect(feedback({ state: 'running', line: 'x' })).toMatchObject({ kind: 'info', title: 'Satışa Açma Sürüyor', settled: false })
    expect(feedback({ state: 'unknown', line: 'okunamadı' })).toMatchObject({ kind: 'info', title: 'Sonuç Henüz Bilinmiyor', lines: ['okunamadı'], settled: false })
  })
})
