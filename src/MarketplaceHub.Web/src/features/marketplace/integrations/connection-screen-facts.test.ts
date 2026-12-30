import { describe, expect, it } from 'vitest'
import { platformDisplayOrder } from '../../../shared/platform-names'
import { connectionScreenFacts } from './connection-screen-facts'

// The connection screens' branches as they stood before 14 Dec 2026 (IntegrationPages.tsx), copied unchanged: every fact of
// connectionScreenFacts must answer what its branch answered, for the seven codes and padded, lower-case, empty and unknown ones.
const oldScreenBranches = (code: string) => {
  const efaturam = code === 'TRENDYOL_EFATURAM'
  const shopify = code === 'SHOPIFY'
  return {
    cardStoreLabel: efaturam ? 'Bağlantı Adı' : shopify ? 'Shopify Mağazası' : code === 'HEPSIBURADA' ? 'Hepsiburada Mağaza ID' : code === 'N11' || code === 'PAZARAMA' ? 'Mağaza Adı'
      : code === 'PTTAVM' ? 'Mağaza ID' : 'Mağaza Kimliği (Seller ID)',
    storeFactLabel: efaturam ? 'Kapsam' : code === 'N11' || code === 'PAZARAMA' ? 'Mağaza Adı' : 'Mağaza Kimliği',
    createNameLabel: code === 'HEPSIBURADA' ? 'Mağaza Adı' : 'Bağlantı Adı',
    settingsNameLabel: code === 'HEPSIBURADA' ? 'Mağaza Adı' : 'Kayıt Adı',
    createNamePlaceholder: code === 'TRENDYOL' ? 'Örn. Trendyol Canlı' : code === 'HEPSIBURADA' ? 'Hepsiburada mağaza adı' : undefined,
    productionOnly: code === 'SHOPIFY' || code === 'N11' || code === 'PAZARAMA' || code === 'PTTAVM',
    createStoreLabel: code === 'TRENDYOL' ? 'Mağaza Kimliği' : code === 'SHOPIFY' ? 'Shopify Mağaza Adresi' : code === 'HEPSIBURADA' ? 'Hepsiburada Mağaza ID' : code === 'N11' ? 'N11 Mağaza Adı'
      : code === 'PAZARAMA' ? 'Pazarama Mağaza Adı' : code === 'PTTAVM' ? 'Mağaza ID' : 'Yerel Bağlantı Kapsamı',
    createStoreHelp: code === 'PAZARAMA' ? 'Panelde bağlantıyı ayırt etmek için kullanılır; Pazarama API’si mağaza adını doğrulamaz.'
      : code === 'PTTAVM' ? 'PttAVM satıcı paneli › Hesap Yönetimi › Entegrasyon Bilgileri ekranındaki Mağaza ID. Yalnız rakam; PttAVM’nin test ortamı yok, bağlantı canlı mağazaya kurulur.'
      : code === 'N11' ? 'N11’de görünen mağaza adını yazın. Bağlantı testi API anahtarının bu mağazaya ait olduğunu kontrol eder.' : code === 'SHOPIFY' ? 'Mağaza kısa adı veya tam myshopify.com adresi kullanılabilir.'
      : code === 'HEPSIBURADA' ? 'Hepsiburada Entegratör Bilgileri ekranındaki mağaza ID’yi girin. SIT ve canlı bağlantılar için ayrı kayıt oluşturun.'
      : code === 'TRENDYOL' ? 'Trendyol satıcı panelinde Hesap Bilgilerim → Entegrasyon Bilgileri ekranındaki Satıcı ID. API Key ve API Secret aynı ekrandadır; onları sonraki adımda girersiniz.' : undefined,
    createStoreDescribedBy: ['TRENDYOL', 'PAZARAMA', 'PTTAVM', 'N11', 'SHOPIFY', 'HEPSIBURADA'].includes(code) ? 'im-help-store' : undefined,
    createStorePlaceholder: code === 'TRENDYOL' ? 'Mağaza ID' : code === 'SHOPIFY' ? 'magazaniz.myshopify.com' : code === 'HEPSIBURADA' ? 'Mağaza ID' : code === 'N11' ? 'N11’deki mağaza adınız'
      : code === 'PAZARAMA' ? 'Pazarama’daki mağaza adınız' : code === 'PTTAVM' ? 'Örn. 123456' : 'Firma Adı - Mağaza Adı',
    createStoreNumeric: code === 'PTTAVM' || code === 'TRENDYOL',
    settingsStoreLabel: code === 'TRENDYOL_EFATURAM' ? 'VKN / TCKN' : code === 'SHOPIFY' ? 'Shopify Mağaza Adresi' : code === 'HEPSIBURADA' ? 'Hepsiburada Mağaza ID' : code === 'N11' ? 'N11 Mağaza Adı'
      : code === 'PAZARAMA' ? 'Pazarama Mağaza Adı' : code === 'PTTAVM' ? 'PttAVM Mağaza ID' : 'Mağaza Kimliği (Seller ID)',
    credentialTitle: code === 'SHOPIFY' ? 'Shopify Uygulama Yetkisi' : code === 'HEPSIBURADA' ? 'Hepsiburada Servis Kimlik Bilgileri' : code === 'TRENDYOL_EFATURAM' ? 'Hesap Bilgileri' : 'API Bilgileri',
    apiKeyLabel: code === 'N11' ? 'N11 API Anahtarı (App Key)' : code === 'PAZARAMA' ? 'Pazarama Client ID' : code === 'PTTAVM' ? 'PttAVM API Kullanıcı Adı' : 'API Key',
    apiSecretLabel: code === 'N11' ? 'N11 API Şifresi (App Secret)' : code === 'PAZARAMA' ? 'Pazarama Client Secret' : code === 'PTTAVM' ? 'PttAVM API Şifresi' : 'API Secret',
    instantNotifications: code === 'TRENDYOL' || code === 'HEPSIBURADA' || code === 'SHOPIFY',
    connectionTools: code === 'N11' || code === 'PAZARAMA' || code === 'PTTAVM',
    financeFlowDescription: code === 'HEPSIBURADA' ? 'Hepsiburada’dan komisyon, kargo ve hizmet bedeli hareketleri günde birkaç kez okunur; Hepsiburada’ya hiçbir şey yazılmaz.'
      : code === 'N11' ? 'N11’den komisyon ve kesinti hareketleri günde birkaç kez okunur; N11’e hiçbir şey yazılmaz.'
      : code === 'PAZARAMA' ? 'Pazarama’dan son siparişlerin komisyon ve kesinti hareketleri günde birkaç kez okunur; Pazarama’ya hiçbir şey yazılmaz.'
      : 'Trendyol’dan komisyon, kargo, hizmet bedeli ve stopaj kayıtları günde birkaç kez okunur; Trendyol’a hiçbir şey yazılmaz.',
    // The flow descriptions that differed from the shared text (the shared one is marked with null).
    flowDescriptions: {
      ORDERS: code === 'SHOPIFY' ? 'Shopify siparişlerini ve ödeme, gönderim, iptal, iade durumlarını panele alır. İlk tarama son 3 ayı kapsar; tüm sipariş geçmişi izni yoksa Shopify son 60 günle sınırlar.'
        : code === 'HEPSIBURADA' ? 'Hepsiburada siparişlerini ve paket bilgilerini panele alır; Hepsiburada’ya hiçbir şey yazmaz.' : null,
      ORDER_RECOVERY: code === 'SHOPIFY' ? 'Shopify’ın erişime açtığı tüm sipariş geçmişini yeniden okur. Varsayılan erişim son 60 günle sınırlıdır; daha eskisi için tüm sipariş geçmişi izni gerekir.'
        : code === 'HEPSIBURADA' ? 'Normal taramada kaçırılan Hepsiburada siparişlerini ve paketlerini tamamlar. Kayıtlar 10’arlı sayfalarla ve en fazla 24 saatlik tarih aralıklarıyla okunur.' : null,
      ORDER_LIFECYCLE: code === 'SHOPIFY' ? 'Açık Shopify siparişlerinin ödeme, paket, kargo ve teslimat durumlarını izler; değişiklikleri panelde günceller.'
        : code === 'HEPSIBURADA' ? 'Açık Hepsiburada siparişlerinin paket ve taşıma durumlarını yeniler; her turda en fazla 25 sipariş kontrol edilir.' : null,
      ORDER_RECONCILE_DAILY: code === 'SHOPIFY' ? 'Shopify siparişlerini üç günde bir karşılaştırır; uzun süre fark kalan kayıtları yeniden kontrol eder.' : null,
      ORDER_INVOICE_RECONCILIATION: code === 'HEPSIBURADA' ? 'Hepsiburada’daki fatura bilgisini okuyarak paneldeki fatura durumunu güncel tutar.' : null,
      RETURNS: code === 'HEPSIBURADA' ? 'Hepsiburada’daki yeni ve güncellenen iade taleplerini panele alır; Hepsiburada’ya hiçbir şey yazmaz.' : null,
      RETURN_WRITE: code === 'SHOPIFY' ? 'İade kararlarını Shopify’a gönderir; yanıt gelince paneldeki iade durumu güncellenir.' : null
    }
  }
}

