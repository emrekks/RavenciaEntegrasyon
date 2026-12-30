// Per-platform labels and texts of the Entegrasyonlar screens, as data keyed by the stored code (no branch on a code: the
// platform-branch ratchet counts none here). Kept beside the screens, not in shared/platform-names.ts, so the shared chunk
// every page loads does not carry them.
import type { MarketplaceCode, TRENDYOL_EFATURAM_CODE } from '../../../shared/platform-names'

/** How a marketplace takes its service fee, whether it writes the commission rate on the order, and whether its cargo is learned from its invoices. */
export type CostFigureFacts = { serviceFee: 'amount' | 'share'; commissionOnOrder: boolean; cargoFromInvoices?: true }

/**
 * What the connection screens (Entegrasyonlar) show per platform: labels, help texts and which read-only parts appear. Nothing
 * here decides a write; each value is what the screen's own branch on the code answered (14 Dec 2026, connection-screen-facts.test.ts).
 */
export interface ConnectionScreenFacts {
  /** The label over the stored store value on a connection card. */
  cardStoreLabel: string
  /** The label of the store fact in the connection's summary row. */
  storeFactLabel: string
  /** The connection's name is the marketplace store's name, so its name field reads "Mağaza Adı". */
  namedByStore: boolean
  /** The new-connection form: the name's placeholder, the store field, and whether the connection is always production. */
  createNamePlaceholder?: string
  createStoreLabel: string
  createStoreHelp?: string
  createStorePlaceholder: string
  createStoreNumeric: boolean
  productionOnly: boolean
  /** The connection settings: the store field's label, the credential card's title and the generic key and secret labels. */
  settingsStoreLabel: string
  credentialTitle: string
  /** Where the seller finds the keys, ending with a space; said in the credential card of a marketplace whose creation form takes none. */
  credentialSource?: string
  apiKeyLabel: string
  apiSecretLabel: string
  /** The marketplace sends instant notifications, so the connection shows their state. */
  instantNotifications: boolean
  /** The connection has a Tools tab of its own (n11, Pazarama, PTT AVM). */
  connectionTools: boolean
  /** An own store: no marketplace bills its orders, so the shop enters what one costs (Sipariş Masrafları). */
  orderCosts?: true
  /** A marketplace store: the shop may put its own commission, cargo and service fee in place of the panel's estimates (Masraf Sayıları). */
  costFigures?: CostFigureFacts
  /**
   * The nightly stock and price check sends a product whole, with every variant (PTT AVM), so a variant missing from the marketplace's
   * list is only reported; elsewhere it is left out of the send. Shopify too leaves it out: its check sends variant by variant.
   */
  stockCheckSendsWholeProduct: boolean
  /** What the finance flow of the marketplace reads. */
  financeFlowDescription: string
  /** Flow descriptions that differ from the shared ones, by resource type. */
  flowDescriptions: Readonly<Record<string, string>>
}

const otherScreenFacts: ConnectionScreenFacts = {
  cardStoreLabel: 'Mağaza Kimliği (Seller ID)', storeFactLabel: 'Mağaza Kimliği', namedByStore: false, createStoreLabel: 'Yerel Bağlantı Kapsamı',
  createStorePlaceholder: 'Firma Adı - Mağaza Adı', createStoreNumeric: false, productionOnly: false, settingsStoreLabel: 'Mağaza Kimliği (Seller ID)',
  credentialTitle: 'API Bilgileri', apiKeyLabel: 'API Key', apiSecretLabel: 'API Secret', instantNotifications: false, connectionTools: false, stockCheckSendsWholeProduct: false,
  financeFlowDescription: 'Trendyol’dan komisyon, kargo, hizmet bedeli ve stopaj kayıtları günde birkaç kez okunur; Trendyol’a hiçbir şey yazılmaz.',
  flowDescriptions: {}
}

