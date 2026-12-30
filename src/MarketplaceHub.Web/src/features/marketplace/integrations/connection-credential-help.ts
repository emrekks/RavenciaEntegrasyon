import { Connection } from '../shared'

// The panel's integrator user at Hepsiburada, the same for every store; the server writes it (IntegratorIdentity.HepsiburadaUsername).
export const hepsiburadaIntegratorUsername = 'ravencia_dev'
/** What follows Bağlantıyı Oluştur, in its order: two programs that write to one store overwrite each other. */
export const connectionOrderHelp = 'Bağlantıyı oluşturduktan sonra sırasıyla: bağlantı testini yapın, siparişlerin gelmesini bekleyin, ürünleri çekin '
  + '(kendiliğinden başlamaz), sayıları pazaryerinin paneliyle karşılaştırın. Aynı mağazaya yazan eski bir program varsa onu kapatın, '
  + 'Dış Yazma’yı en son açın. Yeni bağlantıda dış yazma ve fatura oluşturma kapalı başlar.'
const integratorDelayHelp = ' Entegratörü yeni eklediyseniz yetkinin işlemesi 2 saat kadar sürebilir; 2 saat sonra yeniden deneyin.'
export function credentialLabel(item: Connection) { return item.platformCode === 'TRENDYOL_EFATURAM' && item.lastErrorCode === 'EFATURAM_CONFIGURATION_UNAVAILABLE' ? 'Yenileme gerekli' : item.hasCredential ? 'Şifreli kayıtlı' : 'Bekleniyor' }
function hepsiburadaCredentialHelp(item: Connection) {
  if (item.lastErrorCode === 'HEPSIBURADA_AUTHENTICATION_UNVERIFIED') return 'Bu ortamda HTTP Basic Auth etkin değil; dış istek gönderilmedi.'
  if (
    item.lastErrorCode === 'HEPSIBURADA_CREDENTIALS_REJECTED' || item.lastErrorCode === 'HEPSIBURADA_AUTHENTICATION_FAILED'
  ) return 'Hepsiburada HTTP 401 verdi: entegratör kullanıcı adı ve servis anahtarı eşleşmiyor veya canlı ortam için değil. Aynı aktif Entegratörlerim kaydındaki kullanıcı adı ile canlı servis anahtarını birlikte yeniden şifreli kaydedin.'
    + integratorDelayHelp
  if (item.lastErrorCode === 'HEPSIBURADA_ACCESS_FORBIDDEN') return 'Hepsiburada erişimi reddetti (403). Mağaza ID’sini ve entegratörün bu mağaza için API yetkisini kontrol edin.'
  return item.hasCredential
    ? 'Hepsiburada HTTP Basic Auth için entegratör kullanıcı adı ile aynı kaydın servis anahtarını kullanır. Mağaza ID’si ayrı kapsam bilgisidir; gizli değerler şifreli saklanır.'
    : 'Hepsiburada servis anahtarı bekleniyor.'
}
export function credentialHelp(item: Connection) {
  return item.platformCode === 'HEPSIBURADA'
    ? hepsiburadaCredentialHelp(item)
    : item.platformCode === 'PTTAVM'
    ? item.hasCredential
    ? 'API kullanıcı adı ve şifresi şifreli kaydedildi; değerler tekrar gösterilmez.'
    : 'PttAVM API kullanıcı adı ve şifresi bekleniyor. PttAVM satıcı panelinde Hesap Yönetimi → Entegrasyon Bilgileri ekranında yer alır.'
    : item.platformCode === 'PAZARAMA'
    ? item.hasCredential
    ? 'Client Id ve Client Secret şifreli kaydedildi; değerler tekrar gösterilmez.'
    : 'Pazarama API bilgileri bekleniyor. Pazarama satıcı panelinde Hesabım → Entegrasyon Bilgileri altından alınır.'
    : item.platformCode === 'N11'
    ? item.hasCredential
    ? 'App Key ve App Secret şifreli kaydedildi; değerler tekrar gösterilmez.'
    : 'N11 API anahtarı bekleniyor. N11 satıcı panelinde Hesabım → API Hesapları altından alınır.'
    : item.platformCode === 'TRENDYOL_EFATURAM'
    && item.lastErrorCode === 'EFATURAM_CONFIGURATION_UNAVAILABLE'
    ? 'E-Faturam hesap e-postası ve parolasıyla şifreli kaydı yenileyin.'
    : item.platformCode === 'SHOPIFY'
    ? item.hasCredential
    ? 'Uygulama bilgileri şifreli kaydedildi; değerler tekrar gösterilmez. Son 60 günden eski siparişler için read_all_orders izni gerekir.'
    : 'Shopify uygulama bilgileri bekleniyor.'
    : item.platformCode === 'TRENDYOL' && !item.hasCredential
    ? 'Trendyol API bilgileri bekleniyor. Mağaza ve Kimlik sekmesinde girilir; Trendyol satıcı panelinde Hesap Bilgilerim → Entegrasyon Bilgileri ekranında yer alır.'
    : item.hasCredential
    ? 'Şifreli kaydedildi; değerler tekrar gösterilmez.'
    : 'API bilgileri bekleniyor.'
}
/** The store is connected in another workspace of the panel (StoreClaims); which one is not told. */
const usedElsewhereHelp = 'Bu mağaza bu panelde başka bir çalışma alanına bağlı. Bir mağaza aynı anda tek çalışma alanında kullanılabilir. '
  + 'Mağaza sizinse öteki çalışma alanındaki bağlantısı silinince yeniden test edin.'
