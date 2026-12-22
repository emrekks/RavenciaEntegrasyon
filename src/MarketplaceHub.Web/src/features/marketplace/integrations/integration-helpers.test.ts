import { describe, expect, it } from 'vitest'
import {
  connectionActiveFeedback,
  connectionEnvironmentLabel,
  disconnectDialogDescription,
  connectionStatusLabel,
  connectionTestFeedback,
  credentialRequestBody,
  invoiceCreationFeedback,
  readIntegrationListState,
  stageTestOrderAvailable,
  trendyolUserAgentNotice,
  writeIntegrationListState
} from './integration-helpers'

describe('integration helpers', () => {
  it('builds the credential body of each platform', () => {
    const data = new FormData()
    data.set('apiKey', 'key'); data.set('apiSecret', 'secret'); data.set('email', 'a@b.test'); data.set('password', '')
    expect(credentialRequestBody('N11', data)).toEqual({ apiKey: 'key', apiSecret: 'secret' })
    // PTT AVM's rotation form asks for the API user name (apiKey field) and the API password (apiSecret field).
    expect(credentialRequestBody('PTTAVM', data)).toEqual({ pttAvmUsername: 'key', pttAvmPassword: 'secret' })
    expect(credentialRequestBody('TRENDYOL_EFATURAM', data)).toEqual({ email: 'a@b.test', password: null })
  })

  it('names the environment in Turkish (W32)', () => {
    expect(connectionEnvironmentLabel('TRENDYOL', 'PRODUCTION')).toBe('Canlı')
    expect(connectionEnvironmentLabel('TRENDYOL', 'STAGE')).toBe('Test Ortamı')
    expect(connectionEnvironmentLabel('SHOPIFY', 'STAGE')).toBe('Canlı')
    expect(connectionEnvironmentLabel('PTTAVM', 'STAGE')).toBe('Canlı')
  })

  it('offers the test order on every Trendyol or Hepsiburada test connection, without a fixed store number (W32)', () => {
    expect(stageTestOrderAvailable({ platformCode: 'TRENDYOL', environment: 'STAGE' })).toBe(true)
    expect(stageTestOrderAvailable({ platformCode: 'HEPSIBURADA', environment: 'STAGE' })).toBe(true)
    expect(stageTestOrderAvailable({ platformCode: 'TRENDYOL', environment: 'PRODUCTION' })).toBe(false)
    expect(stageTestOrderAvailable({ platformCode: 'N11', environment: 'STAGE' })).toBe(false)
  })

  it('reads and writes the list filters in the address (W16)', () => {
    expect(readIntegrationListState(new URLSearchParams())).toEqual({ view: 'ALL', filter: 'ALL', platform: 'ALL' })
    expect(readIntegrationListState(new URLSearchParams('gorunum=bagli&durum=dikkat&platform=hepsiburada'))).toEqual({ view: 'ACTIVE', filter: 'ATTENTION', platform: 'HEPSIBURADA' })
    expect(readIntegrationListState(new URLSearchParams('durum=x&platform=amazon'))).toEqual({ view: 'ALL', filter: 'ALL', platform: 'ALL' })
    expect(readIntegrationListState(new URLSearchParams('platform=pttavm')).platform).toBe('PTTAVM')
    expect(writeIntegrationListState(new URLSearchParams('gorunum=bagli'), { platform: 'TRENDYOL_EFATURAM' }).toString()).toBe('gorunum=bagli&platform=trendyol_efaturam')
    expect(writeIntegrationListState(new URLSearchParams('gorunum=bagli&durum=aktif'), { view: 'ALL', filter: 'ALL' }).toString()).toBe('')
  })
})