const connectionScreenTable: Record<MarketplaceCode | typeof TRENDYOL_EFATURAM_CODE, ConnectionScreenFacts> = {
  TRENDYOL: {
    ...otherScreenFacts, createNamePlaceholder: 'Örn. Trendyol Canlı', createStoreLabel: 'Mağaza Kimliği', createStorePlaceholder: 'Mağaza ID', createStoreNumeric: true, instantNotifications: true,
    createStoreHelp: 'Trendyol satıcı panelinde Hesap Bilgilerim → Entegrasyon Bilgileri ekranındaki Satıcı ID. API Key ve API Secret aynı ekrandadır; onları sonraki adımda girersiniz.',
    credentialSource: 'Trendyol satıcı panelinde Hesap Bilgilerim → Entegrasyon Bilgileri ekranından kopyalayın; bu ekranı yalnız ana kullanıcı görür. ',
    costFigures: { serviceFee: 'amount', commissionOnOrder: true, cargoFromInvoices: true }
  },
  HEPSIBURADA: {
    ...otherScreenFacts, cardStoreLabel: 'Hepsiburada Mağaza ID', namedByStore: true, createNamePlaceholder: 'Hepsiburada mağaza adı',
    createStoreLabel: 'Hepsiburada Mağaza ID', createStorePlaceholder: 'Mağaza ID',
    createStoreHelp: 'Hepsiburada Entegratör Bilgileri ekranındaki mağaza ID’yi girin. SIT ve canlı bağlantılar için ayrı kayıt oluşturun.',
    settingsStoreLabel: 'Hepsiburada Mağaza ID', credentialTitle: 'Hepsiburada Servis Kimlik Bilgileri', instantNotifications: true, costFigures: { serviceFee: 'amount', commissionOnOrder: true },
    financeFlowDescription: 'Hepsiburada’dan komisyon, kargo ve hizmet bedeli hareketleri günde birkaç kez okunur; Hepsiburada’ya hiçbir şey yazılmaz.',
    flowDescriptions: {
      ORDERS: 'Hepsiburada siparişlerini ve paket bilgilerini panele alır; Hepsiburada’ya hiçbir şey yazmaz.',
      ORDER_RECOVERY: 'Normal taramada kaçırılan Hepsiburada siparişlerini ve paketlerini tamamlar. Kayıtlar 10’arlı sayfalarla ve en fazla 24 saatlik tarih aralıklarıyla okunur.',
      ORDER_LIFECYCLE: 'Açık Hepsiburada siparişlerinin paket ve taşıma durumlarını yeniler; her turda en fazla 25 sipariş kontrol edilir.',
      ORDER_INVOICE_RECONCILIATION: 'Hepsiburada’daki fatura bilgisini okuyarak paneldeki fatura durumunu güncel tutar.',
      RETURNS: 'Hepsiburada’daki yeni ve güncellenen iade taleplerini panele alır; Hepsiburada’ya hiçbir şey yazmaz.'
    }
  },
  N11: {
    ...otherScreenFacts, cardStoreLabel: 'Mağaza Adı', storeFactLabel: 'Mağaza Adı', createStoreLabel: 'N11 Mağaza Adı', createStorePlaceholder: 'N11’deki mağaza adınız',
    createStoreHelp: 'N11’de görünen mağaza adını yazın. Bağlantı testi API anahtarının bu mağazaya ait olduğunu kontrol eder.', productionOnly: true,
    settingsStoreLabel: 'N11 Mağaza Adı', apiKeyLabel: 'N11 API Anahtarı (App Key)', apiSecretLabel: 'N11 API Şifresi (App Secret)', connectionTools: true, costFigures: { serviceFee: 'share', commissionOnOrder: true },
    financeFlowDescription: 'N11’den komisyon ve kesinti hareketleri günde birkaç kez okunur; N11’e hiçbir şey yazılmaz.'
  },
  PAZARAMA: {
    ...otherScreenFacts, cardStoreLabel: 'Mağaza Adı', storeFactLabel: 'Mağaza Adı', createStoreLabel: 'Pazarama Mağaza Adı',
    createStorePlaceholder: 'Pazarama’daki mağaza adınız', createStoreHelp: 'Panelde bağlantıyı ayırt etmek için kullanılır; Pazarama API’si mağaza adını doğrulamaz.',
    productionOnly: true, settingsStoreLabel: 'Pazarama Mağaza Adı', apiKeyLabel: 'Pazarama Client ID', apiSecretLabel: 'Pazarama Client Secret', connectionTools: true, costFigures: { serviceFee: 'amount', commissionOnOrder: false },
    financeFlowDescription: 'Pazarama’dan son siparişlerin komisyon ve kesinti hareketleri günde birkaç kez okunur; Pazarama’ya hiçbir şey yazılmaz.'
  },
  PTTAVM: {
    ...otherScreenFacts, cardStoreLabel: 'Mağaza ID', createStoreLabel: 'Mağaza ID', createStorePlaceholder: 'Örn. 123456', createStoreNumeric: true,
    createStoreHelp: 'PttAVM satıcı paneli › Hesap Yönetimi › Entegrasyon Bilgileri ekranındaki Mağaza ID. Yalnız rakam; PttAVM’nin test ortamı yok, bağlantı canlı mağazaya kurulur.',
    productionOnly: true, settingsStoreLabel: 'PttAVM Mağaza ID', apiKeyLabel: 'PttAVM API Kullanıcı Adı', apiSecretLabel: 'PttAVM API Şifresi', connectionTools: true,
    costFigures: { serviceFee: 'share', commissionOnOrder: true }, stockCheckSendsWholeProduct: true
  },
  SHOPIFY: {
    ...otherScreenFacts, cardStoreLabel: 'Shopify Mağazası', createStoreLabel: 'Shopify Mağaza Adresi', createStorePlaceholder: 'magazaniz.myshopify.com',
    createStoreHelp: 'Mağaza kısa adı veya tam myshopify.com adresi kullanılabilir.', productionOnly: true, settingsStoreLabel: 'Shopify Mağaza Adresi',
    credentialTitle: 'Shopify Uygulama Yetkisi', instantNotifications: true, orderCosts: true,
    flowDescriptions: {
      ORDERS: 'Shopify siparişlerini ve ödeme, gönderim, iptal, iade durumlarını panele alır. İlk tarama son 3 ayı kapsar; tüm sipariş geçmişi izni yoksa Shopify son 60 günle sınırlar.',
      ORDER_RECOVERY: 'Shopify’ın erişime açtığı tüm sipariş geçmişini yeniden okur. Varsayılan erişim son 60 günle sınırlıdır; daha eskisi için tüm sipariş geçmişi izni gerekir.',
      ORDER_LIFECYCLE: 'Açık Shopify siparişlerinin ödeme, paket, kargo ve teslimat durumlarını izler; değişiklikleri panelde günceller.',
      ORDER_RECONCILE_DAILY: 'Shopify siparişlerini üç günde bir karşılaştırır; uzun süre fark kalan kayıtları yeniden kontrol eder.',
      RETURN_WRITE: 'İade kararlarını Shopify’a gönderir; yanıt gelince paneldeki iade durumu güncellenir.'
    }
  },
  TRENDYOL_EFATURAM: { ...otherScreenFacts, cardStoreLabel: 'Bağlantı Adı', storeFactLabel: 'Kapsam', settingsStoreLabel: 'VKN / TCKN', credentialTitle: 'Hesap Bilgileri' }
}

/** The connection screen facts of an exact stored code (no trimming, no case folding); any other code gets what the screens' else branches showed. */
export function connectionScreenFacts(code: string | null | undefined): ConnectionScreenFacts {
  return code != null && Object.hasOwn(connectionScreenTable, code) ? connectionScreenTable[code as keyof typeof connectionScreenTable] : otherScreenFacts
}