function shopifyTestHelp(item: Connection) {
  if (item.lastErrorCode === 'SHOPIFY_REQUIRED_READ_SCOPE') return 'Shopify uygulamasında read_products, read_inventory, read_orders ve read_locations okuma izinleri açık olmalı. Fiyat/stok dış yazması için write_products ve write_inventory gerekir.'
    + ' Son 60 günden eski siparişler için ayrıca read_all_orders erişimi gerekir. İzinleri açıp uygulamayı mağazada onayladıktan sonra Bağlantıyı Test Et’e basın; bağlantı uygulama tokenıyla açıldıysa önce yeni tokenı kaydedin.'
  if (item.lastErrorCode === 'SHOPIFY_SHOP_NOT_PERMITTED') return 'Shopify bu uygulamaya mağaza için izin vermedi. Uygulama ile mağaza aynı Shopify organizasyonunda olmalı ve uygulama mağazaya yüklenmiş olmalı.'
  if (item.lastErrorCode === 'SHOPIFY_APP_NOT_FOUND') return 'Shopify bu Client ID ile bir uygulama bulamadı. Dev Dashboard’daki uygulamanın Settings ekranından Client ID ve Client Secret değerlerini yeniden kopyalayıp kaydedin.'
  return item.lastErrorCode === 'SHOPIFY_REQUIRED_READ_CAPABILITY'
    ? 'Ürün veya sipariş okuması doğrulanamadı; Shopify izin eksikliği bildirmedi. Biraz sonra Bağlantıyı Test Et’e basın.'
    : item.lastErrorCode ? `Shopify doğrulaması başarısız: ${item.lastErrorCode}` : 'Mağaza, izinler, para birimi ve depolar son testte kontrol edilir.'
}
export function connectionTestHelp(item: Connection) {
  if (item.lastErrorCode === 'CONNECTION_USED_ELSEWHERE') return usedElsewhereHelp
  if (
    item.platformCode === 'HEPSIBURADA' && (item.lastErrorCode === 'HEPSIBURADA_CREDENTIALS_REJECTED' || item.lastErrorCode === 'HEPSIBURADA_AUTHENTICATION_FAILED')
  ) return 'Hepsiburada HTTP 401 verdi. Satıcı Paneli’nde Bilgilerim → Entegrasyon → Entegratör Bilgileri bölümündeki aynı aktif kaydın kullanıcı adı ve canlı servis anahtarını kullanın; servis anahtarını yenilediyseniz burada tekrar şifreli kaydedin.'
    + integratorDelayHelp
  if (item.platformCode === 'HEPSIBURADA' && item.lastErrorCode === 'HEPSIBURADA_ACCESS_FORBIDDEN') return 'Hepsiburada HTTP 403 verdi. Mağaza ID’sini ve entegratörün bu mağazaya/API uçlarına erişim yetkisini kontrol edin.'
  if (item.platformCode === 'HEPSIBURADA' && item.lastErrorCode === 'HEPSIBURADA_AUTHENTICATION_UNVERIFIED') return 'Kimlik doğrulama yapılandırması etkin olmadığı için istek gönderilmedi.'
  if (item.platformCode === 'HEPSIBURADA') return item.lastErrorCode ?? 'Bağlantı testi en fazla bir sipariş kaydı okur; pazaryerine yazma yapmaz.'
  if (item.platformCode === 'N11' && item.lastErrorCode === 'N11_CREDENTIALS_REJECTED') return 'N11 anahtarı reddetti. Satıcı panelinde Hesabım → API Hesapları ekranındaki güncel App Key ve App Secret’ı kaydedip yeniden test edin.'
  if (item.platformCode === 'N11' && item.lastErrorCode === 'N11_CREDENTIAL_FORMAT_INVALID') return 'Kayıtlı App Key veya App Secret içinde geçersiz karakter var. Değerleri N11 satıcı panelinden yeniden kopyalayıp kaydedin.'
  if (
    item.platformCode === 'N11' && item.lastErrorCode === 'N11_REST_ACCESS_DENIED'
  ) return 'Anahtarlar doğru ama bu API hesabında N11’in yeni (REST) servisleri kapalı. sellerintegration@n11.com adresine yazıp REST API erişiminin açılmasını isteyin.'
  if (item.platformCode === 'N11' && item.lastErrorCode === 'N11_STORE_MISMATCH') return 'Bu API anahtarı başka bir N11 mağazasına ait. Mağaza adını N11’deki gibi yazın ya da doğru mağazanın anahtarını girin.'
  if (item.platformCode === 'N11') return item.lastErrorCode ?? 'Bağlantı testi ürün ve sipariş listesinden en fazla birer kayıt okur; N11’e yazma yapmaz.'
  if (
    item.platformCode === 'PAZARAMA' && item.lastErrorCode === 'PAZARAMA_CREDENTIALS_REJECTED'
  ) return 'Pazarama Client Id ve Client Secret çiftini kabul etmedi. Satıcı panelinde Hesabım → Entegrasyon Bilgileri’ndeki güncel değerleri kaydedip yeniden test edin; orada yeni anahtar üretildiyse eskisi geçersiz olur.'
  if (item.platformCode === 'PAZARAMA' && item.lastErrorCode === 'PAZARAMA_CREDENTIAL_FORMAT_INVALID') return 'Kayıtlı Client Id veya Client Secret değerinde geçersiz karakter var. Değerleri Pazarama satıcı panelinden yeniden kopyalayıp kaydedin.'
  if (item.platformCode === 'PAZARAMA' && item.lastErrorCode === 'PAZARAMA_SCOPE_DENIED') return 'Pazarama bu API hesabına entegrasyon yetkisi vermiyor. Pazarama destekle API erişimini açtırın.'
  if (
    item.platformCode === 'PAZARAMA' && item.lastErrorCode === 'PAZARAMA_GATEWAY_BLOCKED'
  ) return 'Pazarama’nın güvenlik geçidi istekleri engelliyor (API yerine HTML sayfa dönüyor); kimlik bilgileri geçerli. Okumalar 15 dakikada bir yeniden denenir. Sürerse Pazarama destekten sunucu adresinin izinli listeye alınmasını isteyin.'
  if (
    item.platformCode === 'PAZARAMA' && item.lastErrorCode === 'PAZARAMA_ACCESS_DENIED'
  ) return 'Pazarama bu hesabın API erişimini reddetti (403); Client Id ve Client Secret geçerli, token veriliyor. Erişimi Pazarama destek açar. Okumalar 15 dakikada bir yeniden denenir.'
  if (item.platformCode === 'PAZARAMA') return item.lastErrorCode ?? 'Bağlantı testi ürün, sipariş ve marka listesinden en fazla birer kayıt okur; Pazarama’ya yazma yapmaz.'
  if (
    item.platformCode === 'PTTAVM' && item.lastErrorCode === 'PTTAVM_CREDENTIALS_REJECTED'
  ) return 'PttAVM API kullanıcı adı ve şifresini kabul etmedi. Satıcı panelinde Hesap Yönetimi → Entegrasyon Bilgileri ekranındaki API Kullanıcı Adı ve API Şifresi’ni olduğu gibi kopyalayıp kaydedin, ardından yeniden test edin; şifre değiştirildiyse eskisi geçersiz olur.'
  if (item.platformCode === 'PTTAVM' && item.lastErrorCode === 'PTTAVM_STORE_MISMATCH') return 'Bu API kullanıcısı başka bir PttAVM mağazasına ait. Entegrasyon Bilgileri ekranındaki Mağaza ID’yi girin ya da o mağazanın API kullanıcısını kullanın.'
  if (item.platformCode === 'PTTAVM' && item.lastErrorCode === 'PTTAVM_STORE_ID_INVALID') return 'Mağaza ID yalnız rakamlardan oluşmalıdır. Değeri Entegrasyon Bilgileri ekranından kopyalayın.'
  if (item.platformCode === 'PTTAVM' && item.lastErrorCode === 'PTTAVM_GATEWAY_BLOCKED') return 'PttAVM’nin güvenlik geçidi istekleri engelliyor (servis yerine HTML sayfa dönüyor). Geçici olabilir; okumalar 15 dakika sonra yeniden denenir.'
  if (item.platformCode === 'PTTAVM' && item.lastErrorCode === 'PTTAVM_REQUIRED_READ_CAPABILITY') return 'Kimlik bilgileri kabul edildi ama ürün veya sipariş okuması doğrulanamadı; bağlantı etkinleştirilemez. Ayrıntı yetenek listesinde.'
  if (item.platformCode === 'PTTAVM') return item.lastErrorCode ?? 'Bağlantı testi mağaza bilgisini, ana kategori listesini, son iki günün siparişlerini ve stok listesinin ilk sayfasını okur; PttAVM’ye yazma yapmaz.'
  if (
    item.platformCode === 'TRENDYOL_EFATURAM' && item.lastErrorCode === 'EFATURAM_ACCESS_TOKEN_REJECTED'
  ) return 'Giriş başarılı; sağlayıcı sign-in yanıtındaki taze JWT tokenını korumalı fatura API’sinde geçersiz veya süresi dolmuş olarak reddetti.'
  if (item.platformCode === 'SHOPIFY') return shopifyTestHelp(item)
  return item.lastErrorCode ?? 'Hata kaydı yok'
}