describe('trendyolUserAgentNotice', () => {
  it('accepts the documented format for the store id', () => {
    expect(trendyolUserAgentNotice('123456 - Ravencia', '123456')).toBeNull()
    expect(trendyolUserAgentNotice('123456 - Ravencia', '')).toBeNull()
    expect(trendyolUserAgentNotice('', '123456')).toBeNull()
  })
  it('warns without blocking for another format or seller', () => {
    expect(trendyolUserAgentNotice('Firma - Entegrasyon', '123456')?.kind).toBe('warning')
    expect(trendyolUserAgentNotice('654321 - Ravencia', '123456')?.kind).toBe('warning')
    expect(trendyolUserAgentNotice('123456 - Ravencia Entegrasyon', '123456')?.kind).toBe('warning')
  })
  it('reports an identity that cannot be sent as a header', () => {
    expect(trendyolUserAgentNotice('123456 - Gümüş', '123456')?.kind).toBe('error')
  })

  it('reports a connection test in the seller’s words, naming the marketplace', () => {
    const passed = connectionTestFeedback('Pazarama', { succeeded: true })
    expect(passed).toMatchObject({
      kind: 'success',
      title: 'Bağlantı Testi Başarılı',
      message: 'Pazarama mağazasına erişim doğrulandı. Mağazada hiçbir ürün, stok, fiyat veya sipariş değiştirilmedi.',
      context: { record: true, operation: 'Bağlantı testi' }
    })
    expect(passed.message).not.toMatch(/dış yazma|yetenek/iu)
    const failed = connectionTestFeedback('PTT AVM', { succeeded: false, errorCode: 'AUTH_FAILED', errorSummary: 'Kullanıcı adı veya şifre hatalı.' })
    expect(failed).toMatchObject({ kind: 'error', title: 'Bağlantı Testi Başarısız', message: 'PTT AVM mağazasına erişilemedi: Kullanıcı adı veya şifre hatalı.', context: { code: 'AUTH_FAILED' } })
  })

  it('says a test a busy connection turned away was not made, never that the store cannot be reached', () => {
    const errorSummary = 'Bu bağlantıda aynı türde başka bir işlem sürüyor; test çalıştırılmadı. Süren işlem bitince yeniden deneyin.'
    const busy = connectionTestFeedback('Trendyol', { succeeded: false, errorCode: 'CONNECTION_OPERATION_BUSY', errorSummary })
    expect(busy).toMatchObject({ kind: 'warning', title: 'Bağlantı Testi Yapılmadı', message: errorSummary, context: { code: 'CONNECTION_OPERATION_BUSY' } })
    expect(connectionTestFeedback('Trendyol', { succeeded: false, errorCode: 'CONNECTION_OPERATION_BUSY' }).message).not.toContain('erişilemedi')
  })

  it('reports the Faturalama switch as stored, never a false "kapatıldı" when turning it on did not stick', () => {
    expect(invoiceCreationFeedback(true, true)).toEqual({ kind: 'success', message: 'Bu bağlantı için fatura oluşturma açıldı.' })
    expect(invoiceCreationFeedback(false, false)).toMatchObject({ kind: 'success', message: expect.stringContaining('kapatıldı') })
    const refused = invoiceCreationFeedback(true, false)
    expect(refused.kind).toBe('error')
    expect(refused.message).toContain('açılamadı')
    expect(refused.message).not.toContain('kapatıldı')
  })
})

describe('connection status label', () => {
  it('names a turned-off connection Pasif and an untested one Test Edilmedi on every screen', () => {
    expect(connectionStatusLabel('DISABLED')).toBe('Pasif')
    expect(connectionStatusLabel('draft')).toBe('Test Edilmedi')
    expect(connectionStatusLabel('ACTIVE')).toBeNull()
    expect(connectionStatusLabel(null)).toBeNull()
  })
})

