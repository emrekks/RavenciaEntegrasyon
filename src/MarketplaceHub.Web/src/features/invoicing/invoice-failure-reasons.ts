// Readable Turkish text for the invoice error codes the workspace shows on a failed or blocked invoice. The panel's one
// reasons table: the server's bell notices copy their entries word for word (InvoiceProblemNoticePolicy.Reasons, kept equal
// by InvoiceProblemNoticeTests.ServerReasonsMatchTheWebTable).
export function invoiceFailureReason(code: string | null) {
  const labels: Record<string, string> = {
    EFATURAM_FISCAL_PAYLOAD_INVALID: 'Fatura bilgileri sağlayıcının istediği biçimde değil.',
    EFATURAM_REQUEST_REJECTED: 'E-Faturam isteği reddetti.',
    EFATURAM_APPLICATION_NOT_ACTIVE: 'E-Faturam fatura uygulaması bu hesap için aktif değil.',
    EFATURAM_INSUFFICIENT_CREDIT: 'E-Faturam isteği kontör bakiyesi yetersiz diyerek reddetti.',
    INVOICE_EARLIER_ATTEMPT_DATE_REVIEW: 'Önceki gönderimin sonucu kesinleşmedi; fatura o günün tarihiyle E-Faturam’da kesilmiş olabilir. Fatura bugünün tarihiyle yeniden gönderilmedi; E-Faturam portalında kontrol edin.',
    INVOICE_REJECTED_WATCH_UNREADABLE: 'Yerine yenisi kesilen, E-Faturam’ın reddettiği faturanın günlük durum okuması üç gündür yapılamadı; E-Faturam bu faturayı geçerli göstermeye başlarsa panel bunu göremeyebilir. E-Faturam portalında kontrol edin.',
    MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS: 'E-Faturam faturayı geçerli gösteriyor ama siparişte manuel fatura belgesi ya da yüklendi işareti var; fatura pazaryerine gönderilmedi. İki belgeyi karşılaştırın.',
    INVOICE_EARLIER_CREDIT_REFUSAL_DATE_REVIEW: 'Önceki gönderimi E-Faturam kontör yetersiz diyerek reddetti; belgeler faturanın hiç oluşmadığını söylemiyor. Fatura bugünün tarihiyle yeniden gönderilmedi; E-Faturam portalında kontrol edin.',
    INVOICE_ISSUE_DATE_UNVERIFIED: 'Fatura E-Faturam’da bulundu ama başka bir günde yapılmış önceki bir gönderimle kesilmiş olabilir; fatura tarihi doğrulanamadığı için pazaryerine gönderilmedi; pazaryerine fatura yükleme süresi işlemeye devam ediyor.',
    REMOTE_REJECTED_NOW_ACCEPTED: 'E-Faturam daha önce reddettiği bu faturayı şimdi geçerli gösteriyor; sipariş için iki geçerli fatura olabilir. E-Faturam portalında kontrol edin.',
    INVOICE_DELIVERY_PACKAGE_SNAPSHOT_INVALID: 'E-Arşiv için kayıtlı kargo firması veya gönderim tarihi okunamadı; fatura gönderilmedi.',
    EFATURAM_AUTHENTICATION_FAILED: 'E-Faturam kimlik doğrulamasını kabul etmedi.',
    EFATURAM_ACCESS_TOKEN_REJECTED: 'E-Faturam erişim anahtarını reddetti.',
    EFATURAM_INVOICE_CREATE_PRIVILEGE_MISSING: 'Bu hesapta fatura oluşturma yetkisi bulunmuyor.',
    EFATURAM_CARRIER_CATALOG_MISS: 'Kargo firmasının fatura bilgisi sağlayıcıya tanımlı değil.',
    HEPSIBURADA_INVOICE_DELIVERY_REPEATED_500: 'Fatura oluşturuldu; Hepsiburada belge iletiminde tekrarlanan sunucu hatası verdi.',
    INVOICE_DELIVERY_RECOVERY_EXHAUSTED: 'Fatura kesildi; pazaryerine iletimi otomatik denemelerle doğrulanamadı ve denemeler durdu.',
    INVOICE_DELIVERY_ENVIRONMENT_MISMATCH: 'Fatura sağlayıcısı ve pazaryeri farklı ortamlarda. Platform iletimi engellendi.',
    REMOTE_STATUS_MAPPING_REQUIRED: 'E-Faturam panelin tanımadığı bir durum bildirdi; faturanın sonucu bilinmiyor. E-Faturam portalında kontrol edin.',
    REMOTE_INVOICE_REJECTED: 'Pazaryeri faturayı reddetti.',
    REMOTE_STATUS_105: 'E-Faturam durumu 105 (Reddedildi): alıcı ticari faturaya ret yanıtı verdi; fatura geçerli sayılmaz.',
    INVOICE_PROVIDER_IDENTITY_TAKEN: 'E-Faturam bu faturaya panelde başka bir faturada kayıtlı olan bir fatura numarası veya ETTN verdi; fatura yeniden gönderilmedi. İki faturayı E-Faturam portalında karşılaştırın.',
    INVOICE_SUBMISSION_OUTCOME_UNKNOWN:'Sağlayıcıya gönderim sonucu alınamadı. Faturanın kimliği bilinmiyor: E-Faturam portalından kontrol edin; oluşmadıysa yeniden gönderebilirsiniz.',
    // The server shows these two instead of the code above when the attempt's own UUID is known (InvoiceSubmissionOutcomePolicy.ShownAttemptCode).
    INVOICE_SUBMISSION_OUTCOME_BEING_READ: 'Gönderimin yanıtı alınamadı; fatura kesilmiş olabilir. Sonucu E-Faturam’dan faturanın kimliğiyle kontrol ediliyor; kontrol bitmeden yeniden kesmeyin.',
    INVOICE_SUBMISSION_ANSWER_LOST: 'Bu gönderimin yanıtı alınamadı; sonucu için faturanın güncel durumuna bakın.',
    EFATURAM_UUID_NOT_HONOURED: 'E-Faturam bu bağlantıda faturaları kendi kimliğiyle kaydediyor; panelin kimliğiyle bulunamaması faturanın kesilmediğini göstermez. Yeniden göndermeden önce E-Faturam portalında sipariş numarasıyla arayın; aksi halde müşteriye ikinci fatura gider.',
    EFATURAM_INVOICE_NOT_FOUND_BY_UUID: 'E-Faturam bu faturanın kimliğiyle kayıt bulamadı; fatura kesilmemiş görünüyor. Yeniden göndermeden önce E-Faturam portalından kontrol edin; yeniden gönderim onayınızla yapılır.',
    PTTAVM_INVOICE_LINK_REPLACE_IN_SELLER_PANEL: 'PttAVM’de sipariş önceki (iptal edilen) faturayla işaretli; yeni fatura linki API ile gönderilmedi. Linki PttAVM satıcı panelinde eskisinin yerine yükleyip “Pazaryerinde Gördüm, Tamamla”yı seçin.',
    EFATURAM_SUBMIT_ANSWER_UNREADABLE: 'E-Faturam fatura isteğini kabul etti ama yanıtı okunamadı; fatura oluşmuş olabilir. Sonuç E-Faturam’dan okunana kadar yeniden gönderilmez.',
    INVOICE_SUBMISSION_CANCELLED: 'Gönderim sırasında bağlantı kesildi. Sonuç E-Faturam’dan faturanın kimliğiyle okunuyor; kimliği olmayan eski bir gönderimse E-Faturam portalından kontrol edin.',
    INVOICE_SUBMISSION_TRANSPORT_UNKNOWN: 'Sağlayıcıdan yanıt alınamadı. Sonuç E-Faturam’dan faturanın kimliğiyle okunuyor; kimliği olmayan eski bir gönderimse E-Faturam portalından kontrol edin.',
    INVOICE_SUBMISSION_SUPERSEDED: 'Bu deneme sonuçlanmadan fatura başka bir denemeyle gönderildi; bu deneme için yapılacak bir şey yok.',
    REMOTE_INVOICE_NOT_PRESENT: 'Pazaryeri iletilen faturayı göstermedi; iletim yeniden denenecek.',
    INVOICE_DOCUMENT_MISSING_NOT_DELIVERED: 'Belge alınamadı; fatura pazaryerine iletilmedi.',
    // MarketplaceInvoiceLinkPolicy: the delivery stops instead of sending the panel link in place of E-Faturam's link.
    INVOICE_PROVIDER_LINK_MISSING: 'E-Faturam’ın doğrulanmış kalıcı belge linki yok; fatura linki pazaryerine gönderilmedi. Tekrar Gönder ile yeniden deneyebilirsiniz.',
    INVOICE_PROVIDER_LINK_INVALID: 'E-Faturam’ın kalıcı belge linki pazaryerinin link kuralına uymuyor; fatura linki gönderilmedi ve panel linkine geçilmedi.',
    // Whether and when it is tried again is shown beside it (invoiceDeliveryRetryText), never promised here.
    DOCUMENT_CONTENT_TYPE_INVALID: 'Belge alınamadı: E-Faturam PDF yerine başka bir yanıt verdi.',
    DOCUMENT_PDF_SIGNATURE_INVALID: 'Belge alınamadı: E-Faturam yanıtı geçerli bir PDF değil.',
    PLATFORM_INVOICE_ALREADY_PRESENT: 'Pazaryerinde bu pakete ait bir fatura zaten görünüyor; üzerine yazılmadı. Pazaryeri panelinde kontrol edin.',
    MARKETPLACE_INVOICE_IDENTITY_MISMATCH: 'Pazaryeri bir fatura gösteriyor ama bu faturayla eşleştirilemedi. Pazaryeri panelinde kontrol edin.',
    DELIVERY_RETRY_PAYLOAD_CHANGED: 'Önceki iletim sonucu belirsiz kaldı ve fatura bilgisi değişti. Pazaryeri panelinde kontrol edin.',
    HEPSIBURADA_INVOICE_DELIVERY_READBACK_MISSING: 'Hepsiburada isteği aldı ama faturayı henüz göstermiyor. Birkaç dakika içinde yeniden kontrol edilir.',
    HEPSIBURADA_REMOTE_ERROR: 'Hepsiburada fatura iletimini kabul etmedi.',
    PLATFORM_INVOICE_STATUS_NOT_CLEAR: 'Pazaryeri fatura durumunu net bildirmedi. Pazaryeri panelinde kontrol edin.',
    OPERATOR_CONFIRMED_NO_REMOTE_INVOICE: 'Portalda fatura olmadığı onaylandı; yeniden gönderilebilir.',
    REMOTE_INVOICE_NUMBER_MISMATCH: 'Pazaryerinde bu faturayla eşleştirilemeyen bir fatura görünüyor. Pazaryeri panelinde kontrol edin.',
    HEPSIBURADA_INVOICE_ALREADY_PRESENT: 'Hepsiburada pakette zaten bir fatura gösteriyor; üzerine yazılmadı.',
    EINVOICE_RECIPIENT_REQUIRES_EFATURA: 'Alıcı e-Fatura mükellefi; e-Arşiv kesilemez. Önizlemeyi yeniden açın; mükellef sorgusu faturayı e-Fatura olarak hazırlar.',
    EINVOICE_RECIPIENT_REVIEW_REQUIRED: 'Alıcı bir şirket ve e-Fatura mükellef sorgusu yapılamadı; türü bilinmeyen fatura kesilmedi.',
    EINVOICE_TARGET_ALIAS_UNRESOLVED: 'Alıcı e-Fatura mükellefi ancak birden fazla etiketi var ve varsayılan etiket seçilemedi; fatura kesilmedi.',
    EINVOICE_TAXPAYER_CONFLICT: 'Pazaryeri alıcıyı e-Fatura mükellefi bildirdi, mükellef sorgusu bulamadı; fatura kesilmedi.',
    EINVOICE_TAXPAYER_STATUS_CHANGED: 'Alıcının e-Fatura mükellefiyeti fatura hazırlandıktan sonra değişti; fatura gönderilmedi.',
    INVOICE_EXPORT_FLOW_REQUIRED: 'Mikro ihracat veya TRY dışı sipariş; yurt içi e-Arşiv kesilemez.',
    // MicroExportRule (27 Nov 2026): a missing micro flag or contradictory signals; the type is never guessed.
    INVOICE_MICRO_EXPORT_UNKNOWN: 'Siparişin mikro ihracat mı yurt içi mi olduğu açık değil; fatura türü tahmin edilmedi ve fatura kesilmedi.',
    INVOICE_ADJUSTMENT_FLOW_UNAVAILABLE: 'Panel iade ya da düzeltme faturası kesmez.',
    ORDER_LINE_VAT_RATE_UNKNOWN: 'KDV Oranı Bilinmiyor: pazaryeri bir ürün satırının KDV oranını bildirmedi ve ürün kartında da KDV oranı yok; fatura kesilmedi.',
    ORDER_LINE_VAT_RATE_CONFLICT: 'KDV Oranı Uyuşmuyor: pazaryerinin bir ürün satırı için bildirdiği KDV oranı paneldekinden farklı; fatura, sen oranı seçene kadar bekliyor.',
    ORDER_LINE_UNREADABLE: 'Okunamayan Ürün Satırı: siparişin bir paketinde en az bir ürün satırı okunamadı; satırları eksik siparişe fatura kesilmedi.',
    INVOICE_PRE_ISSUE_ORDER_CHANGED: 'Fatura kesilmeden önceki son kontrolde sipariş onaydan sonra değişmiş bulundu; fatura kesilmedi ve yeniden onayınızı bekliyor.',
    INVOICE_PRE_ISSUE_RECEIVER_UNCERTAIN: 'Faturanın alıcısı ya da tutarı onaydan sonra değişti; önceki gönderimin sonucu kesinleşmediği için panel bu faturayı kendiliğinden yeni bilgilerle kesmez.',
    // InvoiceReplacedDraftRead (owner, 23 Dec 2026): the draft set aside on his "Sağlayıcıda Fatura Yok" is read at E-Faturam.
    INVOICE_REPLACED_DRAFT_AT_PROVIDER: 'E-Faturam’da bu siparişin kapatılan eski faturası da kesilmiş görünüyor; sipariş için iki geçerli fatura olabilir.',
    INVOICE_REPLACED_DRAFT_UNREAD: 'Bu siparişin kapatılan eski faturasının E-Faturam’da olup olmadığı okunamadı; yeni fatura gönderilmedi.',
    INVOICE_SEARCH_REQUIRED_BEFORE_SEND: 'E-Faturam bu bağlantıda faturaları kendi kimliğiyle kaydediyor; önceki gönderimin fatura oluşturup oluşturmadığını panel okuyamaz. Fatura gönderilmedi.',
    INVOICE_REPLACED_DRAFT_WATCH_UNREADABLE: 'Yerine yenisi hazırlanan eski faturanın E-Faturam’daki günlük kontrolü üç gündür yapılamadı; eski fatura sonradan görünürse panel bunu göremeyebilir. E-Faturam portalında kontrol edin.',
    // InvoiceNoInvoiceDuePolicy (owner, 1 Dec 2026): every unit returned or cancelled before an invoice was issued.
    INVOICE_ORDER_FULLY_RETURNED: 'Siparişin bütün ürünleri iade edildi. Satış faturası kesilmesi gerekmez. Yine de kesmek için uyarıyı onaylamanız gerekir.',
    INVOICE_ORDER_FULLY_CANCELLED: 'Siparişin bütün ürünleri iptal edildi. Fatura kesilmedi.',
    // InvoiceSaleReturnPolicy.IsAmbiguous (1 Dec 2026): removed units and an order discount no line explains.
    INVOICE_DISCOUNT_NOT_ALLOCATABLE: 'İndirim satırlara dağıtılamadı, tutar doğrulanamıyor; fatura kesilmedi.',
    HEPSIBURADA_INVOICE_INFO_MISSING: 'Hepsiburada siparişin bazı kalemlerinde fatura bilgisi vermedi; fatura linki gönderilmedi.',
    INVOICE_RETURN_DOCUMENT_REQUIRED: 'Faturadaki ürünlerin bir kısmı iade edildi; iade edilen ürünler için iade belgesi gerekli.',
    EFATURAM_RECIPIENT_TAX_ID_INVALID: 'Alıcının vergi numarası veya T.C. kimlik numarası geçersiz (kontrol hanesi tutmuyor).',
    EFATURAM_RECIPIENT_KIND_UNKNOWN: 'Hepsiburada alıcının bireysel mi kurumsal mı olduğunu açıkça bildirmedi; alıcı türü belirsiz olduğu için fatura kesilmedi.',
    EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE: 'Siparişte geçerli bir şirket vergi numarası var ama fatura 11111111111 ile kesilecekti; yanlış alıcıya fatura kesilmedi.',
    // The recipient checks of the E-Faturam request (TrendyolEFaturamRecipientReader.ReadRecipient, "Fatura Alıcısı").
    EFATURAM_RECIPIENT_NAME_REQUIRED: 'Alıcının adı ve soyadı ayrı okunamadı (tek kelime); fatura tek adla kesilmez.',
    EFATURAM_RECIPIENT_TAX_ID_REQUIRED: 'Alıcının 10 haneli vergi numarası veya 11 haneli T.C. kimlik numarası yok; fatura numarasız kesilmez.',
    EFATURAM_CORPORATE_TAX_ID_REQUIRED: 'Kurumsal alıcının geçerli vergi numarası veya T.C. kimlik numarası yok ya da kontrol hanesi tutmuyor; fatura kesilmez.',
    EFATURAM_RECIPIENT_CITY_REQUIRED: 'Fatura adresinde il yok; fatura kesilmez.',
    EFATURAM_RECIPIENT_DISTRICT_REQUIRED: 'Fatura adresinde ilçe yok; fatura kesilmez.',
    EFATURAM_RECIPIENT_COUNTRY_UNKNOWN: 'Fatura adresi Türkiye dışında; fatura Türkiye yazılarak kesilmez.',
    EFATURAM_SIGNIN_UNAVAILABLE: 'E-Faturam oturumu açılamadı; fatura gönderilmedi. Otomatik olarak yeniden denenecek.',
    EFATURAM_OPERATION_FORBIDDEN: 'E-Faturam hesabı bu işlem için yetkili değil; fatura oluşturulmadı.',
    INVOICE_SUBMIT_WITHDRAWN: 'Bekleyen gönderim iptal edildi; E-Faturam’a hiçbir şey gitmedi.',
    CAPABILITY_NOT_VERIFIED: 'E-Faturam dış gönderim izni kapalı; fatura oluşturulmadı.',
    INVOICE_ADJUSTMENT_REQUIRED: 'Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; e-Arşiv iptali ya da iade faturası gerekli.',
    // The invoice was issued but not sent to the marketplace by itself (InvoiceMarketplaceAutoDeliveryPolicy).
    INVOICE_AUTO_DELIVERY_PLATFORM_UNSUPPORTED: 'Pazaryerine gönderilmedi: bu pazaryeri fatura iletimi için API sunmuyor. Faturayı pazaryeri panelinden yükleyin.',
    INVOICE_AUTO_DELIVERY_LINK_MISSING: 'Pazaryerine gönderilmedi: E-Faturam belge linkini henüz vermedi.',
    INVOICE_AUTO_DELIVERY_WRITES_OFF: 'Pazaryerine gönderilmedi: sunucuda pazaryerine fatura iletme anahtarı kapalı.',
    INVOICE_AUTO_DELIVERY_CONNECTION_NOT_LIVE: 'Pazaryerine gönderilmedi: pazaryeri bağlantısı aktif bir canlı bağlantı değil.',
    INVOICE_AUTO_DELIVERY_CONNECTION_WRITES_OFF: 'Pazaryerine gönderilmedi: pazaryeri bağlantısında dış yazma kapalı. Entegrasyonlar sayfasından açabilirsiniz.',
    INVOICE_AUTO_DELIVERY_PACKAGE_MISSING: 'Pazaryerine gönderilmedi: siparişin gönderilecek etkin paketi bulunamadı.',
    INVOICE_AUTO_DELIVERY_SHOPIFY_SCOPE_MISSING: 'Pazaryerine gönderilmedi: Shopify bağlantısında sipariş yazma izni (write_orders) doğrulanmadı. Bağlantıyı yeniden test edin.'
  }
  // An unknown code may belong to the issuing or to the delivery: the fallback names neither (owner, 29 Nov 2026).
  return labels[code ?? ''] ?? (code ? unknownInvoiceFailureReason(code) : 'Ayrıntılar için faturayı açın.')
}
const unknownInvoiceFailureReason = (code: string) => `Fatura işlemi tamamlanamadı (${code}).`
/** Whether the reasons table knows the code (an unknown one reads neutrally with the code beside it). */
export function hasInvoiceFailureReason(code: string | null | undefined) {
  return Boolean(code?.trim()) && invoiceFailureReason(code!) !== unknownInvoiceFailureReason(code!)
}
/** canUseOldInvoice: the row offers "Eski Faturayı Kullan"; without it the guidance does not name that button. */
export function invoiceFailureGuidance(code: string | null, canUseOldInvoice = false) {
  if (canUseOldInvoice && code === 'INVOICE_REPLACED_DRAFT_AT_PROVIDER') return 'Eski fatura işinizi görüyorsa İşlemler menüsündeki Eski Faturayı Kullan’ı seçin; geçersizse E-Faturam portalında iptal edip Tekrar Dene’yi seçin.'
  const labels: Record<string, string> = {
    INVOICE_SUBMIT_WITHDRAWN: 'Faturayı hâlâ kesmek istiyorsanız Tekrar Dene ile yeniden gönderin; panel kendiliğinden göndermez.',
    EFATURAM_FISCAL_PAYLOAD_INVALID: 'Fatura detaylarını açıp satır, tutar, vergi ve adres bilgilerini kontrol edin.',
    EFATURAM_REQUEST_REJECTED: 'Fatura sağlayıcısının yanıtını kontrol edin; bilgiler düzeltildikten sonra Tekrar Dene seçeneğini kullanın.',
    EFATURAM_APPLICATION_NOT_ACTIVE: 'Entegrasyonlar ekranından E-Faturam uygulamasını etkinleştirip bağlantıyı yeniden test edin.',
    EFATURAM_INSUFFICIENT_CREDIT: 'E-Faturam hesabınıza kontör yükleyin, ardından Tekrar Dene ile faturayı aynı kimlikle yeniden gönderin.',
    INVOICE_EARLIER_ATTEMPT_DATE_REVIEW: 'E-Faturam portalında faturayı arayın; yoksa “Sağlayıcıda Fatura Yok, Yeniden Gönder” ile bugünün tarihiyle yeniden gönderimi açın.',
    INVOICE_EARLIER_CREDIT_REFUSAL_DATE_REVIEW: 'E-Faturam portalında faturayı arayın; yoksa “Sağlayıcıda Fatura Yok, Yeniden Gönder” ile bugünün tarihiyle yeniden gönderimi açın.',
    INVOICE_ISSUE_DATE_UNVERIFIED: 'E-Faturam portalında faturanın tarihini kontrol edin; faturayı pazaryeri panelinde doğru tarihle yükleyip “Pazaryerinde Gördüm, Tamamla”yı seçin.',
    REMOTE_REJECTED_NOW_ACCEPTED: 'E-Faturam portalında bu faturayı ve siparişin yeni faturasını karşılaştırın; fazla olanı portalda iptal edin.',
    EFATURAM_AUTHENTICATION_FAILED: 'Entegrasyonlar ekranından E-Faturam kimlik bilgilerini yenileyip bağlantıyı test edin.',
    EFATURAM_ACCESS_TOKEN_REJECTED: 'E-Faturam bağlantısını yeniden yetkilendirin, ardından faturayı tekrar deneyin.',
    EFATURAM_INVOICE_CREATE_PRIVILEGE_MISSING: 'E-Faturam hesabında fatura oluşturma yetkisini açtırın.',
    EFATURAM_CARRIER_CATALOG_MISS: 'Faturayı tekrar deneyin; kargo taşıyıcı bilgisi doğrulamaya eklendi.',
    HEPSIBURADA_INVOICE_DELIVERY_REPEATED_500: 'Platforma iletimi tekrar dene ile mevcut belgeyi kontrol edin. Yeni mali fatura oluşturulmaz.',
    INVOICE_DELIVERY_RECOVERY_EXHAUSTED: 'Pazaryeri panelinde faturayı kontrol edin, yoksa Tekrar Gönder ile iletin. Yeni mali fatura oluşturulmaz.',
    INVOICE_DOCUMENT_MISSING_NOT_DELIVERED: 'Fatura E-Faturam’da kesildi; yeni fatura kesilmez. Belge E-Faturam’dan otomatik olarak yeniden alınıp pazaryerine iletilir; denemeler biterse Tekrar Gönder ile elle gönderin.',
    DOCUMENT_CONTENT_TYPE_INVALID: 'Fatura E-Faturam’da kesildi; yeni fatura kesilmez. Belge otomatik olarak yeniden alınır; denemeler biterse Tekrar Gönder ile elle gönderin.',
    DOCUMENT_PDF_SIGNATURE_INVALID: 'Fatura E-Faturam’da kesildi; yeni fatura kesilmez. Belge otomatik olarak yeniden alınır; denemeler biterse Tekrar Gönder ile elle gönderin.',
    INVOICE_DELIVERY_ENVIRONMENT_MISMATCH: 'İletim önizlemesindeki ortam bilgisini kontrol edin. Canlı sipariş için canlı ortamda düzenlenmiş belge gereklidir.',
    REMOTE_INVOICE_REJECTED: 'Fatura sağlayıcısının veya pazaryerinin ret nedenini kontrol edip gerekli bilgileri düzelttikten sonra tekrar deneyin.',
    // Status 105: the buyer rejected the commercial invoice (InvoiceProblemNoticePolicy.BuyerRejectedNext says the same).
    REMOTE_STATUS_105: 'Alıcıyla görüşün; yeni bir fatura gerekiyorsa E-Faturam portalında düzenleyip İşlemler menüsündeki Manuel Fatura Ekle ile bu siparişe ekleyin. Panel bu sipariş için yeni fatura kesmez.',
    EINVOICE_RECIPIENT_REQUIRES_EFATURA: 'Önizlemeyi yeniden açın; olmazsa E-Faturam portalında e-Fatura düzenleyip belgeyi bu siparişe manuel fatura olarak ekleyin.',
    EINVOICE_RECIPIENT_REVIEW_REQUIRED: 'Birkaç dakika sonra önizlemeyi yeniden açın; sorun sürerse faturayı E-Faturam portalında doğru türde düzenleyip bu siparişe manuel fatura olarak ekleyin.',
    EINVOICE_TARGET_ALIAS_UNRESOLVED: 'Faturayı E-Faturam portalında alıcının istediği etikete e-Fatura olarak düzenleyip bu siparişe manuel fatura olarak ekleyin.',
    EINVOICE_TAXPAYER_CONFLICT: 'Alıcının durumunu kontrol edip faturayı E-Faturam portalında doğru türde düzenleyin.',
    EINVOICE_TAXPAYER_STATUS_CHANGED: 'Önizlemeyi yeniden açıp güncel türle onaylayın.',
    ORDER_LINE_VAT_RATE_UNKNOWN: 'Ürün kartına KDV oranını girip önizlemeyi yeniden açın ya da faturayı E-Faturam portalında doğru KDV ile düzenleyip siparişe manuel belge olarak ekleyin.',
    ORDER_LINE_VAT_RATE_CONFLICT: 'Fatura önizlemesini aç ve faturanın hangi KDV oranıyla kesileceğini seç.',
    ORDER_LINE_UNREADABLE: 'Sipariş pazaryerinden yeniden okunuyor; satır gelince önizlemeyi yeniden açın. Gelmezse faturayı E-Faturam portalında düzenleyip siparişe manuel belge olarak ekleyin.',
    INVOICE_PRE_ISSUE_ORDER_CHANGED: 'Güncel önizlemeyi açın, değişikliği kontrol edin ve faturayı yeniden onaylayın.',
    INVOICE_PRE_ISSUE_RECEIVER_UNCERTAIN: 'E-Faturam portalında bu faturayı arayın; yoksa “Sağlayıcıda Fatura Yok, Yeniden Gönder”i seçin, fatura yeni bilgilerle onayınıza gelir.',
    INVOICE_REPLACED_DRAFT_AT_PROVIDER: 'E-Faturam portalında bu siparişin faturalarına bakın; yeni fatura da gönderilmiş olabilir. Fazla olanı portalda iptal edin. Eski fatura iptal görünmeden yenisi gönderilmez.',
    INVOICE_REPLACED_DRAFT_UNREAD: 'Birkaç dakika sonra Tekrar Dene’yi seçin.',
    INVOICE_SEARCH_REQUIRED_BEFORE_SEND: 'E-Faturam portalında sipariş numarasıyla arayın; fatura yoksa “Sağlayıcıda Fatura Yok, Yeniden Gönder”i seçin ve açılan önizlemeyi onaylayın.',
    HEPSIBURADA_INVOICE_INFO_MISSING: 'Hepsiburada satıcı panelinde siparişin faturasını kontrol edin; fatura yoksa Tekrar Gönder ile yeniden gönderin.',
    INVOICE_RETURN_DOCUMENT_REQUIRED: 'Fatura iptal edilmez ve pazaryerine iletilir; iade edilen ürünler için iade belgesini (gider pusulası veya iade faturası) düzenleyin.',
    INVOICE_EXPORT_FLOW_REQUIRED: 'İhracat faturasını E-Faturam portalında düzenleyip belgeyi siparişe manuel olarak ekleyin.',
    INVOICE_MICRO_EXPORT_UNKNOWN: 'Siparişi Trendyol satıcı panelinde kontrol edin: mikro ihracatsa ihracat faturasını, yurt içiyse e-Arşiv ya da e-Fatura’yı E-Faturam portalında düzenleyip siparişe manuel belge olarak ekleyin.',
    EFATURAM_RECIPIENT_TAX_ID_INVALID: 'Alıcının vergi/T.C. kimlik numarasını pazaryerinde düzeltip siparişi yeniden eşitleyin.',
    EFATURAM_RECIPIENT_KIND_UNKNOWN: 'Hepsiburada satıcı panelinde siparişin fatura bilgilerini kontrol edin; faturayı E-Faturam portalında doğru alıcıya düzenleyip siparişe manuel belge olarak ekleyin.',
    EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE: 'Alıcı türünü pazaryeri panelinde kontrol edin; gerekirse faturayı E-Faturam portalında şirket adına düzenleyip siparişe manuel belge olarak ekleyin.',
    EFATURAM_RECIPIENT_NAME_REQUIRED: 'Alıcının adını pazaryeri panelinde kontrol edin; faturayı E-Faturam portalında doğru adla düzenleyip siparişe manuel belge olarak ekleyin.',
    EFATURAM_RECIPIENT_TAX_ID_REQUIRED: 'Alıcının vergi/T.C. kimlik numarasını pazaryerinde düzeltip siparişi yeniden eşitleyin.',
    EFATURAM_CORPORATE_TAX_ID_REQUIRED: 'Vergi numarasını alıcıdan isteyin; faturayı E-Faturam portalında düzenleyip siparişe manuel belge olarak ekleyin.',
    EFATURAM_RECIPIENT_CITY_REQUIRED: 'Fatura adresini pazaryerinde kontrol edip siparişi yeniden eşitleyin.',
    EFATURAM_RECIPIENT_DISTRICT_REQUIRED: 'Fatura adresini pazaryerinde kontrol edip siparişi yeniden eşitleyin.',
    EFATURAM_RECIPIENT_COUNTRY_UNKNOWN: 'Faturayı E-Faturam portalında doğru ülkeyle düzenleyip siparişe manuel belge olarak ekleyin.',
    INVOICE_SUBMISSION_OUTCOME_BEING_READ: 'Bekleyin; sonuç okununca faturanın durumu kendiliğinden güncellenir. Güncellenmezse İşlem Takibi’nde bu faturanın “Fatura Durumu” işini yeniden deneyin.',
    EFATURAM_SIGNIN_UNAVAILABLE: 'Bekleyin; geçmezse Entegrasyonlar ekranından E-Faturam bağlantısını test edin.',
    EFATURAM_OPERATION_FORBIDDEN: 'E-Faturam hesabında fatura oluşturma yetkisini açtırıp Tekrar dene seçeneğini kullanın.',
    INVOICE_ADJUSTMENT_REQUIRED: 'E-Arşiv iptal isteği gönderin veya iade faturasını E-Faturam portalında düzenleyin.'
  }
  return labels[code ?? ''] ?? 'Fatura ayrıntılarını açıp son hata kodunu ve fatura sağlayıcısı denemelerini kontrol edin.'
}