describe('connection screen facts', () => {
  it.each(['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY', 'TRENDYOL_EFATURAM', 'ETSY', '', 'trendyol', 'shopify', ' N11', 'PTTAVM '])('%s answers what the old branches answered', code => {
    const facts = connectionScreenFacts(code)
    const old = oldScreenBranches(code)
    expect({
      cardStoreLabel: facts.cardStoreLabel, storeFactLabel: facts.storeFactLabel,
      createNameLabel: facts.namedByStore ? 'Mağaza Adı' : 'Bağlantı Adı', settingsNameLabel: facts.namedByStore ? 'Mağaza Adı' : 'Kayıt Adı',
      createNamePlaceholder: facts.createNamePlaceholder, productionOnly: facts.productionOnly, createStoreLabel: facts.createStoreLabel,
      createStoreHelp: facts.createStoreHelp, createStoreDescribedBy: facts.createStoreHelp ? 'im-help-store' : undefined,
      createStorePlaceholder: facts.createStorePlaceholder, createStoreNumeric: facts.createStoreNumeric, settingsStoreLabel: facts.settingsStoreLabel,
      credentialTitle: facts.credentialTitle, apiKeyLabel: facts.apiKeyLabel, apiSecretLabel: facts.apiSecretLabel,
      instantNotifications: facts.instantNotifications, connectionTools: facts.connectionTools, financeFlowDescription: facts.financeFlowDescription,
      flowDescriptions: Object.fromEntries(Object.keys(old.flowDescriptions).map(key => [key, facts.flowDescriptions[key] ?? null]))
    }).toEqual(old)
    // No flow text beyond the ones that differed before.
    expect(Object.keys(facts.flowDescriptions).every(key => key in old.flowDescriptions)).toBe(true)
  })

  it('names the instant notification and tools platforms as before, and a missing code is an unknown one', () => {
    expect(platformDisplayOrder.filter(code => connectionScreenFacts(code).instantNotifications)).toEqual(['TRENDYOL', 'HEPSIBURADA', 'SHOPIFY'])
    expect(platformDisplayOrder.filter(code => connectionScreenFacts(code).connectionTools)).toEqual(['N11', 'PAZARAMA', 'PTTAVM'])
    // Every marketplace store takes the shop's own cost figures; the shop's own store has its own form.
    expect(platformDisplayOrder.filter(code => connectionScreenFacts(code).costFigures)).toEqual(platformDisplayOrder.filter(code => !connectionScreenFacts(code).orderCosts))
    expect(connectionScreenFacts(undefined)).toBe(connectionScreenFacts('ETSY'))
    expect(connectionScreenFacts(null)).toBe(connectionScreenFacts('ETSY'))
    expect(connectionScreenFacts('toString').cardStoreLabel).toBe('Mağaza Kimliği (Seller ID)')
  })
})