describe('Pasife Al and the webhook', () => {
  it('says what happens to the Trendyol and Shopify webhook with the external writes on and off', () => {
    for (const platform of ['TRENDYOL', 'SHOPIFY']) {
      expect(disconnectDialogDescription(platform)).toContain('Dış yazma açıksa')
      expect(disconnectDialogDescription(platform)).toMatch(/kapalıysa .* kalır, gelen bildirimler işlenmez/u)
    }
    expect(disconnectDialogDescription('HEPSIBURADA')).toContain('kapatılmaz')
    expect(disconnectDialogDescription('N11')).not.toContain('webhook')
  })

  it('is a plain success without a note', () => {
    expect(connectionActiveFeedback({ status: 'DISABLED', webhookNotice: null }, 'Trendyol')).toMatchObject({ kind: 'success', title: 'Trendyol Pasife Alındı' })
    expect(connectionActiveFeedback({ status: 'ACTIVE' }, 'Trendyol')).toMatchObject({ kind: 'success', title: 'Trendyol Etkinleştirildi' })
  })

  // The title already says "… açılamadı." / "… kapatılamadı."; a first sentence with its reason in it stays.
  const withoutTheTitle = (note: string) => note.replace(/^[^.:;]+(?:açılamadı|kapatılamadı|alınamadı)\. (?=.)/u, '')

  // Every note the server writes (InstantNotificationTexts, ConnectionWebhookAsync), for both marketplaces and both switches.
  const notOpened = ['Trendyol', 'Shopify'].flatMap(platform => [
    `${platform} webhook'u yeniden açılmadı: bağlantıda dış yazma kapalı. Dış yazma açılınca panel saatte bir yeniden dener; siparişler bu sürede düzenli kontrolle gelir.`,
    `${platform} webhook'u yeniden açılmadı: sunucuda dış yazma kapalı. Dış yazma açılınca panel saatte bir yeniden dener; siparişler bu sürede düzenli kontrolle gelir.`,
    `${platform} webhook'u yeniden açılamadı. Neden: kota doldu. Webhook bölümünden Webhook'u Aç'a basın; panel saatte bir yeniden dener.`,
    `${platform}'da bu bildirim kaydı bulunamadı; bağlantıda dış yazma kapalı olduğu için panel yeniden açmıyor.`,
    `${platform}'da bu bildirim kaydı eksik ya da durdurulmuş; sunucuda dış yazma kapalı olduğu için panel yeniden açmıyor.`,
    "Webhook yeniden açılamadı. Webhook bölümünden Webhook'u Aç'a basın; panel saatte bir yeniden dener.",
    'Webhook yeniden açılamadı.'
  ].map(note => [platform, note]))
  it.each(notOpened)('%s active, webhook not open: %s', (platform, note) => {
    expect(connectionActiveFeedback({ status: 'ACTIVE', webhookNotice: note, webhookNoticeCode: 'WEBHOOK_NOT_OPENED' }, platform))
      .toEqual({ kind: 'warning', title: `${platform} Etkin, Webhook Açılmadı`, message: withoutTheTitle(note) })
  })

  const notClosed = [
    ['Trendyol', "Trendyol webhook'u pasife alınmadı: bağlantıda dış yazma kapalı. Bağlantı pasifken gelen bildirimler yine işlenmez."],
    ['Trendyol', "Trendyol webhook'u pasife alınamadı. Neden: kota doldu."],
    ['Shopify', "Shopify webhook'u kapatılmadı: sunucuda dış yazma kapalı. Bağlantı pasifken gelen bildirimler yine işlenmez."],
    ['Shopify', "Shopify webhook'u kapatılamadı. Neden: kota doldu."],
    ['Shopify', 'Webhook kapatılamadı.']
  ]
  it.each(notClosed)('%s passive, webhook not closed: %s', (platform, note) => {
    expect(connectionActiveFeedback({ status: 'DISABLED', webhookNotice: note, webhookNoticeCode: 'WEBHOOK_NOT_CLOSED' }, platform))
      .toEqual({ kind: 'warning', title: `${platform} Pasif, Webhook Kapatılmadı`, message: withoutTheTitle(note) })
  })

  it('shows the note of Hepsiburada, whose webhook is set by hand, as information', () => {
    const note = "Hepsiburada webhook'u elle tanımlandığı için kapatılmadı. Bağlantı pasifken gelen bildirimler işlenmez; bağlantı etkinleşince yeniden alınır."
    expect(connectionActiveFeedback({ status: 'DISABLED', webhookNotice: note, webhookNoticeCode: 'WEBHOOK_BY_HAND' }, 'Hepsiburada'))
      .toEqual({ kind: 'info', title: 'Hepsiburada Pasife Alındı', message: note })
  })
})