const adjustmentReason = 'Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; faturanın düzeltilmesi gerekli.'

/**
 * Why an issued invoice needs correcting and what to do, by its document: the panel cancels an e-Arşiv only and refuses an
 * e-Fatura (EINVOICE_CANCELLATION_WORKFLOW_REQUIRED, InvoiceJobCommands.EnqueueCancellationAsync). An unknown type gets both ways.
 */
export function adjustmentRequiredText(invoiceType: string | null | undefined) {
  const type = invoiceType?.trim().toUpperCase()
  if (type === 'EARSIVFATURA') return { reason: invoiceFailureReason('INVOICE_ADJUSTMENT_REQUIRED'), guidance: invoiceFailureGuidance('INVOICE_ADJUSTMENT_REQUIRED') }
  if (type === 'TEMELFATURA' || type === 'TICARIFATURA') return {
    reason: adjustmentReason,
    guidance: 'e-Fatura panelden iptal edilmez; mevzuata uygun itiraz/iptal sürecini elle yürütün veya iade faturasını E-Faturam portalında düzenleyin.'
  }
  return {
    reason: adjustmentReason,
    guidance: 'Belge e-Arşiv ise iptal isteği gönderin; e-Fatura ise panelden iptal edilmez, mevzuata uygun itiraz/iptal sürecini elle yürütün. İki türde de iade faturasını E-Faturam portalında düzenleyebilirsiniz.'
  }
}

export const adjustmentRequiredCode = 'INVOICE_ADJUSTMENT_REQUIRED'

/** A failure code's reason for a document: the correction reason follows the document type, as the detail window's does. */
export function invoiceFailureReasonFor(code: string | null | undefined, invoiceType: string | null | undefined) {
  return code === adjustmentRequiredCode ? adjustmentRequiredText(invoiceType).reason : invoiceFailureReason(code ?? null)
}
