# e-Fatura Mükellef Sorgusu (Trendyol E-Faturam)

Araştırma: 31 Ekim 2026. Amaç: fatura kesilmeden önce alıcının e-Fatura mükellefi olup olmadığını E-Faturam'dan
sorgulamak; mükellefse e-Fatura, değilse e-Arşiv kesmek.

## Doküman kaynağı

- Sayfa: [getTaxPayersByTaxId](https://developers.trendyolefaturam.com/OpenApi/M%C3%BCkellef%20Sorgulama/get-tax-payers-by-tax-id)
  (bölüm "Mükellef Sorgulama", tag "Tax Payer Gateway").
- Giden e-Fatura: [createOutgoingEInvoice](https://developers.trendyolefaturam.com/OpenApi/Giden%20eFatura/create-outgoing-e-invoice).
- Enum'lar: [enums](https://developers.trendyolefaturam.com/OpenApi/Enum%20ve%20Kod%20A%C3%A7%C4%B1klamalar%C4%B1/enums).
- Site bir Docusaurus SPA'sı; sayfa HTML'i boş gelir. İçerik `main.*.js` içindeki chunk eşlemesinden bulunan
  `assets/js/143487be.*.js` (mükellef) ve `assets/js/c8bad86c.*.js` (giden e-Fatura) dosyalarındadır.

## Mükellef sorgusu

| | |
|---|---|
| İstek | `GET /api/invoice/taxpayers/{taxId}?showDeleted=false` |
| Sunucular | Stage `https://stage-apigateway.trendyolefaturam.com/`, Prod `https://apigateway.trendyolecozum.com/` |
| Kimlik | Diğer uçlarla aynı Bearer token (`api/auth/signin`); stage IP whitelist ister, prod istemez |
| `taxId` | VKN (10) veya TCKN (11) |
| `showDeleted` | `true` ise silinmiş etiketler de döner; varsayılan `false` |
| 200 | `TaxPayer[]` dizisi |
| 404 | `problem+json`, type `.../gateway/tax-payer-not-found`, gövdede `taxId`: kayıtlı e-Fatura kullanıcısı değil |
| default | `problem+json` (ProblemDetail) |

`TaxPayer` alanları: `taxId`, `alias` (posta kutusu etiketi, örn. `urn:mail:defaultpk@...`), `title` (unvan),
`gibUserType`, `postBoxType`, `aliasType` (`INVOICE` | `DESPATCH_ADVICE`), `sourceFile`, `createdAt`,
`aliasCreationTime`, `firstCreationTime`, `deletedAt`.

- Bir mükellefin birden fazla satırı olabilir: fatura (`INVOICE`) ve irsaliye (`DESPATCH_ADVICE`) etiketleri ayrı
  satırlardır. e-Fatura için yalnız `aliasType = INVOICE` ve `deletedAt` boş satırlar geçerlidir.
- `postBoxType` ve `gibUserType` değerleri dokümanda enum olarak verilmemiş (serbest metin). GİB listesinde PK
  (posta kutusu, alıcı) ve GB (gönderici birim) etiketleri vardır; e-Fatura alıcı etiketi PK'dır. Sorgu her yanıtın
  `postBoxType` değerlerini loglar.
- Dokümanda istek limiti, önbellek süresi veya "default PK" kuralı yazmıyor. SSS (`/faq`) yalnız IP whitelist ve
  başvuru süreçlerini anlatıyor.

## Giden e-Fatura ve etiket seçimi

- `POST /api/invoice/documents/outgoing-einvoice`, `EInvoiceRequest`; isteğe bağlı `targetAlias` (en fazla 255):
  "Birden fazla fatura etiketi bulunan alıcı firmalar için etiket seçimi buradan yapılabilir".
- Etiket verilmezse sağlayıcı tek etiketi kendisi seçer; birden fazla etiket varsa
  `422 .../gateway/multiple-aliases-exist` döner. Yanlış etiket `404 .../gateway/target-alias-not-found`,
  mükellef olmayan alıcı `404 .../gateway/tax-payer-not-found`, senaryo uyumsuzluğu `409 .../gateway/scenario-not-valid`.
- Yani sağlayıcı e-Fatura'yı mükellef olmayan alıcıya göndermez. Mükellef alıcıya e-Arşiv için `createEArchive`
  `409 .../invoice/earchive-receiver-is-tax-payer` yanıtını belgeler; ne zaman döndüğü yazmaz ve canlıda görülmemiştir.
  Panel bu 409'u kesin ret saymaz (sonuç belirsiz, fatura kendi kimliğiyle okunur). Bu yüzden ön sorgu bizim taraftadır.

## Bugünkü davranış (kod)

- Fatura otomatik kesilmez: her fatura "Onayla ve Faturayı Kes" ile gider. Tür seçimi otomatiktir.
- **Pazaryerinin beyanı** (`InvoiceAmounts.InvoiceDocumentType`): Trendyol'da `commercial` + `eInvoiceAvailable`
  birlikte ise `TEMELFATURA`; diğer pazaryerlerinde yalnız açık bir e-Fatura bayrağı (`eInvoiceAvailable`, `isEInvoice`,
  `isEInvoiceObliged`) varsa `TEMELFATURA`; yoksa `EARSIVFATURA`. Son sözü mükellef sorgusu söyler.
- **Kim sorgulanır** (`EInvoiceRecipientResolver`): kurumsal alıcı (pazaryerinin bildirdiği alıcı türü; bildirmediyse VKN,
  unvan ya da kurumsal fatura tipi) ya da pazaryerinin e-Fatura diye işaretlediği alıcı; Trendyol dahil her
  pazaryerinde. Bireysel alıcı sorgulanmaz, e-Arşiv (11111111111) kalır.
- **Hepsiburada alıcı türü:** Hepsiburada tür bildirmez ve `11111111111` kimliği tek başına bireysel demek değildir.
  Yer tutucu + vergi numarası ve dairesi yok → bireysel; geçerli 10 haneli VKN + vergi dairesi → kurumsal (sorgu yapılır,
  alıcı VKN); başka her bileşim → belirsiz, fatura `EFATURAM_RECIPIENT_KIND_UNKNOWN` ile durur
  (`TrendyolEFaturamCanonicalPayload.HepsiburadaBuyerEvidence`). Her pazaryerinde: siparişte geçerli şirket VKN'si varken
  fatura `11111111111`'e kesilecekse durur (`EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE`, `InvoiceIssuePolicy`).
- **Sonuç** (`EInvoiceRecipientPolicy.Decide`):
  - Mükellef: `TEMELFATURA`, `targetAlias` = tek INVOICE etiketi, yoksa tek `urn:mail:defaultpk` etiketi. Seçilemezse
    `EINVOICE_TARGET_ALIAS_UNRESOLVED` ile durur.
  - Mükellef değil: 404 `tax-payer-not-found`, ya da yanıt veren sorguda (200) bu kimlik için yaşayan (`deletedAt` boş)
    hiçbir satır olmaması: boş liste ya da yalnız silinmiş satırlar (sahip kararı, 25 Aralık 2026;
    `TrendyolEFaturamJsonMapper.TaxPayers`). `EARSIVFATURA`; fatura kuralının kurumsal saydığı alıcının kimliği siparişteki
    VKN/TCKN'dir; ad, adres ve vergi dairesi siparişten gelir. Pazaryeri türü bildirmemiş, şirket adı 11 haneli kimlikle
    gelmişse alıcı sorgulanır ama fatura kuralı onu bireysel sayar ve `11111111111` yazar: 404'te e-Arşiv böyle kesilir, listede
    yaşayan satır yoksa `EINVOICE_RECIPIENT_REVIEW_REQUIRED` ile durur (`EInvoiceRecipientResolver.Decide`). Pazaryeri e-Fatura
    dediyse `EINVOICE_TAXPAYER_CONFLICT` ile durur. 11 haneli kurumsal alıcının adı son boşluktan ad ve soyada bölünür
    (`RecipientPersonName.Split`); pazaryeri ad alanına ticari unvan yazdıysa soyad yanlış olabilir. Dokümanda bilinmeyen kimlik için yalnız 404 yazar; boş 200 listesi yazmaz.
  - Bilinmiyor (404 `tax-payer-not-found` dışındaki her hata, çıplak 404, başka kimliğin satırı, yaşayan satır var ama
    fatura alıcı etiketi yok: yalnız irsaliye ya da yalnız GB, tarihi okunamayan, 2000 öncesi ya da ileri tarihli `deletedAt`):
    `EINVOICE_RECIPIENT_REVIEW_REQUIRED`, fatura kesilmez.
- **Gönderim** (`TrendyolEFaturamHttpClient.SubmitAsync`): `EARSIVFATURA` `documents/earchive` ucuna, `TEMELFATURA`
  `documents/outgoing-einvoice` ucuna gider; e-Fatura isteği `targetAlias` taşır (boşsa istek kurulmaz,
  `EFATURAM_TARGET_ALIAS_REQUIRED`).
- **Ne zaman:** önizlemede ve taslakta (24 saatlik bellek önbelleği, yalnız kesin sonuçlar); worker'da E-Faturam isteğinden hemen önce
  önbelleksiz. Worker'daki sonuç kayıtlı türle uyuşmazsa `EINVOICE_TAXPAYER_STATUS_CHANGED`. Bu kodlar sağlayıcıya bir
  şey gitmeden durdurur, önizlemeden yeniden denenebilir; tür değiştiyse gönderilmemiş taslak güncel türle yeniden kurulur.
- GB (gönderici) ve silinmiş etiketler atılır. Her sorgu `E-Faturam taxpayer lookup` log satırı bırakır: durum, etiket
  sayısı, `postBoxType` ve yanıttaki satır sayıları (`Rows` toplam, `DeletedRows` silinmiş; yaşayanlardan `InvoiceRows`
  fatura, `DespatchRows` irsaliye, `SenderRows` GB). Kimlik, unvan ve etiket yazılmaz.
