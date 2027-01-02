[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 4

# 4. Siparişler, İadeler, Faturalar, Stok ve Ürün Soruları

Sık geçen dosyalar: `MarketplaceSalesService.cs` (sipariş/iade servislerinin cephesi; işi `OrderQueryService.*`,
`ReturnDecisionService.*` ve `ShipmentService.*` yapar), `OrderModels.cs`, `ReturnModels.cs`,
`InvoicingBillingService.cs`, `status-labels.ts` (ekran etiketleri), `OrdersPage.tsx`, `ReturnPages.tsx`,
`invoicing/pages.tsx`.

## 4.1 Sipariş ve paket
_Son doğrulama: 9 Aralık 2026._

- Panelde bir **sipariş** bir ya da birden çok **paket** taşır. Sipariş durumu paketlerin durumlarından türetilir; sekme
  sayaçları da paket bazında sayılır (`OrderModels.cs` › `ShipmentPackageStatusPolicy.Aggregate`; `OrderQueryService.OrderList.cs` › `PackageStatusesForOrderTab`).
- **Paket durumları**: New, Processing, OnHold, ReadyToShip, Shipped, Delivered, PartiallyCancelled, Cancelled,
  Undelivered, ReturnInTransit, Returned, ManualReview, PaymentPending (`OrderModels.cs` › `ShipmentPackageStatus`).
- **Birleştirme kuralı**: bir paket ManualReview ise sipariş ManualReview olur. Yoksa iş bekleyen paketlerden **en erken
  aşamadaki** kazanır (bölünmüş siparişte biri teslim edilmiş, öteki yeniyse sipariş "Yeni" görünür). Ardından
  PaymentPending, ardından hâlâ hareket eden paketlerden en ileri olanı. Hepsi iade edilmişse Returned, değilse Cancelled.
- **Geçişler**: pazaryeri ara adım atlayabilir (NEW → SHIPPED); ileri doğru geçiş her zaman kabul edilir. Cancelled ve
  Returned son durumlardır (`OrderModels.cs` › `ShipmentPackageStateMachine`).
- **Yerini başkasına bırakmış paketler** sayılmaz: bölünen ana paket, yeniden gönderimin asıl paketi, panelin bozduğu
  Hepsiburada paketi, Trendyol'un ödeme beklerken verdiği "0" numaralı yer tutucu paket (`OrderModels.cs` › `ShipmentPackageSupersession`).
- **Önce iadesi okunan Trendyol siparişi** yalnız iade edilen ürünle ve iadenin son değişiklik saatiyle açılır. Siparişin kendi okuması daha eski
  tarihli olsa da müşteride kalan ürünleri teslim edilmiş paketine ekler; paketin durumu, saati ve stok değişmez
  (`OrderIngestionService.PackageEvents.cs` › `ApplyPackageEvent`).

**Platform durum eşlemeleri:**

| Platform | Eşleme | Kaynak |
|---|---|---|
| Trendyol | `Awaiting`/`Verified` → PaymentPending (ödeme, askı değil). `UnPacked` → Cancelled (bölünen ana paket). `AtCollectionPoint` → Shipped. `UnDeliveredAndReturned` → Returned; ekranda müşteri iadesinden ayrılır: halka **Teslim Edilemedi**, sipariş durumu satırı **İade Döndü** yazar (müşteri iadesi **İade Edildi** kalır; `order-delivery.ts` › `undeliveredReturn`). | `OrderModels.cs` › `TrendyolShipmentPackageStatusPolicy` |
| Genel tablo (Trendyol, N11, Pazarama, PttAVM) | `Created` → New; `Picking` → Processing; `Invoiced`/`Packaged`/`ReadyToShip` → ReadyToShip; `Shipped`/`InTransit` → Shipped; `Cancelled`/`UnSupplied` → Cancelled; `CancelRequested` → OnHold. **Tanınmayan her değer → ManualReview.** | `OrderModels.cs` › `ShipmentPackageStatusPolicy` |
| Pazarama | Ürün durum kodu önce ara isme çevrilir: 3 Created, 12 Picking, 18 CancelRequested (askıya düşer), 6/13 Cancelled, 5/16/19 Shipped, 11/7/9 Delivered, 14 Undelivered, 8/10 Returned. Başka kod → ManualReview. | `PazaramaOrderMapper.cs` › `ItemStatus` |
| PttAVM | `kargo_yapilmasi_bekleniyor` Created; `havale_onayi_bekleniyor`/`onay_surecinde` Awaiting; `gonderilmis` Shipped; `gondericisine_teslim_edildi` Returned; `tamamlandi` Delivered; `iptal`/`odeme_gecersiz` Cancelled; `iade` Returned. | `PttAvmOrderMapper.cs` › `LineStatus` |
| Hepsiburada | `Open`/`Unpacked` New; `Packaged`/`Invoiced` ReadyToShip; `Undelivered` "Teslim Edilemedi". Paketsiz siparişte durum okunamazsa **ManualReview**, asla "Yeni" değil. Paket düzeyinde `Unpacked` = bozulan paket = Cancelled; tek paketi bozulan sipariş yeni paketi okunana dek son durumunda kalır, siparişin kendisi iptal edilirse İptal olur. | `OrderModels.cs` › `HepsiburadaOrderLifecycleStatusPolicy`; `OrderModels.cs` › `HepsiburadaShipmentPackageStatusPolicy` |
| Shopify | `UNFULFILLED` New; `FULFILLMENT_FAILED`/`UNKNOWN` ManualReview. Kargolanmamış ürünler panelin kendi "kalan" paketinde durur: giden ürün o paketten düşer, hepsi gidince paket kenara ayrılır (`REMAINDER_FULFILLED`), sipariş durumuna, sekmelere ve fatura adedine girmez; gönderi Shopify'da iptal edilirse geri gelir, kargolanmış görünen sipariş de **ManualReview**'a düşer, kendiliğinden Yeni'ye dönmez (`OrderIngestionService.OrderIngestion.cs` › `CloseAndLinkStoredPackages`). Shopify'da sipariş durumu panelden elle de değiştirilebilir: elle verilen durum, pazaryeri durumu o andaki hâlinde kaldığı sürece (not ya da etiket değişikliği geri almaz) ya da pazaryeri siparişi o günden beri değiştirmediği sürece geçerli kalır; pazaryeri durumu değişirse sipariş yeniden pazaryerini izler. Pazaryeri siparişe dokunup durumu değiştirmediğinde geçmişe, elle durumu o zamanın tarihiyle yineleyen yeni bir satır eklenir (geçmiş yalnız eklemelidir, elle satır değiştirilmez). | `OrderModels.cs` › `ShopifyShipmentPackageStatusPolicy` |

**Tanınmayan durum sonradan tanınırsa:** panelin bilmediği bir durum yüzünden reddedilen paket hareketi, panel o durumu öğrendiğinde aynı
hareket yeniden okununca uygulanır; incelemeye alınmış paket bekler (`OrderIngestionService.PackageEvents.cs` › `SkipRefusedOrEchoedPackageEvent`).

**Hepsiburada'da okunamayan ürün satırı:** sipariş detayındaki bir satır okunamazsa sipariş o satır olmadan alınır; satır, adını verdiği pakette (yoksa
siparişin ilk açık paketinde) okunamayan satır olarak sayılır, siparişe fatura kesilmez ve sipariş yeniden okunur. Satır gelene kadar
Hepsiburada'nın bildirdiği tutar korunur; eski tarihli bir okuma sayımı en çok yeni getirdiği ve iptal edildiğini bildirdiği satır sayısı kadar
düşürür, adını vermediği satır eksik sayılmaya devam eder. Aynı satırın iptali bir kez düşülür: eski okuma yeniden gelse de sayım bir daha
inmez (`SettledUnreadableLines.cs` › `NewlySettled`). Paketi olmayan siparişte Sorunlar'a kayıt
düşer (`UnreadableOrderLineTracker.cs` › `TrackUnreadableOrderLines`).

**Hepsiburada'da paketsiz iptal:** paketlenmeden iptal edilen sipariş, geç gelen eski bir okumayla yeniden Yeni olmaz (`OrderIngestionService.OrderIngestion.cs` › `ProjectOrderStatus`).

**Hepsiburada'da durumsuz sipariş:** ödemesi tamamlanmış sipariş listesinde durum bilgisi olmayan ya da panelin tanımadığı bir durumla
gelen sipariş sessizce atlanmaz; Sorunlar'a yazılır ve numarasıyla yeniden okunur (`HepsiburadaStatuslessOrders.cs` › `HepsiburadaOrdersWithoutStatus`).
Listelenen satır panelde zaten varsa, liste onu yinelese de yeniden yazılmaz ve bu yüzden yeniden okunmaz. Sipariş panelde olup o satırı
eksikse her eksik satır stok koduyla ayrı yazılır ve sipariş numarasıyla yeniden okunur. Kayıt, hangi okuma getirirse getirsin satır panele
gelene kadar açık kalır, yaşından kapanmaz; satır gelince (ya da sipariş ya da bağlantı panelden silinince) kendiliğinden kapanır
(`HepsiburadaStatuslessOrders.cs` › `CloseArrivedAsync`). Numarayla okuma satırı getirmezse sipariş bu yüzden en erken bir hafta sonra yeniden
okunur (`RejectedOrderRereadPolicy.cs` › `AfterReadWithoutLine`).

**Hepsiburada'ya özel:** bir aydan eski, paketi olmayan ve durumu doğrulanmamış Hepsiburada siparişleri listede ve
sayaçlarda gizlenir; ekranda "Paket bilgisi doğrulanmadı" yazar (`OrderModels.cs` › `OpenOrderLifecyclePolicy.IsHepsiburadaOrderUnverifiedWithoutPackage`; `OrderReferenceRow.tsx` › `isHepsiburadaUnverifiedWithoutPackage`).

**Shopify Siparişlerini Aktar** (Shopify'dan indirilen sipariş CSV'si; `ShopifyOrderCsvParser.cs`, `ShopifyOrderCsvImportService.cs`):
sipariş numarasıyla eşleşen siparişlerin tutarını, alıcı ve adresini, satırlarının SKU, ad ve birim fiyatını günceller; yeni sipariş açmaz.
- **Tutar biçimi**: yalnız rakam ve ondalık nokta (1250.50). Virgül, binlik ayırıcı, para simgesi, eksi işareti ve para biriminin
  basamağından uzun ondalık ("1.234" TRY) reddedilir; para birimi üç harfli kod olmalıdır. Hatalı sipariş satırı ve sütunuyla
  yazılır ve aktarılmaz ("reddedilen"; "eşleşmeyen" panelde bulunmayandır), dosyadaki öteki siparişler aktarılır; hepsi reddedilirse
  yanıt 422'dir. Yalnız o sipariş için yazılacak hücreler denetlenir: faturalanmış siparişte tutar, SKU ve ad adres aktarımını
  durdurmaz; Subtotal, Shipping ve Taxes okunmaz. SKU en çok 160, ad en çok 512 karakterdir. Reddedilen siparişlerin
  ilk 25'i nedeniyle, sonraki 100'ü yalnız numarasıyla yazılır, daha fazlası sayı olarak eklenir. Denetim kaydı en az bir sipariş
  ya da satır güncellendiğinde veya bir sipariş reddedildiğinde yazılır; reddedilenlerin sayısını ve sığdığı kadar numarasını
  taşır (metin 512 karakterde kesilir). Hiçbir şey güncellenmez ve reddedilmezse kayıt yazılmaz (`ShopifyOrderCsvImportTally.cs`).
- **Fazla hücre**: başlıktan fazla hücresi olan satır, fazlası boş olsa da dosyayı reddettirir; tırnaksız "12,50" iki sütuna
  bölünür ve tek izi budur. Yalnız son başlığın sağındaki boş sütunlar yüzündense o sütunlar silinip dosya yeniden kaydedilir.
- **Başlıklar**: "Phone" gibi bir sütun iki kez geçebilir, ilk dolu değer alınır. Sipariş numarası, ürün adı, SKU, adet, para birimi
  ya da tutar sütunu iki kez geçen dosya reddedilir.
- **Tutarlar birlikte yazılır**: brüt = net + indirim. "Total" ya da "Discount Amount" boşsa siparişin tutarlarına ve birim
  fiyatlarına dokunulmaz; boş indirim 0 sayılmaz. Dosyanın tutarı ve birim fiyatı yalnız aktarma anında yazılır;
  siparişin sonraki Shopify okuması ne diyorsa o yazılır, gerçek 0 (iptal ya da bedelsiz) dahil. Alıcı ve adres, Shopify vermediği
  sürece dosyadan kalır (`ShopifyOrderCsvSnapshotPolicy.cs` › `MergeRemoteSnapshot`). Hangi siparişe tutar yazılacağı tek yerde
  belirlenir (`ShopifyOrderCsvImportService.cs` › `FileWritesAmounts`): faturasız siparişe her zaman, faturalıya yalnız tutarı 0 ise.
- **Faturalanmış siparişte** yalnız alıcı ve adres alınır; tutar, para birimi, SKU, ad ve birim fiyat değişmez.
  Tutarı hiç okunmamış (0) faturalanmış sipariş tutar ve birim fiyatını dosyadan alır; SKU ve adı yine değişmez.
- **Okunamayan tutar**: Shopify'dan gelen toplam, indirim ya da iade tutarı okunamıyorsa sipariş 0 yazılarak alınmaz; reddedilir,
  uyarıda adı geçer ve numarasıyla yeniden okunur. Uyarı ve Okunamayan Siparişler hangi tutarın okunamadığını yazar
  (`OrderQuarantineContracts.cs` › `Reason`). Birim fiyatı okunamayan satır siparişe alınmaz, paketinde okunamayan satır
  olarak sayılır (`ShopifyHttpClient.OrderMapping.cs` › `MoneyAmount`, `IsReadableOrderLine`).
- **Okuma sayfasında reddedilen sipariş** (her pazaryeri): sorun kaydı, siparişi ya da paketi yeniden alan ilk okumayla kendiliğinden
  kapanır; panelde zaten olan sipariş için de. İade talebinden kurulan sipariş ve Hepsiburada'nın satırsız paket durumu bu
  okuma sayılmaz (`OrderRefusalNotes.cs` › `ClosePageRefusalsAsync`). Panelde olan siparişin bütünüyle reddedilen okuması (satırı, adedi
  ya da paket dağılımı eksik) da kapanır: aynı siparişin daha yeni ve kabul edilen okuması reddedilen paketlerin hepsini getirdiğinde
  (`OrderRefusalNotes.cs` › `Takes`). Yalnız başka bir paketini getiren okuma kapatmaz; 26 Aralık 2026'dan eski, paketini yazmayan kayıt 30 günde kapanır.

## 4.2 Siparişler sayfası
_Son doğrulama: 9 Aralık 2026._

**Sekmeler** (`order-status-tabs.ts` › `orderStatusTabs`):

| Sekme | Neyi listeler |
|---|---|
| Tümü | Her sipariş |
| Yeni | New paketi olan siparişler ve paketsiz yeni Hepsiburada siparişleri |
| İşleme Alınanlar | Processing ve ReadyToShip paketler |
| Kargoda | Shipped paketler (teslim edilemeyen paket yalnız **Teslim Edilemedi**'de; `OrderQueryService.OrderList.cs` › `PackageStatusesForOrderTab`) |
| Teslim Edildi | Delivered |
| İptal | Yalnız tamamı iptal edilen siparişler; kalanı süren sipariş burada görünmez (`OrderCancellationTabs.cs` › `Whole`) |
| Yeniden Gönderimler | Trendyol'un "yeniden gönderim" işaretli paketleri ve sahibin elle eklediği yeniden gönderimler; filtre "Kargoya Verilmeyenler" |
| Askıda | OnHold paketler ve askıdaki paketsiz Hepsiburada siparişleri |
| Kısmi İptal | Bir kısmı iptal edilip kalanı süren her sipariş, teslim edilmişler dahil: satırında iptal adedi ya da iptal edilmiş paketi olan. Paketin içeriği okunamadıysa da sipariş buradadır; hangi ürünün iptal edildiği bilinmez, yazılmaz. Bölünen ya da bozulan paket (`UnPacked`) ve Shopify'ın iptal edilen gönderimi iptal sayılmaz (`OrderCancellationTabs.cs` › `Partial`) |
| Teslim Edilemedi | Undelivered |
| İnceleme Gerekli | ManualReview paketler ve durumu okunamayan paketsiz siparişler |
| **Bekleyen İşler** (sekme satırında Yeni'nin solunda her zaman durur) | Depo kuyruğu: NEW, PROCESSING, READY_TO_SHIP, PARTIALLY_CANCELLED, MANUAL_REVIEW; yalnız etkin (`ACTIVE`/`VERIFIED`/`CONNECTED`) bağlantılarınkiler. Menü rozeti ve Genel Bakış kartı açar (`DashboardModels.cs` › `DashboardMetricPolicy`; `DashboardReadService.cs` › `PendingOrderMetricsQuery`). |
| **Geciken** | Bekleyen İşler içinden kargoya verme süresi (`ShipmentDueAt`) **geçmiş** olanlar (`DashboardReadService.cs` › `LateOrderMetricsQuery`) |

Bir sipariş İptal ve Kısmi İptal'in ikisinde birden olmaz; sekme sayıları, listeler ve "Kısmi İptali Olanlar" süzgeci aynı kuralı okur.
Kısmi İptal sekmesinde ve bu süzgeçte satır, pazaryeri adının yanında "Kısmi İptal" rozeti taşır (`OrdersPage.tsx` › `partlyCancelledRows`).
Süzgeç İptal sekmesinde sunulmaz, o sekmeye geçince kalkar (`order-date-filters.ts` › `tabFilters`). İki istisna:

- Durumu panelde elle verilmiş Shopify siparişi yalnız o durumun sekmesindedir: iptal adedi varsa "Kısmi İptali Olanlar" süzgecinde
  çıkar, Kısmi İptal sekmesinde çıkmaz (`OrderQueryService.OrderList.cs` › `ApplyStatusFilter`).
- İptal Tarihi süzgeci satırda iptal adedi ister: iptal edilen paketinin içeriği okunamayan, satırında iptal adedi olmayan sipariş tarih seçilince
  listeden düşer (`OrderQueryService.OrderList.cs` › `ApplyDateFilters`).

**İade Edildi, İadede, Ödeme Bekleniyor ve Doğrulanmadı sekmeleri yoktur** (sahip kararı, 13 Kas 2026): ödeme bekleyen
(Trendyol) ve iadedeki siparişler ve sayıları **Tümü**'nde kalır; sunucu `RETURNED`, `RETURN_IN_TRANSIT`, `PAYMENT_PENDING`,
`UNVERIFIED` sayaçlarını yine sayar ama sekme satırı bunları listelemez (`order-status-tabs.ts` › `orderStatusTabs`;
`OrderQueryService.OrderSummary.cs` › `OrderSummaryTabs`). Satırdaki kırmızı süre uyarısı süreye **24 saatten az kalmış** (ya da geçmiş) siparişi gösterir;
üzerine gelince "Süre Doluyor" yazar. "Geciken" yalnız süresi **geçmiş** siparişe denir (`order-delivery.ts` › `dueLineTitle`).
İade edilmiş ya da iade yolundaki siparişte kargo süresi sayılmaz, "gün gecikti" yazmaz: satır **İade Edildi** (teslim
edilemeyip dönen Trendyol paketinde **İade Döndü**) ya da **İade Yolda** der (Askıda ve Ödeme Bekleniyor da süreden muaftır; `order-delivery.ts` › `deliveryText`).
Bir sipariş durumu sekmede, satırdaki halkada, dışa aktarmada ve Shopify durum penceresinde **aynı adla** yazılır: Askıda,
İnceleme Gerekli, Ödeme Bekleniyor, Doğrulanmadı (`order-status-tabs.ts` › `orderStateNames`).

**Özet kartları** (hepsi "N Paket" sayar, hiçbiri liste açmaz; mağaza ya da ülke dökümü başlığın yanındaki (i) ile açılır; `OrderMetricCards.tsx` › `OrderMetricCards`):

- **Yeni Sipariş** "N Paket | M Adet Ürün" (adet = sipariş − iptal); üzerine gelince mağazalar ve kargo firmaları.
- **İşleme Alınan**; **Geciken** (sayı varsa kırmızı ve yanıp söner).
- **Mikro İhracat Sipariş**: kargoya verilmemiş mikro ihracat siparişleri, hangi gün gelmiş olursa olsun.
- **İptal**: bugün tamamen ya da kısmen iptal edilenler; kısmi varsa ek rozet "N Kısmi İptal | M Adet Ürün".
- **Yeniden Gönderim**: kargoya verilmemiş yeniden gönderimler; panelin bulduğu paketler ile sahibin elle eklediği
  yeniden gönderimlerin toplamı. Elle ekleme köşedeki dişliden yapılır ("Yeniden Gönderim Ekle": pazaryeri ve sipariş
  numarasıyla). Kayıtlı bir elle yazılmış sayı varsa rakamın yanında "Eski Hatırlatma: N" yazar; sayıya eklenmez, sahip
  temizleyene kadar durur. Gerekçe: Trendyol yeniden gönderim paketini her zaman döndürmüyor (`resend-reminder.ts` › `useResendReminder`).

**Filtreler** (`OrdersPage.tsx`): Kargo; Fatura durumu (Fatura Bekliyor, Fatura İletiliyor, Fatura İletilemedi,
İnceleme Gerekli, Faturası Mevcut, Fatura Oluşturulamadı ya da Alıcı Reddetti, Fatura Sonucu Belirsiz, Fatura İptal; yerine yenisi kesilmiş ret ya da iptal sayılmaz; Fatura Bekliyor, Fatura Takibi kapalı mağazanın siparişlerini getirmez); Fatura Türü (Bireysel,
Kurumsal, Kurumsal (Vergi No Yok), Kurumsal (Vergi No Belirsiz)); Bölge (Türkiye, Mikro İhracat, Belirsiz); Kısmi İptali Olanlar; Etiketi Yazdırılanlar /
Yazdırılmayanlar. Sayfa açıkken basılan bir bağlantı (bildirim) kendi listesini açar; önceki sekme, arama ve süzgeçler
kalmaz (`list-url-state.ts` › `useListUrlSync`); İadeler, Faturalar ve Ürünler'de de böyledir. Açık duran son sayfa boşalırsa liste kendiliğinden
artık son olan sayfaya geçer (`useCursorPager.ts` › `useLeaveEmptyPage`; İadeler'de de). Arama: sipariş numarası, ürün adı, stok kodu, barkod. **Rakamlardan oluşan arama müşteri kaydında
aranmaz** (kimlik ve telefon numarası güvenliği; `OrderQueryService.OrderList.cs` › `SearchesCustomerSnapshot`).

**Alıcı tipi** ("Bireysel", "Kurumsal", "Kurumsal (Vergi No Yok)", "Kurumsal (Vergi No Belirsiz)"): faturanın kendi kuralıyla hesaplanır ve siparişe
kaydedilir; filtre ve etiket aynı değeri okur (`OrderBuyerTypes.cs` › `OrderBuyerTypes`). Pazaryerinin açıkça bildirdiği tür önce gelir
(Trendyol `commercial`; N11/Pazarama `invoiceType`; PttAVM `FaturaTip`). Vergi numarası olmayan kurumsal alıcı
"Kurumsal (Vergi No Yok)" olur; vergi numarası gelmiş ama kullanılamayan (sağlama hanesi tutmayan ya da Hepsiburada'nın
belirsiz vergi bilgisi) alıcı "Kurumsal (Vergi No Belirsiz)" olur (18 Ara 2026): gelen numara hiçbir zaman "yok" diye gösterilmez.

**Hepsiburada** alıcı türü bildirmez; `11111111111` kimliği tek başına "bireysel" demek değildir (16 Kas 2026). Fatura
nesnesine göre: yer tutucu `11111111111` + vergi numarası ve vergi dairesi yok → bireysel; yer tutucu kimlik + geçerli 10 haneli VKN + vergi
dairesi → kurumsal; yer tutucu kimlik + geçerli 11 haneli numara (şahıs şirketinin vergi numarası olarak TCKN'si) + vergi
dairesi → kurumsal (18 Ara 2026; Hepsiburada panelinde "Kurumsal Müşteri"), fatura o numaraya kesilir
ve e-Fatura/e-Arşiv mükellef sorgusuyla seçilir; başka her bileşim (dairesiz numara, yalnız daire, sağlama hanesi tutmayan
numara, gerçek TCKN + vergi numarası) → belirsiz, fatura `EFATURAM_RECIPIENT_KIND_UNKNOWN` ile durur ve sahip karar verir
(`TrendyolEFaturamCanonicalPayload.cs` › `HepsiburadaBuyerEvidence`). Her pazaryerinde ek koruma: siparişte geçerli şirket
VKN'si varken fatura `11111111111`'e kesilecekse kesim durur (`EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE`;
`InvoiceIssuePolicy.cs` › `RecipientPlaceholderForCorporate`).

**Satır işlemleri** (`OrderReferenceRow.tsx` › `actionItems`):

- **İşleme Al**: yalnız NEW siparişte ve yalnız Trendyol, N11, Pazarama, Hepsiburada'da görünür; PttAVM ve Shopify'da
  düğme yoktur (`order-status-tabs.ts` › `canTakeOrderIntoWork`; `OrderReferenceRow.tsx` › `canTakeIntoWork`). Trendyol, N11 ve Pazarama'da pazaryerine "Picking"
  gönderir (`ShipmentService.ShipmentActions.cs` › `ProcessShipmentInstantAsync`). N11 paketin yalnız bazı satırlarını kabul ederse ileti kabul edilen ve
  reddedilen satırları ayrı yazar, sipariş hemen yeniden okunur (`N11PackageActions.cs` › `AcceptedLines`). Pazarama her kalemi ayrı
  istekle alır: bazı kalemler işlenip sonraki reddedilirse ileti kaç kalemin işlendiğini yazar ve sipariş aynı biçimde hemen okunur
  (`PazaramaPackageActions.cs` › `PartlyAppliedCode`); Pazarama'dan net bir yanıt gelmezse panel sonucu biraz sonra ayrıca kontrol eder
  (`SalesContext.cs` › `VerifyLaterAsync`). Ödeme bekleyen paket işleme alınamaz ("Trendyol ödeme onayı vermeden sipariş
  işleme alınamaz.", `MarketplaceEndpoints.InstantProcess.cs` › `InstantProcessOrderAsync`); paket bulunamazsa sipariş önce anında yenilenir
  (`MarketplaceEndpoints.InstantProcess.cs` › `InstantProcessOrderAsync`). Bu yenileme (tek siparişlik `*_ORDER_SYNC`, tetikleyici **Kullanıcı**) bir iş olarak açılır,
  baştan isteğe kiralı yazılır ve sonucuyla kapanır (`InstantOrderReadRunner.cs` › `RunAsync`); **İşlem Takibi**'nde görünür, cevap okumanın kendi sonucudur.
  Mağazada başka bir sipariş işlemi sürüyorsa okuma yapılmaz, iş iptal kapanır ve cevap siparişin işleme alınmadığını söyler (`InstantOrderReadRunner.cs` › `BusySummary`).
  Tek deneme: Worker aynı okumayı ikinci kez yalnız sunucu testin ortasında kapanırsa, süre sınırı dolarsa ya da beklenmedik bir istisna olursa çalıştırır; okuma aynı siparişi
  ikinci kez okuyunca satır, stok hareketi, bildirim ya da "oluştu" olayı eklemez (yalnız siparişin ve paketin güncelleme zamanı yenilenir). Mağazada sipariş kilidini tutan bir iş varsa
  (zamanlanmış okuma, webhook) tık "sipariş okuması meşgul" (503) cevabı alır ve iş iptal edilir; tık sürerken o mağazanın zamanlanmış okumaları sırasını bekler. Elle başlatılan bu okumanın
  başarısızlığı yalnız ekranda görünür, Sorun sütununa, Sorun Kayıtları'na ve zile düşmez (`OpenJobFailures.cs` › `Open`). Aynı kuralla (`InlineJobKeys.cs` › `ExcludingInlineRuns`)
  Entegrasyon Durumu'nun hücreleri tıkın işini ne "son başarı" ne "sorun" sayar (tek siparişlik okuma takılmış bir akışı canlı göstermez, başarısızlığı hücreyi bozmaz), eski bir zamanlanmış hatayı da kapatmaz
  ve zamanlayıcı onu "sırada bir okuma var" diye saymaz. Akışın sağlığını imleçten okuyanlar (sipariş tazelik kapısı, okuma takıldı alarmı, API Sağlığı gecikmesi) bu işlere zaten bakmaz. Şart: dış yazma ana anahtarı ve **Kargo İşlemleri** izni açık.
  Hepsiburada'da aynı düğme **Paket Oluştur**'u çalıştırır. Sunucu PttAVM'de yine de reddeder
  (`SHIPMENT_ACTION_UNSUPPORTED`, `ShipmentService.ShipmentActions.cs` › `ProcessShipmentInstantAsync`).
- **Paket Oluştur**: yalnız Hepsiburada, sipariş henüz kargoya verilmemişse.
- **Başka Kargo Firması İle Gönder**: yalnız Trendyol, paket kargoya verilmeden önce; ödeme bekleyen, iptal ya da iade
  sürecindeki siparişte çıkmaz (`order-page-helpers.tsx` › `canChangeOrderCargo`).
- **A4 Etiketi Yazdır / Sticker Etiketi Yazdır**: yalnız NEW, PROCESSING, READY_TO_SHIP ve paket varsa. Mikro ihracat
  siparişinde (ve ihracat durumu bilinmeyen siparişte) fatura kesilmeden etiket yazdırılamaz. Birden çok paketli siparişte satır, etiket ve takip
  numarası önce gönderilmeyi bekleyen paketindir; sonra ödeme bekleyen ve giden paketler, en son iptal edilen gelir (`InvoiceLabelPolicy.cs` › `InDisplayOrder`; Shopify'da kendi sırası geçerlidir). Değişim paketinin
  etiketi panelden basılmaz: tekli düğme çıkmaz, toplu **Etiketleri Yazdır** o satırları atlar; yazdırılabilir satırla birlikte seçildilerse kaç satır atladığını ipucunda yazar. Mikro ihracatta siparişin kendi faturası varken
  yerine yenisi açılmış kayda, hangi pakette olursa olsun, bakılmaz (`LabelInvoiceGate.cs` › `BlockReasonsAsync`).
  İlk yazdırma zamanı sunucuya kaydedilir ve her bilgisayarda "Yazdırıldı" görünür (`MarketplaceEndpoints.cs` › `label-printed`). iOS uygulamasında kayıt, yazdırma ekranı açılınca
  yapılır; açılamazsa etiket yazdırıldı sayılmaz (`OrderShippingModals.tsx` › `printLabel`). Etiket düzeni: Sistem Ayarları › Kargo Ayarları (7.3).
  Toplu baskıda yazı, tekli baskıdaki gibi kutusuna sığdırılır. Yine de sığmayan varsa pencere "Sığmayan Yazı" uyarısında siparişi ve bloğu yazar.
  Seçildikten sonra iptal edilen sipariş (ayrıntısı yazdırmadan önce yeniden okunur) "İptal Edildi, Etiketi Basılmaz" diye adıyla yazılır ve basılmaz;
  kısmen iptal edilen basılır (`OrderShippingModals.tsx` › `ShippingLabelBatchModal`); tek etiket penceresi de aynı uyarıyı verir ve **Yazdır** kapanır. İptal edilen sipariş seçim çubuğundaki sayıdan ve öteki toplu işlemlerden de çıkar.
- **Kargo Takip**: SHIPPED ya da UNDELIVERED siparişte, takip numarası varsa.
- **Kargoya Verildi Olarak İşaretle** / **İşareti Kaldır** (yalnız Sahip ve Yönetici; diğer rollerde görünmez, sunucu 403
  `PERMISSION_DENIED` verir): kargoya verildiği pazaryerinden okunamayan yeniden gönderimi elle kapatır. **Pazaryerine hiçbir şey
  gönderilmez**, stok ve fatura değişmez. Önce onay penceresi açılır. İşaretli satır **Kargoya Verildi (Elle)** yazar, Yeniden
  Gönderim sayısından ve "Kargoya Verilmeyenler" süzgecinden çıkar, **Yeniden Gönderimler** sekmesinde kalır; işaret kaldırılınca
  yeniden **Kargoya Verilmesi Bekleniyor** olur. Her ikisi denetim kaydı bırakır. İki tür satırda çıkar:
  - **Değişim** etiketli satır: Trendyol ya da Hepsiburada'nın değişim talebi (iptal edilmemiş, pazaryeri değişim paketini bildirmiş
    ya da değişim olarak kapanmış; 4.3). Pazaryeri kargoya verildiğini kendisi bildirdiyse (Trendyol'da takip linki;
    Hepsiburada'da siparişin tek değişim talebinin kargoya verilmiş değişim satırı) düğme çıkmaz ve sunucu reddeder
    (`EXCHANGE_RESEND_SHIP_MARK_NOT_ALLOWED`). Yalnız takip numarasının gelmesi kargoya verildi sayılmaz
    (`ReturnDecisionService.ReplacementShipped.cs` › `MarkReplacementShippedAsync`, `ExchangeResendRules`;
    denetim `RETURN_REPLACEMENT_MARKED_SHIPPED` / `RETURN_REPLACEMENT_SHIP_MARK_REMOVED`).
  - **Elle Eklendi** etiketli satır: dişliden elle eklenen yeniden gönderim. Ekleme ve **Kaldır** da yalnız Sahip ve Yönetici'nindir; sipariş
    numarası panelde bulunmalıdır, pazaryerine sorulmaz (`ManualResendService.cs` › `MarkShippedAsync`, `AddAsync`;
    denetim `MANUAL_RESEND_MARKED_SHIPPED` / `MANUAL_RESEND_SHIP_MARK_REMOVED`).
  Satır ikisine de giriyorsa önce değişimin işareti sunulur (`OrderReferenceRow.tsx` › `manualShipEntry`).
- **İptal Et** her zaman pasif: "Sipariş iptali pazar yerinin panelinden yapılır."
- **Fatura menüsü**: fatura bekleniyorsa "Fatura Oluştur", "Fatura Bilgileri", "Fatura Yükle" (Shopify'da
  "Fatura Oluştur" yoktur, Trendyol'da ancak bağlantının **Bu Bağlantıda Fatura Oluşturma** anahtarı açıksa vardır; "Fatura Yükle"
  dışarıda kesilen faturayı ekler ve bu anahtara bakmaz, yalnız iptal edilmiş siparişte pasiftir; Faturalar'daki kuralla aynı, `invoice-creation-availability.ts` ›
  `isInvoiceCreationActionVisible`. Shopify'da "Fatura Durumunu Değiştir" de vardır); fatura varsa "Faturayı Gör", "Fatura Bilgileri" ve "Fatura İptal Et". **Fatura İptal Et** panelde kesilmiş faturanın
  detayını (`/invoices/{id}`) açar; e-Arşiv iptali orada istenir (4.4). Panelde kesilmemiş faturada (`invoiceId` yok) pasiftir
  ve ipucu bunu söyler (`OrderReferenceRow.tsx` › `invoiceItems`).
- Boş alan metinleri: Paket No "Bekleniyor" (HB'de "Henüz paketlenmedi"); Takip No "Takip no bekleniyor".

## 4.3 İadeler
_Son doğrulama: 9 Aralık 2026._

**Durumlar** (`ReturnModels.cs` › `MarketplaceReturnStatus`; etiketler `status-labels.ts`):

| İç durum | Gelen ham durumlar | Ekranda |
|---|---|---|
| Requested | NEWREQUEST, takip linki olmayan CREATED | Talep Oluşturuldu |
| InTransit | takip linki olan CREATED | Taşımada |
| ActionRequired | WAITINGINACTION, AWAITINGACTION, AWAITINGPREAPPROVAL, Shopify REQUESTED, n11 REQUESTED/PENDING/PENDED/APPROVAL_WAITING | Aksiyon Bekliyor |
| Approved | ACCEPTED/APPROVED, Shopify OPEN | Onaylandı |
| Rejected | REJECTED, Shopify DECLINED | Reddedildi |
| Disputed | UNRESOLVED, INDISPUTE | İhtilaflı |
| Suspended | INANALYSIS, WAITINGFRAUDCHECK (Trendyol iadeyi kendisi inceliyor); Onayla/Reddet çıkmaz | Askıya Alındı |
| Completed | COMPLETED/REFUNDED, Shopify CLOSED | Tamamlandı |
| AwaitingShipment | müşteri iadeyi henüz göndermemiş | Kargo Bekliyor (`status-labels.ts` › `AWAITING_SHIPMENT`) |
| Unknown | tanınmayan her ham durum; Onayla/Reddet çıkmaz, sorun kaydı açılır | Bilinmiyor |
| (görünüm) | Trendyol'un reddettiği, sahibin elle işaretlediği değişim talebi (aşağıda) | **Değişim Onaylandı** |
| (görünüm) | Talebin satırlarından bir kısmı onaylanmış, bir kısmı reddedilmiş | **Kısmen Onaylandı** |

Trendyol durumu talebe değil her ürüne verir: talebin durumu, **iptal edilmemiş ilk ürününkidir**. Talepte bir ürün iptal edilip
diğerleri sürerse iade listede kalır ve kalan ürünler onaylanır ya da reddedilir; talep ancak bütün ürünleri iptalse iptal
sayılır (`ReturnModels.cs` › `ReturnLineStatusPolicy.ClaimWord`).

**Trendyol'un incelediği iade**: Trendyol bir iadeyi (onaylanmış ya da reddedilmiş olsa da) kendi kontrolüne alınca iade **Askıda
İadeler**'de düğmesiz durur, "Aksiyon Bekleyen" ve "Bekleyen İadeler" sayılarına girmez. Açık İade Takibi onu okumayı sürdürür;
Trendyol karar verince kendiliğinden Onaylanan'a ya da Reddedilen'e geçer, kararı sana bırakırsa Aksiyon Bekleyen'e döner. Talebin
başka bir ürünü senin kararını bekliyorsa talep Aksiyon Bekleyen'de kalır ve düğmeler yalnız o ürün içindir (`ReturnModels.cs` ›
`ReturnLineStatusPolicy.Resolve`).

**n11 "Talep Geldi"** (9 Ara 2026): n11'in `REQUESTED` ("İade Talebi Geldi") talebi satıcının cevabını bekler (n11 panelinde "Onay Bekleyenler";
Onayla, Ret Talebi Oluştur, Erteleme Talep Et). Talep **Aksiyon Bekleyen**'dedir
ve onay/ret düğmeleri çıkar. n11'in belgelerinde olmayan her durum kelimesi **Bilinmiyor** kalır (başka pazaryerinin tanıdık bir kelimesi
olsa bile n11'e ait işaretlenir, tanınmış sayılmaz) (`N11Returns.cs` › `CanonicalStatus`; `ReturnModels.cs` › `MarketplaceReturnStatus`).

"Kısmen Onaylandı" **iade talebinin** durumudur, faturanın değil. N11 ve Pazarama her ürün için ayrı talep açtığı için
kısmi onay sipariş düzeyinde de hesaplanır (`ReturnDecisionScope.cs` › `OrderReturnPartialApprovalPolicy`).

**İadeler sayfası** (`ReturnPages.tsx`):

- Sekmeler: Tüm İadeler, Talep Oluşturulan, Kargoya Verilen, Aksiyon Bekleyen, Onaylanan, Reddedilen, Analiz, İhtilaflı,
  Askıda İadeler (`ReturnPages.tsx` › `tabs`). Onaylanan = Approved, Completed, Kısmen Onaylandı, Değişim Onaylandı; Reddedilen = Rejected **ve
  iptal**; tanınmayan her durum "Analiz"e düşer.
- Kartlar: Aksiyon Bekleyen, Kargolanmayı Bekleyen Red, Bugün Onaylanan, Bugün Reddedilen ("bugün" İstanbul 00:00'dan). Hepsiburada'nın kendi panelinden onaylanıp parası, panel iadeyi onaylı görmeden ödenen iade
  Bugün Onaylanan'da yalnız onay günü kesinse sayılır: iade aynı İstanbul günü içinde hâlâ karar bekliyordu (Hepsiburada'nın kendi tarihi ya da son Açık İade Takibi okuması) ve aynı gün ödenmiş bulundu
  (`ReturnIngestionService.ReturnIngestion.cs` › `ApprovedOnReadDay`). Gün kesin değilse sayılmaz: Hepsiburada ödenmiş iadede onay tarihini vermez, ödeme tarihi de onay tarihi sayılmaz.
  Sunucunun vermediği rakam "—" yazar, 0 yazmaz (`ReturnPages.tsx` › `metricValue`).
  Onayladıktan sonra parası iade edilen (Tamamlandı) talep onaylandığı gün sayılmaya devam eder; panelin hiç onaylı okumadığı,
  doğrudan tamamlanmış gelen talebin onay tarihi bilinmez ve (Hepsiburada'da günü kesin olan dışında) sayılmaz (`ReturnIngestionService.ReturnIngestion.cs` › `NextReturnOutcomeFacts`).
- **Sıralama** (varsayılan "En Yeni İade Talebi"): Onaylanan sekmesindeki "En Yeni Onay" ve "En Eski Onay" onay tarihine göre dizer. Tarih paneldeki son
  başarılı onaydır; yoksa talebin pazaryerindeki son değişikliği. Değişim Onaylandı talep de böyle tarihlenir; onaylanmamış
  talepler iki yönde de sona gelir (`ReturnCardColumns.cs` › `ApprovedAt`).
- Tabloda ürün resmi Siparişler tablosundakiyle aynı **76 × 114** boyuttadır (`rr-components.css` › `--rr-thumb-w`). **Kargo** sütunu
  Pazarama iade kargo kodunu ön eksiz, çıplak gösterir (açıklaması üzerine gelince çıkar); sipariş hücresi adını korur
  (`ReturnPages.tsx` › `PAZARAMA_RETURN_CODE_HINT`). Pazarama iadelerinde "talep edildi" ile "depoya ulaştı" ayrılamaz (`.claude/skills/marketplace-docs/pazarama.md` › "Return progress").
- Genel Bakış'taki "Bekleyen İadeler" yalnız **Aksiyon Bekliyor** talepleri sayar.
- **Listeye girmeyenler**: pazaryerinin iptal ettiği talepler, etkin olmayan bağlantıların talepleri, Hepsiburada'nın iade
  geçmişi penceresinden eski Hepsiburada talepleri (`OrderQueueQueries.cs` › `OrderQueueQueries.ListedReturns`).
- **İade Senkronizasyonu** düğmesi Trendyol, Hepsiburada, N11, Pazarama, PttAVM ve Shopify bağlantılarını kapsar
  (`return-sync.ts` › `activeReturnSyncConnections`).
- **Zamanlanmış iade okuması** (varsayılan sıklıklar; kullanıcı 2.3'teki sınırlar içinde değiştirebilir;
  `ScheduleCadencePolicies.cs` › `ReturnCadencePolicy`, `ReturnRereadPolicy`, `PttAvmReturnReadPolicy`;
  `ScheduledOrderPollingCadencePolicy.cs` › `ForPlatform`):

  | Pazaryeri | İade Çekimi | Bir turda okunan | Ek okuma |
  |---|---|---|---|
  | Trendyol | 10 dk | son okumadan beri değişen talepler | Açık İade Takibi 30 dk; Güncel İade Kontrolü (son 24 saat) 1 sa; Geniş İade Kontrolü (son 90 gün) 1 gün |
  | Hepsiburada | 10 dk; webhook sağlıklıyken açık iade varsa 30 dk, yoksa 60 dk | en az son 2 gün; her saatin ilk turu 30 günün tamamı | Açık İade Takibi 30 dk |
  | N11, Pazarama | 10 dk | son 2 gün; 30 dk'da bir son 45 gün | — |
  | PttAVM | 10 dk | son 2 günün siparişlerindeki "iade" satırları; 6 saatte bir 3 ay | — |
  | Shopify | 10 dk | son okumadan beri değişen siparişlerin iadeleri | Siparişi panelde olmayan iadenin siparişi (iade son 3 ayda açıldıysa) |

  Hepsiburada'da webhook sağlıklıyken tablodaki 30/60 dk geçerlidir. Bunun dışında açık iade varken aralık 10 dakikada kalır. Açık iade yoksa ve 1 gündür yeni iade gelmediyse 20 dk'ya, 1 haftadır gelmediyse
  30 dk'ya uzar; 10 dakikadan sık okuma yoktur. Açık İade Takibi yalnız açık talep varken iş açar
  (`ScheduledJobProducer.cs` › `OpenReturnClaimsExistAsync`). Hepsiburada'da siparişi 30 günden eski olan (ya da tarihi bilinmeyen) ve panelde bulunmayan talep
  panele alınmaz; cevap bekleyebilecek durumdaysa bir sorun kaydıyla adı verilir, Hepsiburada onu sonuçlanmış (kabul, ret, para iadesi, iptal)
  listeleyince kayıt kapanır; değişimle kapanan talebin kaydı, yeni ürün gönderileceği için açık kalır (`HepsiburadaReturnHistoryPolicy` › `ImportsClaim`, `IsSettled`). Test ortamı bağlantısı da en sık 10 dakikada bir okunur.

**Karar: onay ve ret**

- **Kapsam**: Trendyol'da satır bazında; Hepsiburada ve Shopify'da talep bütün olarak (satır seçmek reddedilir)
  (`ReturnDecisionScope.cs` › `ReturnDecisionScope`).
- Düğmeler: **Onayla** ve **Reddet**; Hepsiburada ön onay aşamasında ayrıca **İnceleme İçin Geri Gönder**. Gönder düğmesi
  "İadeyi Onayla", "Ret Kararını Gönder" ya da "İnceleme Talebi Oluştur" yazar; önce özet penceresi açılır. Uyarı:
  "Gönderilen ret geri alınamaz".
- **Ret formu**: ret nedeni pazaryerinin kendi listesinden; açıklama zorunlu, en çok 500 karakter.
- **Kanıt** ("Kanıt (PDF/JPEG/PNG, En Fazla 10 MiB)"): Hepsiburada ve N11'de istenmez; diğerlerinde ret nedeni kanıt
  istiyorsa en az bir dosya şart. Neden listesi okunamazsa yalnız Trendyol'un 1651, 451, 2101 nedenleri kanıtsız geçer. Dosya yüklenirken gönder düğmesi "Yükleniyor…" yazar ve kapalıdır.
  Pazarama: en çok 3 fotoğraf; 10 ve 11 dışındaki nedenler fotoğraf ister. Yüklenen her dosya adıyla görünür ve adına basılarak kaldırılır; yalnız kalanlar gönderilir.
  Bir firmanın son 24 saatte yükleyip hiçbir iade kararıyla göndermediği kanıtlar en çok 1 GB olabilir; sunucunun diskinde 5 GB'tan az boş yer
  kalacaksa da yeni kanıt alınmaz. Yükleme nedenini yazar, karara bağlanmış kanıt sayılmaz (`ReturnEvidenceStore.cs` › `RefusalAsync`).
- **Sonucu belli olmayan karar**: pazaryerinin yanıtı kesinleşmediyse bildirim "Doğrulanıyor" der, pencere kapanır ve panel sonucu kendisi okur; hiç cevap gelmediyse, sunucunun süresi yetmediyse ya da önceki karar daha sonuçlanmadıysa "Sonucu Bilinmiyor" der.
  "İletilemedi" yalnız kesin rette yazar (`return-decision-outcome.ts` › `openDecisionEnding`).
- **N11 reddi**: 41 numaralı neden ("İade Ürün Mağazaya Ulaşmadı") dışında "Geri Gönderim Kargo Firması" ve "Geri Gönderim
  Takip Numarası" zorunlu.
- **Gönderimi engelleyenler**: dış yazma ana anahtarı kapalı (`EXTERNAL_WRITES_DISABLED`); **İade Kararları** izni kapalı;
  Hepsiburada'da iade yazma yeteneği doğrulanmamış; Hepsiburada'nın "MissingInvoice" nedenli talebi; aynı satırlar için
  önceki karar sonuçlanmamış (`RETURN_DECISION_IN_PROGRESS`) (`ReturnDecisionService.Decisions.cs`).
- **Sonucu doğrulanamayan karar**: pazaryerinin cevabı belirsiz kalır ve doğrulama da kesinleştiremezse Onayla ve Reddet yeniden
  açılır; iadede "Önceki Karar Doğrulanamadı" uyarısı kararın türünü ve gönderildiği zamanı yazar, Sorunlar'da
  `EXTERNAL_EFFECT_UNRESOLVED` açılır. Gönderildikten iki dakika sonra uygulanmamış görünen karar (`EXTERNAL_EFFECT_NOT_APPLIED`) da
  aynı uyarıyı verir: onay sonradan görünebilir. Uyarı, aynı ürünlere yeni karar verilince ya da ürün artık karar beklemeyince kalkar
  (`ReturnDecisionService.Decisions.cs` › `UnresolvedDecisionAsync`).
- **Toplu karar** ("Toplu İade Onayı" / "Toplu İade Reddi"): yalnız Aksiyon Bekleyen sekmesinden; **en çok 50 iade** seçilebilir (fazlasında düğmeler kapanır ve kaç iadenin seçimi
  kaldırılacağı yazılır; `return-bulk-approve.ts` › `bulkDecisionLimit`); Hepsiburada ön onay talepleri girmez; toplu retde tek pazaryeri seçilmeli; kanıt isteyen nedenler listelenmez (kalmazsa "Bu iadeleri tek tek
  reddedin"); her talep ayrı istek. Bir iade seçilince çubukta **Sayfadakileri Seç** durur (telefonda tablo başlığındaki kutu yoktur). Seçili bir iadenin ayrıntısı okunamazsa toplu onay gönderilmez; pencere hangi iade olduğunu yazar ve **Yeniden Dene** sunar.
  Pencereyi **Vazgeç** ile ya da çarpıdan kapatmak seçimi bozmaz; seçim ancak karar gönderilince boşalır.

**Stoğa geri alma** — iki ayrı yol:

1. **Onay penceresi**: ürün başına **Stoğa Ekle** anahtarı ve adet seçimi; pencere "Stoğa Eklenecek: +N adet" yazar (üstte tüm ürünler için **Tümünü Stoğa Ekle**). Ekleme **bekletilir**: pazaryeri onayı
   kesinleşince uygulanır, talep reddedilir ya da iptal olursa düşer
   (`ReturnPendingStock.cs` › `ReturnPendingStock.SettleAsync`). Adet tam sayı olmalıdır; yarım adet pazaryerine bir şey gönderilmeden reddedilir. Onayın yanıtı gelmez ve iade iki dakika sonra hâlâ bekliyor
   görünürse karar "uygulanmamış görünüyor" diye kapanır ve yeniden karar verilebilir; seçim yine bekler: iade sonradan
   onaylı okunursa karar başarılıya döner ve stok eklenir, aynı satırlar için yeni karar verildiyse yeni kararın seçimi
   geçerlidir; reddedilen ya da gönderilemeyen yeni karar eskisinin yerini almaz; yeni kararın sonucu belli olana kadar eski seçim bekler,
   bir satırın adedi iki karardan birden stoğa eklenmez (`ReturnNotAppliedDecisions.cs` › `ReturnNotAppliedDecisions`). Ürün yerel stok kaydıyla eşleşmiyorsa "Yerel stok kaydıyla eşleşmiyor." uyarısı çıkar.
2. **İade detayında stok kabulü** ("İade Paketi Ürünleri ve Stok Kabulü"): **Satılabilir — Stoğa Ekle** eldeki stoğu
   artırır (`RETURN_PASS`); **Karantina — Stoğa Ekleme**, **Hasarlı — Stoğa Ekleme**, **Teslim Alınmadı** yalnız kayıt
   tutar. Detaydaki "Stok otomatik artmaz…" uyarısı bu yol içindir.

Koşullar: stok yalnız onaylanmış satıra (ve **Değişim Onaylandı** işaretli talebe) eklenir; toplam iade adedini aşamaz; konum her zaman ana depo (`MAIN`), kayıt yoksa
`INVENTORY_MAPPING_REQUIRED` (`ReturnDecisionService.Disposition.cs` › `ApplyDispositionAsync`). Stoğa eklenen adet pazaryerine yalnız otomatik stok
yazması açıksa gider.

**Stoğa eklenen iadeyi pazaryeri sonradan reddeder ya da iptal ederse** eklenen adet kendiliğinden düşülmez; `RETURN_RESTOCKED_LINE_REJECTED`
sorunu iade numarasını, stok kodunu ve adedi yazar ve stoğun kontrol edilmesini ister. Ürünün kendi durumuna bakılır; pazaryeri ürünlere
durum vermiyorsa (Hepsiburada, Shopify) talebin durumuna. Kapatılan sorun aynı ret için yeniden açılmaz; ürün yeniden onaylı okunursa
kendiliğinden kapanır (`ReturnIngestionService.ReturnIngestion.cs` › `NoteRestockOfTurnedDownLineAsync`). Talebin tamamı iptal edilirse
yalnız aşağıdaki `RETURN_CLAIM_CANCELLED_WITH_HISTORY` açılır.

**Kısmi iade, değişim, Hepsiburada para iadesi**

- **Açık talep onaylanana kadar iade sayılmaz** (`OrderLineReturnPolicy.cs` › `OrderLineReturnPolicy`). **Hepsiburada'da değişim iade sayılmaz**; değişim talebi yalnız para iadesiyle
  (`REFUNDED`) kapanırsa iade sayılır. Trendyol'da kabul edilen değişim talebi para iadesi olabileceği için iade sayılır
  (`ReturnModels.cs` › `ReturnCustomerRequestPolicy.CountsAsReturn`).
- **Trendyol değişim talebi panelden onaylanmaz**: değişim Trendyol satıcı panelinde "Değişim Yap" ile yapılır; panelde onay yerine pasif
  **Değişim Trendyol Panelinde** durur, sunucu da onayı reddeder (`TRENDYOL_EXCHANGE_APPROVE_IN_SELLER_PANEL`). Ret gönderilebilir
  (`ReturnModels.cs` › `ReturnCustomerRequestPolicy.ApprovalBlocked`).
- **Değişim Onaylandı Olarak İşaretle** (İadeler › satırın İşlemler menüsü; yalnız Sahip ve Yönetici, diğer rollerde görünmez, sunucu 403
  `PERMISSION_DENIED` verir): Trendyol, satıcı panelinde yapılan değişimi "Reddedildi" bildirir ve değişim olduğunu söylemez; bu işaret
  onu panelde düzeltir. **Trendyol'a hiçbir şey gönderilmez.**
  - Yalnız Trendyol'un **Reddedildi** bildirdiği, nasıl kapandığı bilinmeyen değişim talebinde çıkar; başka talep reddedilir
    (`RETURN_EXCHANGE_MARK_NOT_ALLOWED`; `ReturnModels.cs` › `ReturnCustomerRequestPolicy.ManualExchangeMarkAllowed`).
  - Talebin iç durumu Reddedildi kalır; ekranda **Değişim Onaylandı** yazar ve Reddedilen'den Onaylanan sekmesine geçer. İade sayılmaz.
    İade detayında stok kabulü açılır, sipariş **Yeniden Gönderimler**'e **Değişim** etiketiyle girer (4.2).
  - **İşareti Kaldır** talebi Trendyol'un bildirdiği hâle döndürür. Trendyol talebi sonradan reddedilmiş göstermezse okuma işareti kendisi
    kaldırır ve `RETURN_EXCHANGE_MARK_LAPSED` sorununu açar (`ReturnIngestionService.ReturnIngestion.cs` › `ApplyReadToStoredClaimAsync`).
    Trendyol iadeyi kendi kontrolüne aldıysa (Askıda İadeler) işaretler durur; ne olacağına Trendyol'un sonucu gelince bakılır.
    Trendyol değişim paketini bildirmemişse iki yolda da elle konmuş **Kargoya Verildi** işareti birlikte kalkar.
  - Denetim kaydı: `RETURN_EXCHANGE_MARKED_APPROVED` / `RETURN_EXCHANGE_MARK_REMOVED`
    (`ReturnDecisionService.ExchangeMark.cs` › `MarkExchangeApprovedAsync`; `ReturnExchangeMarkDialog.tsx` › `ReturnExchangeMarkDialog`).
- **Hepsiburada'da "Para İadesi / Değişim" kararı gerekir**: müşteri para iadesi istemişse seçim sunulmaz, "Müşteri İsteği: Para İadesi"
  yazar ve talep para iadesi olarak onaylanır; değişim ya da bilinmeyen istekte seçim kalır, müşterinin isteği talepten okunup ön seçilir; bilinmiyorsa
  "Müşteri isteği bilinmiyor; göndermeden önce seçin." (`ReturnFinalizedWithChoice.tsx` › `ReturnFinalizedWithChoice`).
- **Değişimle kapanan Hepsiburada talebi**: daha önce iletilmiş **aynı fatura linki** Hepsiburada'ya kendiliğinden yeniden
  gönderilir; yeni fatura kesilmez, E-Faturam'a gidilmez. Paket kesin bilinmiyorsa ya da fatura iletim anahtarı kapalıysa
  hiçbir şey gönderilmez, kayıt bırakılır (`HepsiburadaExchangeInvoiceResend.cs` › `HepsiburadaExchangeInvoiceResend`).
  Hepsiburada'nın belgesine göre faturası olan pakete gönderilen link reddedilir (409, "Pakete ait fatura eklenmiş"); bu ret canlıda doğrulanmadı.
  Hepsiburada reddederse ya da denemeler biterse iş İşlem Takibi › İşler'de açık kalır; iş **Manuel Yeniden Dene**
  ile yeniden gönderilebilir, başarılı gönderim işi ve kaydı kapatır (`InvoiceDueScan.cs` › `CloseDeliveryJobsSettledElsewhere`).
  Reddedilen, sonucu alınamayan ya da paketi bilinmeyen gönderim Sorunlar'da sayılan **Yeniden Gönderilemeyen Fatura** türündedir, yaşından
  kapanmaz; zil kayıt başına bir kez çalar (iş kendisi yeniden deniyorsa ancak denemeler bitince). İletim anahtarının kapalı olması sizin
  ayarınızdır: sorun sayılmaz, zil çalmaz, notu "Diğer (Sayılmaz)" türünde kalır. Link gönderilince ya da yeniden sıraya alınınca kayıtla birlikte
  bildirim de kapanır. İş yeniden denendiğinde talep değişimle kapanmış görünmüyorsa, fatura iptal sürecindeyse ya da sipariş tümden iptalse
  link gönderilmez, kayıt ve bildirim "Artık Gerekmiyor" diye kapanır (`MarketplaceInvoiceDelivery.cs` › `NoLongerDueAsync`;
  `ExchangeInvoiceResendNotices.cs` › `ExchangeInvoiceResendNotices`; 6. bölüm, Sorunlar).
- **İade Senkronizasyonu** (sayfanın sağ üstü): her etkin mağaza için iadelerin tam okumasını sıraya alır. Mağazanın zamanlanmış iade okuması
  sürüyorsa bu tam okuma onun ardına ayrı iş olarak girer; aynı düğmeye yeniden basılırsa sıradaki iş geçerlidir, ikincisi açılmaz
  (`SalesJobService.Jobs.cs` › `EnqueueReturnSyncAsync`).
- **Pazaryeri talebi iptal ederse**: karar, kanıt ya da stok hareketi yoksa kayıt silinir; varsa "iptal" olarak saklanır ve
  `RETURN_CLAIM_CANCELLED_WITH_HISTORY` sorunu açılır ("…Stoğa eklenen adetleri kontrol edin."); kapatılan sorun yeniden
  açılmaz (`CancelledReturnClaimCleanup.cs` › `RemoveOrRetainAsync`).
- **İade etiketi**: yalnız reddedilmiş talepte ve müşteriye geri gönderim paketi yoksa (`return-label-visibility.ts` › `canPrintReturnLabel`).
- Pazaryerine özel: N11 her talep tek ürün; Pazarama'da "incelemeye gönder" yok; **PttAVM'de
  iade servisi yok**, panelden karar gönderilemez.

## 4.4 Faturalar
_Son doğrulama: 9 Aralık 2026._

**Temel kural: panel kendiliğinden fatura kesmez.**

- Fatura politikası `AutoSubmit = false`, tetikleyici "elle onaylandı" yazılır (`InvoiceLineResolver.cs` › `ManualPackagePolicy`).
- Faturalar sayfasının sipariş ayrıntısında pazaryerinin KDV oranını bildirmediği satır "KDV %0" değil **KDV bilinmiyor** yazar (`InvoiceWorkspacePageRows.cs` › `InvoiceWorkspaceLineView`).
- Önizlemenin **Sayın** kutusu kişi alıcıda **Ad** ve **Soyad**'ı faturaya gittiği gibi ayrı iki satırda, şirkette unvanı tek satırda gösterir
  (`InvoiceDraftDocument.tsx` › `DraftParties`).
- Önizleme açıkken sipariş ya da fatura verisi değişirse onay reddedilir ve önizleme yenilenir; pazaryerinin yalnız yeniden okunup aynı bulunması
  değişiklik sayılmaz (`InvoiceWorkspaceWorkflow.cs` › `PreviewDigest`).
- **İnternet Satış Bilgilerini Doldur** seçeneği, E-Faturam'a ulaşmadan durmuş faturanın yeniden onayında da yeni faturadaki gibi denetlenir: bilgi
  doldurulamıyorsa kapanır ve nedeni yazılır (`InvoiceWorkspaceWorkflow.cs` › `InternetSalesInfoBlockedReason`).
- Kesim iki düğmeden başlar, ikisi de yalnız Sahip ve Yönetici içindir: önizlemedeki **Onayla ve Faturayı Kes** (çoklu:
  "Onayla ve Faturayı Kes (n)"; onay yalnız kesilmiş faturaları iletecekse düğme **Platforma İletimi Başlat** olur; `InvoiceWorkspacePreviewModal.tsx` › `InvoiceWorkspacePreviewModal`) ve fatura detayındaki
  **E-Faturam'a Gönder** (`invoice-copy.ts` › `invoiceDetailActionLabel`; `submit-jobs` ucu). İkincisi yazma kapıları açıkken
  hazır (Ready) faturada ya da sağlayıcıya ulaşmadan durmuş, yeniden gönderilebilen faturada görünür
  (`InvoiceJobCommands.cs` › `AllowedActions`; `InvoiceDeliveryPolicies.cs` › `CanRetryPreProviderFailure`).
  Bekleyen gönderimi iptal edilen fatura (İşlem Takibi'nde **İptal Et** ya da Veri sayfasında İşlem Takibi'nin silinmesi) E-Faturam'a hiç gitmediyse
  böyle bir faturadır: nedeni "Bekleyen gönderim iptal edildi; E-Faturam’a hiçbir şey gitmedi." yazar, sahibi **Tekrar Dene** ile yeniden gönderir, panel kendiliğinden
  göndermez. Gitmiş olabilecek fatura bu yola girmez (`WithdrawnInvoiceSubmits.cs` › `WithdrawnInvoiceSubmits`).
  Fatura gönderme ucu (`submit-jobs`) role ve faturanın sürümüne bakar, isteğin onay alanını aramaz. Sunucu açık onayı iki işte arar:
  canlı sağlayıcıda **e-Arşiv iptali** (onaysız istek "Dış mali işlem için açık onay zorunludur." ile reddedilir;
  `InvoicingEndpoints.cs` › `MapInvoices`, `EnqueueProtected`) ve her ortamda pazaryerinden **fatura linkini kaldırma**
  (`InvoicingEndpoints.cs` › `/marketplace-link-revocations/`). Fatura detayı ise canlı sağlayıcıda gönderme, iletme ve iptal düğmelerini
  "Bu dış mali işlemi açıkça onaylıyorum." kutusu işaretlenene kadar kapalı tutar (`invoicing/pages.tsx` › `InvoiceDetailPage`).
- Yarım saatlik **Fatura Süresi Taraması** (`INVOICE_DUE_SCAN`) fatura **kesmez**: vadesi geçen faturaya uyarı açar (fatura kesilince
  ya da iptal olunca sonraki taramada kapatır, süresi hâlâ geçikse yeniden açar),
  düzeltme gerekenleri işaretler, kesilmiş faturaların iletim tekrarlarını kuyruğa alır
  (`InvoiceDueScan.cs` › `ScanDue`).
- **Kendiliğinden olanlar** (yeni mali belge üretmez):
  1. **Kesilmiş faturanın linkinin pazaryerine iletimi** (2 Kas kararı; `InvoiceMarketplaceAutoDeliveryPolicy.cs` › `InvoiceMarketplaceAutoDeliveryPolicy`).
     Şartlar: link hazır, genel ve fatura yazma anahtarları açık, bağlantı aktif ve canlı ortamda, bağlantıda dış yazma açık.
     Hiç kuyruğa alınmamış iletim yalnız kesimden sonraki 14 gün içinde kendiliğinden kurtarılır.
  2. **İletimin otomatik yeniden denenmesi**: 15 dk, 1 sa, 6 sa, 24 sa; en çok 5 deneme; 14 günlük pencere. Pazaryerinin
     **reddettiği** iletim otomatik denenmez (`InvoiceDeliveryAutoRetryPolicy.cs` › `InvoiceDeliveryAutoRetryPolicy`).
     Çok paketli siparişte ilk paketin doğrulanması beklenirken sırası gelmeyen paket, doğrulama gelince aynı sınırlarla kendi işini alır;
     kesimden 14 gün geçtiyse gönderilmez, fatura incelemeye düşer. Son iletimi reddedilen paket sahibin **Tekrar Gönder**'ini bekler (`InvoiceDueScan.cs` › `QueueMissedPackages`).
  3. Hepsiburada değişiminde aynı linkin yeniden iletimi (4.3).
- Bu yüzden iki kelime ayrı kullanılır: **fatura kesimi** (E-Faturam'da mali belge; hep sahip onayıyla) ve **fatura
  iletimi** (kesilmiş faturanın linkini pazaryerine bildirmek; otomatik).

**Faturalar sayfası** (`invoicing/pages.tsx` › `InvoicesPage`):

- Sekmeler: **Tümü** (iptal edilmiş paketler dışında her şey; onlar yalnız İptaller'de), **Fatura Bekleyen** (fatura
  oluşturulabilir olanlar ve reddedilen, belirsiz, kontrol bekleyen, pazaryerine aktarılamayan ya da inceleme gereken
  faturalar; pazaryerinde fatura görülmüş ya da elle "Faturası Yüklendi" işaretlenmiş olanlar çıkmaz), **Faturalandırılmışlar**,
  **Süresi Yaklaşanlar** (fatura bekleyen ve teslimin üzerinden **4 gün** geçmiş paketler; son kesim tarihi teslim + **7
  gün**), **İncelenecekler** (sahibin gözüne ihtiyaç duyan her satır; sahip işlediği satırı "Çözüldü Olarak İşaretle" ile
  işaretler, bu yalnız bir işarettir), **İptaller** (bütün ürünleri iptal edilmiş siparişler, faturalı ya da faturasız) ve **İadeler** (faturası olup iade
  adedi olan siparişler ve sahibin elle taşıdıkları). Faturasız tamamen iade edilmiş sipariş Fatura Bekleyen'de "Tam İptal" etiketiyle kalır.
  (`InvoiceWorkspaceReader.cs` › `MatchesWorkspaceTab`; `DashboardModels.cs` › `DashboardMetricPolicy`;
  `InvoiceNoInvoiceDuePolicy.cs` › `InvoiceNoInvoiceDuePolicy`; `InvoiceReviewContracts.cs` › `InvoiceReviewPolicy`)
- **Fatura Takibi kapalı mağaza** (bağlantının Faturalama bölümü, 2.2): faturasız siparişleri Fatura Bekleyen ve Süresi Yaklaşanlar'da
  listelenmez; menüdeki Faturalar rozetine, bu sayfanın ve ana sayfanın sayılarına, raporlardaki Faturasız sayısına girmez. Tümü'nde kalır ve
  her ekranda **Fatura Panel Dışında** okunur; elle "Fatura Bekliyor" seçilmiş sipariş de anahtar kapalıyken böyle okunur. Faturası olan
  sipariş (reddedilen, iletilemeyen ve incelenecek olan da) ve "Fatura Yükle" ile faturası yüklenen sipariş (iletimi sonuçlanmamış ya da
  başarısız olsa da) anahtara bakmaz: her zamanki sekmesinde ve durumuyla durur (`PanelUploadedInvoices.cs` › `OrderIds`). Kural tektir
  (`MarketplaceInvoiceTrackingPolicy.cs` › `IsTracked`): Faturalar ve sayıları onu bağlantıları okurken alır (`InvoiceWorkspaceReader.cs` › `ReadWorkspaceConnectionsAsync`), siparişler, iadeler ve raporlar
  `InvoiceLabelPolicy.cs` › `ForTracking` ile uygular.
- **Sıralama** sunucuda yapılır (varsayılan "En Yeni Faturalar"; son seçim tarayıcıda saklanır). İadeler sekmesinde ayrıca
  "En Yeni İade Onayları" / "En Eski İade Onayları" vardır (sahip, 9 Ara 2026): satır, siparişin onaylanmış ya da tamamlanmış
  iade taleplerinin en son onay tarihiyle (İadeler sayfasının "En Yeni Onay" tarihi) sıralanır; onayı olmayan satırlar iki
  yönde de sona gelir, tarih uydurulmaz. Başka sekmeye geçince o sekme varsayılan sırayla açılır. (`InvoiceWorkspaceReader.cs`
  › `OrderWorkspacePoolAsync`; `InvoiceSortSelect.tsx` › `invoiceSortOptionsFor`)
- Liste yenilenemezse okunmuş paketler ekranda kalır; listenin üstünde "Liste yenilenemedi" yazısı ve **Tekrar Dene** çıkar; hata kutusu ancak hiçbir liste
  okunamamışsa çıkar.
- Toplu işlemler: "Toplu Fatura Oluştur (n)", "Fatura Durumunu Güncelle (n)" (Shopify siparişleri), İncelenecekler'de "Çözüldü Olarak İşaretle (n)" ve "İşareti Kaldır (n)".
- **Fatura rozetleri** (`status-labels.ts` › `invoiceStatusLabel`): Fatura Bekliyor · Faturası Mevcut · Fatura İletiliyor · Fatura
  İletilemedi · Fatura İşleniyor (Otomatik Yeniden Denenecek) · Fatura Sonucu Belirsiz (kesim sonucu bilinmiyor) · E-Faturam Cevap Bekleniyor · İncelenecek / İnceleme
  Gerekli · Fatura Düzeltme Gerekli · İade Edildi, Fatura Kesilmez · İptal Edildi · Alıcı Reddetti · Fatura Oluşturulamadı · Fatura İptal · Fatura Panel Dışında (Fatura Takibi kapalı mağazanın faturasız siparişi). Mikro ihracatta
  "Fatura" yerine "İhracat Faturası" yazılır (`status-labels.ts` › `invoiceStatusDisplayLabel`). Pazaryerine ulaşmış ama sahibin
  incelemesini bekleyen fatura Siparişler'de de Faturalar'da da **İnceleme Gerekli** okunur, "Faturası Mevcut" değil; fatura numarası
  satırda kalır, elle işaretlenen durum önce gelir (`InvoiceLabelPolicy.cs` › `IssuedInvoiceNeedsReview`,
  `InvoiceWorkspaceLabels.cs` › `WorkspaceInvoiceStatus`).
  Siparişler'in İnceleme Gerekli, Fatura Oluşturulamadı, Fatura İptal, Fatura Sonucu Belirsiz, Fatura İşleniyor ve Fatura İletilemedi
  süzgeçleri satırdaki faturaya bakar: siparişin kendi
  faturası varken yerine yenisi açılmış kayıt, hangi pakette olursa olsun, ne satırda görünür ne sayılır (`OrderQueryService.OrderList.cs` › `ApplyInvoiceFilter`).
- **Fatura durumları** (iç): Draft, Validating, ValidationFailed, Ready, Submitting, UnknownResult, Submitted, Accepted,
  Rejected, MarketplacePending, MarketplaceFailed, Completed, CancellationPending, Cancelled, CancellationRejected,
  AdjustmentRequired, ManualReview, CancelledLocal (`InvoiceModels.cs` › `InvoiceStatus`). ManualReview'dan çıkış yalnız sahibin
  eylemiyle olur: yeniden gönderim ya da kesilmiş e-Arşiv faturanın iptali (`InvoiceModels.cs` › `InvoiceStateMachine`).
- **E-Faturam durum kodları**: 10, 20, 30, 40, 50, 100, 200 → bekliyor; 205 → kabul; 29, 105, 405 → ret; 305 → iptal;
  diğer her kod → inceleme (`TrendyolEFaturamStatusCatalog.cs` › `TrendyolEFaturamStatusCatalog`).
- **"Onayla ve Faturayı Kes"in cevabı** her faturanın gerçek durumunu söyler (16 Ara 2026; `InvoiceInlineRunner.cs` › `DescribeAsync`;
  `invoice-bulk-outcome.ts` › `openInvoiceNotices`): **sırada** ("sıraya alındı; arka planda kesilecek"), **gönderilemedi, yeniden denenecek**
  ("henüz gönderilmedi; otomatik olarak yeniden denenecek"), **E-Faturam'da** ("E-Faturam'a gönderildi; sonucu bekleniyor"), **sonucu açık**
  ("kesilmiş olabilir; sonucu henüz bilinmiyor ve kontrol ediliyor. Kontrol bitmeden yeniden kesilmez"), **durumu tanınmadı**
  (E-Faturam panelin tanımadığı bir durum bildirdi: "sonucu bilinmiyor", kesildi ya da kesilemedi sayılmaz, incelemenizi bekler), **kesildi** (iletiliyor ya da
  iletilemedi), **kesilemedi** ("oluşturulamadı: neden"). İstek E-Faturam'a gitmiş olabilecekse "oluşturulamadı" denmez: veritabanı o sırada
  erişilemezse, süre dolarsa ya da sunucu cevap vermezse de öyle (`invoice-bulk-outcome.ts` › `confirmOutcomeUnknown`). İş, kirası
  dolunca Worker'da sürer ve faturayı kendi kimliğiyle okur; ikinci kez göndermez. Cevabı kaybolan ve kimliğiyle okunan faturada satır ve
  ayrıntı "kontrol bitmeden yeniden kesmeyin" der; yalnız kimliği saklanmamış eski kayıt portala yönlendirir
  (`InvoiceSubmissionOutcomePolicy.cs` › `IsBeingRead`). Toplu kesimde faturalar E-Faturam'a teker teker gider: biri gönderilirken
  ötekiler sırada bekler, bu bekleme hata ya da deneme sayılmaz (`InvoiceJobCommands.cs` › `InvoiceJobLockGroup`). Toplu kesimde her sipariş kendi sonucunu alır: biri o sırada başka bir işlemle
  çakışırsa yalnız o sipariş "bu onayla fatura kesilmedi" diye adıyla yazılır, ötekiler kesilir ve özet "Toplu Fatura Kısmen Kesildi" der
  (`InvoiceWorkspaceWorkflow.cs` › `ConfirmOneAsync`).
- **Onay yalnız kendi siparişinin faturasını sıraya alır**: siparişin taslak anahtarı altında başka bir siparişin taslağı bulunursa tutar
  aynı olsa da hiçbir şey gönderilmez, satır "bu istek anahtarı başka bir siparişin faturası için kullanılmış" der
  (`InvoiceDraftService.cs` › `ReplayAsync`).

**e-Arşiv mi e-Fatura mı** (`EInvoiceRecipientPolicy.cs` › `EInvoiceRecipientPolicy`; `EInvoiceRecipientResolver.cs` › `ResolveAsync`):

- Bireysel alıcıya sorgusuz **e-Arşiv** kesilir. Kurumsal alıcıda ya da pazaryeri alıcıyı mükellef bildirdiyse **mükellef
  sorgusu** yapılır.
- Mükellef → **e-Fatura** (posta kutusu etiketi seçilir; seçilemezse `EINVOICE_TARGET_ALIAS_UNRESOLVED`). Mükellef değil →
  e-Arşiv (pazaryeri mükellef demişse çelişki: `EINVOICE_TAXPAYER_CONFLICT`). **Bilinmiyor ya da sorgu başarısız → fatura
  durur** ("Türü bilinmeyen fatura kesilmedi…", `EINVOICE_RECIPIENT_REVIEW_REQUIRED`). "Mükellef değil" iki yanıttan çıkar:
  sağlayıcının belgelenmiş "bulunamadı" yanıtı, ya da sorgunun yanıt verip bu kimlik için yaşayan hiçbir satır göstermemesi (boş liste ya da
  yalnız silinmiş satırlar; sahip kararı, 25 Ara 2026). O zaman e-Arşiv siparişteki VKN/T.C. kimlik numarasına kesilir (fatura `11111111111`'e kesilecekse durur), önizleme
  "e-Fatura Mükellefi Değil" yazar. Yaşayan satır var ama fatura alıcı etiketi yoksa (yalnız irsaliye, yalnız gönderici) ya da başka kimliğin
  satırı geldiyse fatura yine durur (`TrendyolEFaturamJsonMapper.cs` › `TaxPayers`).
- Sorgu sonucu 24 saat saklanır ("bilinmiyor" saklanmaz); fatura kesen istek her zaman taze sorgu yapar; kayıtlı tür
  uyuşmazsa `EINVOICE_TAXPAYER_STATUS_CHANGED`.
- Diğer engeller: mikro ihracat ya da TRY dışı para (`INVOICE_EXPORT_FLOW_REQUIRED`), mikro ihracat mı yurt içi mi
  olduğu belli olmayan sipariş (`INVOICE_MICRO_EXPORT_UNKNOWN`, gerekçesiyle), okunamayan ürün satırı
  (`ORDER_LINE_UNREADABLE`), tamamen iade edilmiş sipariş ve ürünleri iptal görünürken paketi iptal olmayan sipariş (yalnız sahibin "Bu
  Sipariş İçin Fatura Gerekmiyor" uyarısında **Yine de Kes** demesiyle kesilir; `InvoiceNoInvoiceDuePolicy.cs` › `InvoiceNoInvoiceDuePolicy`).
- **Bütün paketleri iptal edilmiş siparişe hiç fatura kesilmez.** Uyarıda **Yine de Kes** yoktur, "İptal edilen siparişe fatura kesilmez"
  yazar; sunucu da tek, toplu ve yeniden gönderimde reddeder. Toplu seçimde listede "fatura kesilmez" yazar ve **Fatura Kesilmeyecekler Hariç Kes**
  yalnız böyle siparişleri dışarıda bırakır. Bölünen paketin yenisi henüz okunmadıysa ya da pazaryeri paketi iptal
  göstermiyorsa bu kural uygulanmaz, uyarı eskisi gibi sorar (`InvoiceNoInvoiceDueReader.cs` › `EveryPackageCancelledAsync`).
- **Son kontrol** (sağlayıcıya gitmeden hemen önce; `InvoicePreIssueCheck.cs` › `InvoicePreIssueCheck`): sipariş ya da paket iptal, iade,
  teslim edilmemiş ya da ödeme bekliyor; KDV bilinmiyor ya da uyuşmuyor; satır, adet, fiyat, toplam ya da **alıcı** (tür, ad, vergi ya da T.C. kimlik
  numarası, vergi dairesi, adres, e-posta, telefon; faturaya yazılacak hâliyle) onaylanandan farklıysa kesim durur
  ve **yeniden sahip onayı** istenir. Panel kalan tutarla kendi başına fatura kesmez. Denetim her kesim yolunda aynıdır: ilk kesim, otomatik
  yeniden deneme, fatura detayındaki **E-Faturam'a Gönder** ve İşlem Takibi'ndeki yeniden deneme.
- **Alıcının ülkesi**: adreste ülke kodu varsa odur; adres Türkiye diyorsa ya da ülke yazmıyorsa Türkiye. Shopify ülkeyi yalnız adıyla bildirir;
  adres başka bir ülke adı taşıyorsa fatura Türkiye yazılarak kesilmez: önizleme onaylatmaz ve nedenini söyler, taslak denetimi ve kesim de durur
  (`EFATURAM_RECIPIENT_COUNTRY_UNKNOWN`; `TrendyolEFaturamRecipientReader.cs` › `CountryCode`; `EInvoiceRecipientResolver.cs` › `Subject`).
- **İnternet satış bilgisindeki ödeme** (Shopify): hediye kartı ve mağaza kredisi "Diğer" yazılır, kredi kartı değil
  (`TrendyolEFaturamCanonicalPayload.cs` › `ShopifyPaymentMeans`).
- **Gönderime "bulunamadı" (404) yanıtı** faturanın oluşup oluşmadığını söylemez: fatura **Fatura Sonucu Belirsiz** olur, zil çalar ve E-Faturam'dan
  kimliğiyle okunur; kendiliğinden yeniden gönderilmez (`InvoiceSubmissionOutcomePolicy.cs` › `IsOutcomeUnknown`).
- **Panelin kendi denetiminden geçemeyen taslak** (hiç gönderilmemiş) **Tekrar Dene** ile onaylanınca siparişin bugünkü hâlinden baştan kurulur; yeni
  taslak da geçemezse eskisi yerinde kalır ve nedeni yazılır (`InvoiceDeliveryPolicies.cs` › `TakesNewApproval`).
- **Alıcısı ya da tutarı değişmiş, henüz kesilmemiş fatura** yeniden onaylanınca güncel siparişten baştan kurulur. Önceki gönderimin sonucu
  kesin değilse (belirsiz sonuç, kontör yetersizliği) kendiliğinden baştan kurulmaz ve eski hâliyle de gönderilmez; onay da son kontrol de
  durur ve yolu söyler (`InvoiceWorkspaceConfirmedIssue.cs` › `ResendOrRetireRefusedDraftAsync`; `InvoicePreIssueCheck.cs` ›
  `DifferenceAsync`). Yol iki onaydır: önce satırdaki **Sağlayıcıda Fatura Yok, Yeniden Gönder** ("E-Faturam'da baktım, bu fatura
  kesilmemiş"), sonra kendiliğinden açılan güncel önizlemenin onayı (kapatılırsa **Tekrar Dene** ile yeniden açılır). İkinci onayda eski taslak kapanır, fatura yeni bilgilerle yeni bir
  kimlikle hazırlanır. Satır ve zil bu faturayı **Fatura Sonucu Belirsiz** gösterir, "kesilmedi" demez
  (`InvoiceProblemNotices.cs` › `MayStillExist`). Kural son hata koduna değil gönderim denemelerine bakar: fatura oluşturmuş olabilecek bir
  denemeden sonra Tekrar Dene başka bir nedenle dursa da "kesilmedi" denmez ve sipariş tümüyle iptal olsa da "fatura gerekmiyor" sayılmaz;
  bunu yalnız sahibin **Sağlayıcıda Fatura Yok** beyanı ya da E-Faturam'ın yanıtı değiştirir.
- **Kapatılan eski taslak gözetim altındadır** (`InvoiceReplacedDraftRead.cs` › `InvoiceReplacedDraftRead`): beyan anında E-Faturam'a
  bakılmaz; panel eski taslağı onaydan sonra kapatmadan önce, yeni faturayı göndermeden hemen önce ve sonraki 30 gün boyunca günde bir okur (yalnız durum okuması). Kapatmadan önce
  bulunursa yeni fatura hazırlanmaz, eski kayıt kesilmiş fatura olarak sürer. Göndermeden önce bulunursa yeni fatura gönderilmez, ikisi de
  incelemeye düşer (`INVOICE_REPLACED_DRAFT_AT_PROVIDER`, satırda **Fatura Sonucu Belirsiz**); eskisi portalda iptal edilince **Tekrar Dene**
  yenisini gönderir, eskisi işinizi görüyorsa **Eski Faturayı Kullan** onu siparişin faturası yapar (aşağıda). Bir kez bulunan eski fatura için sonraki "bulunamadı" yanıtı yolu açmaz; yalnız E-Faturam'ın iptal (305) demesi
  ya da e-Fatura'da hatalı (29, 405) demesi açar; e-Arşivde 29 ve 405 yolu açmaz, fatura bulunmuş sayılır. Eski kayıt o okumada kapanır
  (`OpensTheWay`, `CloseFoundAsync`). Hatalı dendiği için kapanan eski kayıt da yeni fatura gönderilmeden hemen önce yeniden okunur
  (`ReadBeforeTheNewInvoice`). Sonradan bulunursa eski kayıt incelemeye
  alınır ve zil çalar; yeni faturanın kaydına yazılmaz, ama siparişin satırı İncelenecekler'e girer ve her sekmede **Eski Fatura da Kesilmiş
  Görünüyor** uyarısını taşır (`InvoiceReviewContracts.cs` › `ReplacedInvoiceFound`). Satırın kendi sorunu da varsa açıklaması ikisini
  birden söyler. Uyarı eski fatura iptal okununca ya da **Çözüldü Olarak İşaretle** ile kalkar. Bulunan eski fatura, bulunduğu günden sonra 30 gün daha günde bir okunur; iptal
  okununca kaydı ve zili kapanır. 30 gün dolunca günlük okuma durur ama uyarı açık kalır; bundan sonra portalda yapılan iptali panel
  kendiliğinden görmez, uyarıyı **Çözüldü Olarak İşaretle** ya da, yeni fatura
  gönderilmediyse, **Eski Faturayı Kullan** kaldırır. Okunamazsa yeni fatura gönderilmez (`INVOICE_REPLACED_DRAFT_UNREAD`); günlük okuma üç gün üst üste
  yapılamazsa sahip bir kez uyarılır.
- **Eski Faturayı Kullan** (sahip kararı, 23 Ara 2026; `InvoiceOldInvoiceAdoption.cs` › `InvoiceOldInvoiceAdoption`): yalnız eski faturası
  bulunduğu için duran yeni taslağın satırında, İşlemler menüsünde çıkar (sahip ve yöneticiler). Pencere eski fatura ile yeni taslağın
  farkını gösterir (tür, alıcı, tutar, KDV, indirim, ürün satırları; fark yoksa "aynı" der). Bu bilgiler
  panelin o gün gönderdikleridir, E-Faturam'dan okunmaz. Eski faturanın numarası panelde yoksa (yanıtı kaybolduğu için olağan durumdur) pencere
  portaldaki 16 karakterlik numarayı zorunlu sorar (tarihi kesin faturada numaradaki yıl fatura yılı olmalıdır; başka denetim yoktur ve bu
  numara pazaryerine gider); E-Faturam okumada başka bir numara verirse ya da numara başka bir faturada kayıtlıysa
  işlem durur. Kutu işaretlenip onaylanınca eski fatura E-Faturam'dan yeniden okunur; kesilmiş (205) değilse, bulunamaz ya da okunamazsa hiçbir şey değişmez ve nedeni yazılır. Geçerliyse
  yeni taslak gönderilmeden kapanır (`INVOICE_CLOSED_FOR_OLD_INVOICE`; bir daha gönderilemez), eski kayıt siparişin tek satış faturası olur ve
  her kesilmiş fatura gibi ilerler: durum okuması, belge, sonra pazaryeri bağlantısının gönderilmesi denenir (`MarketplaceInvoiceLinkPolicy`; yazma
  anahtarları ve pazaryerinin kabulü geçerlidir, sonucu satırda görünür). Taslağın durmuş gönderim işi de kapanır. Uyarı ve ziller kapanır; kim, ne
  zaman ve hangi alanların farklı olduğu denetim kaydına yazılır (`INVOICE_OLD_INVOICE_USED`, müşteri bilgisi olmadan). Yeni fatura kesilmez;
  iki kez basmak bir şey değiştirmez. Eski faturanın tarihi kesin değilse (gönderimler farklı günlerde) ya da siparişte elle eklenmiş fatura
  varsa pencere bunu önceden söyler: fatura siparişe bağlanır, PDF'i alınır ama incelemede kalır, pazaryerine kendiliğinden gitmez. Yeni
  taslak da bir kez gönderilip sonucu belirsiz kaldıysa düğme çıkmaz; önce iki fatura portalda netleştirilir. Siparişler ve İadeler, kapatılan
  taslağı değil siparişin faturasını gösterir. Alıcı bilgisi okunamayan ya da birden fazla
  bulunan eski fatura buradan kullanılamaz.
- **E-Faturam'ın kendi kimliğini kullandığı bağlantı** (`INVOICE_PROVIDER_UUID_MISMATCH` uyarısı): orada panelin "bulunamadı" okuması kanıt
  değildir; yol yalnız sahibin beyanına dayanır ve beyan "portalda sipariş numarasıyla aradım" olmalıdır. Pencere bunu açıkça söyler;
  uyarıdan önce verilmiş düz beyan yetmez; onayda ve gönderimden hemen önce yeniden istenir (`InvoiceReplacedDraftRead.cs` ›
  `SearchMissingAsync`; gönderimde `INVOICE_SEARCH_REQUIRED_BEFORE_SEND`). Sonucu belirsiz kalmış faturanın içeriği değişmeden yeniden
  gönderiminde ve kontör reddinden sonraki düz **Tekrar Dene**'de de aynıdır. Uyarı kaydı yaşlanınca kapanmaz ve silinmez.
  Okuma eski faturayı bulursa yine durur.
- **Kesilemeyen faturanın zil bildirimi**: ekranda sonucu beklenen kesimde ret ekranda söylenir, zile ayrıca düşmez. Kesim sürerken
  sekme kapanırsa sunucu işi bitirir ve ret zile düşer (`InvoiceProblemNotices.cs` › `UserWatching`). Arka planda kesilen faturanın
  reddi her zaman zile düşer.

**0 TL hediye ürün** faturada kendi adıyla, 0 TL tutarlı ayrı bir satırdır; paket indirimi ve yuvarlama kuruşu ona yazılmaz. Paket indirimi satırlara tutarlarına
göre bölünür; hiçbir satırın payı eksiye düşmez ya da satır tutarını aşmaz, toplam değişmez. KDV oranı
yine bilinmelidir (`InvoiceAmounts.cs` › `TryCalculatePackage`; `InvoiceDraftService.cs` › `ValidateAsync`).

**KDV oranı** (`InvoiceIssuePolicy.cs` › `InvoiceIssuePolicy.ResolveLineVatRate`): 1) pazaryerinin satıra bildirdiği oran (Trendyol/N11/Hepsiburada `vatRate`, Pazarama
`product.vatRate`, PttAVM `KdvOrani`, Shopify `taxLines.rate`); 2) yoksa ürün modelinin KDV'si (yalnız 0, 1, 8, 10, 20); 3) ikisi de yoksa **fatura
durur** ("KDV Oranı Bilinmiyor"). Oran asla 0 varsayılmaz; tahmini, 0 olan ya da eski okumadan kalmış oran da "bilinmiyor".
Metin olarak gelen oran, siparişi okuyan kod onu okuyabildiyse bildirilmiş sayılır (`RemoteNumberText.cs`): "20" ve "20.00" evet, "20,00" yalnız Hepsiburada'da.

**KDV oranı uyuşmuyorsa fatura durur ve sahibe sorulur** (sahip kararı, 26 Ara 2026; `InvoiceIssuePolicy.cs` › `LineVatRateConflictOf`): pazaryerinin
satıra bildirdiği oran siparişte kayıtlı orandan ya da ürün modelinin KDV'sinden farklıysa (dört ondalıkla karşılaştırılır) fatura kesilmez. Modelin KDV'si boşsa ya da
0, 1, 8, 10, 20 dışındaysa bilinmiyor sayılır; ne uyuşmazlık çıkarır ne seçenek olur. Faturaya girmeyen (iptal ya da tümü iade) satıra bakılmaz.

- **Soru**: "Fatura Oluşturma Önizlemesi" penceresinde **KDV Oranı Uyuşmuyor** bölümü satır başına oranları sunar: "Pazaryerinin Bildirdiği", "Ürün Kartındaki",
  ikisinden de farklıysa "Siparişte Kayıtlı". Siparişte kayıtlı 0, pazaryeri ya da ürün kartı da 0 demiyorsa sunulmaz (bilinmeyen KDV %0 sayılmaz); fatura yine durur ve
  tek seçenek kalsa da sorulur. Hiçbiri seçili gelmez; her satır seçilene kadar tutar gösterilmez ve onay verilmez. Seçince
  tutarlar o oranla yeniden hesaplanır; hesap sunucudan dönmezse seçim alınmamış görünür, onay verilmez ve yeniden denenir. Sunulmayan bir oran kabul edilmez
  (`InvoiceVatRateConflictPolicy.Offered`). Fatura başka bir nedenle zaten kesilemiyorsa oran sorulmaz, o neden yazar.
- **Seçimin ömrü** (`InvoiceVatRateConflicts.cs` › `InvoiceVatRateConflictPolicy`): seçim, aralarından seçildiği oranlarla birlikte faturada saklanır
  (`billing.invoices.VatRateChoicesJson`) ve yalnız o oranlar aynı kaldıkça geçerlidir; biri değişirse fatura yine durur ve yeniden sorar.
  Seçim yalnız o faturayı belirler: ürünün KDV Oranı, sipariş satırı ve pazaryeri değişmez.
- **Her yolda aynı**: tek ve toplu kesim, yeniden gönderim, taslak denetimi ve son kontrol (`ORDER_LINE_VAT_RATE_CONFLICT`). Toplu kesimde yalnız uyuşmayan sipariş
  dışarıda kalır. Tek istisna: siparişe değil tek pakete bağlı eski faturanın son kontrolü oranlara bakmaz. Uyuşmazlık onaydan sonra çıkarsa E-Faturam'a bir şey gönderilmez, fatura bu nedenle bekler; önizlemesi açılıp oran seçilince sürer.

**Faturadan önce iade ya da iptal edilen ürün sorulur** (sahip kararı, 27 Ara 2026; `InvoiceSaleChoice.cs` › `InvoiceSaleChoice`): kısmen iade ya da iptal
edilmiş, faturası kesilmemiş siparişte bu adetler varsayılan olarak faturaya girmez; "Fatura Oluşturma Önizlemesi" (tek ve toplu) satır başına
"İade edilen ürün faturaya dahil edilsin mi?" ya da "İptal edilen ürün…" diye sorar. **Çıkar** seçili gelir; dokunulmadan onaylanırsa fatura bugünkü gibidir.

- **Dahil Et** satırları, KDV'yi ve toplamı sunucuda yeniden hesaplatır; onay düğmesi yeni tutar ekrana gelince açılır. Fatura başka bir nedenle
  zaten kesilemiyorsa soru çıkmaz, o neden yazar.
- Dahil edilen ürünün KDV oranı bilinmiyorsa (pazaryeri bildirmedi, ürün kartında da yok) onay kapanır, soru ve nedeni ekranda kalır; **Çıkar** seçilince fatura yeniden
  açılır. Topluda bu sipariş üstteki özette "seçimini bekliyor, bu onayla kesilmez" diye sayılır.
- **Tutar tahmin edilmez** (`InvoiceRemovedUnitsPolicy.cs` › `InvoiceRemovedUnitsPolicy`). Siparişin tutarı seçilen adetlerin fiyatları toplamına eşitse ve aynı toplamı
  veren başka bir seçim yoksa o tutar olduğu gibi kullanılır. Değilse seçilen adetlerin fiyatları toplanır; bunun için sipariş, paket ve iptal edilen paket tutarlarında indirim
  olmaması, bu tutarların ürün fiyatlarından oluşması ve müşterinin dahil edilen her ürüne **satırdaki fiyatı ödediğinin bilinmesi** gerekir. Hiçbiri yoksa
  **Dahil Et** kapalıdır ve nedeni altında yazar.
- **Fiyatın türü** (`OrderLineDiscountEvidence.cs` › `OrderLineDiscountEvidence`): satır fiyatı yalnız kendi türünden bir tutarla karşılaştırılır; indirimden önceki fiyat brüt
  tutarla, indirimden sonraki fiyat ödenen tutarla. Türü bilinmeyen ya da iki türü karışık siparişte **Dahil Et** kapalıdır.

  | Pazaryeri | Satırdaki fiyat | İade edilen ürün | İptal edilen ürün |
  | --- | --- | --- | --- |
  | Trendyol | indirimden sonra (yalnız brüt alan geldiyse önce) | siparişte indirim yoksa | siparişte indirim yoksa |
  | Hepsiburada | müşterinin ödediği | ürün indirimli satılmış olsa da | ürün indirimli satılmış olsa da |
  | N11, Pazarama, PTT AVM | indirimden önce | indirim yoksa ya da sipariş tutarı tam olarak seçilen ürünlere aitse | kapalı |
  | Shopify | indirimden önce | siparişte indirim yoksa | kapalı |

- **İptal edilen ürün neden kapalı**: N11, Pazarama, PTT AVM ve Shopify'ın iptal edilen satırda indirimi ya da fiyatı sıfırlayıp sıfırlamadığı bilinmiyor; satırda ya da
  toplamda indirim görünmemesi kanıt sayılmaz. Trendyol ve Hepsiburada satırı satıldığı gibi bırakır.
- PTT AVM satırında sıfırdan farklı `couponAmount` varsa siparişte bilinen indirim sayılır ve **Dahil Et** kapanır. Pay edilerek hesaplanan indirim de tutar sayılmaz (iadeli, indirimli Shopify siparişi).
- İndirimin hangi ürüne ait olduğu bilinmeyen siparişte çıkarılanların hepsi dahil edilince fatura sipariş
  tutarıyla kesilebilir; bir kısmı dahil edilirse önizleme bunu söyler ve onay verilmez.
- **Seçimin ömrü** (`InvoiceRemovedUnits.cs` › `InvoiceRemovedUnitChoicePolicy`): seçim, satırın sipariş, iptal ve iade adetleriyle birlikte faturada saklanır
  (`billing.invoices.RemovedUnitChoicesJson`) ve yalnız bu adetler aynı kaldıkça geçerlidir. Taslak denetimi, yeniden gönderim ve kesimden önceki son kontrol aynı
  kurala bakar; adet değiştiyse E-Faturam'a bir şey gönderilmez ve yeniden sorulur.
- **Dahil edilen ürün için** fatura kesildikten sonraki ilk fatura taramasında "İade Belgesi Gerekli" açılır (gider pusulası veya iade faturası gerekir); fatura
  geçerli kalır ve pazaryerine iletilir. Önizleme bunu bir satırla söyler.
- Sorulmaz: tamamı iade ya da iptal edilen sipariş (kendi uyarısı ve "Yine de Kes"), açık talepteki adet (faturadadır), değişim (iade sayılmaz), kesilmiş fatura.

**Kesilen faturanın izlenmesi** (sahip kararı, 27 Ara 2026; `InvoiceRunContracts.cs` › `InvoiceRunPolicy`): onaydan ve yeniden gönderimden sonra fatura üst çubuktaki
**Çalışanlar**'da görünür, bitince zile sunucunun tek bildirimi düşer (6.10).

**Fatura linki iletimi**: dosya değil, **link** iletilir. Hangi linkin gideceğini `MarketplaceInvoiceLinkPolicy` seçer
(sahip kararı, 17 Kas 2026):

- **Trendyol, Hepsiburada, Shopify**: E-Faturam'ın kalıcı belge adresi (panelin PDF'i indirip doğruladığı belgenin
  `PermanentUrl`'i; ayrıntı `.claude/skills/marketplace-docs/efaturam.md` › "Permanent document URL").
- **N11, Pazarama, PttAVM**: panelin kalıcı linki `/api/v1/public/invoice-documents/{token}/invoice.pdf`, çünkü bu
  pazaryerleri belge uzantısıyla biten link ister (PttAVM'de uzantısız link denenmedi).
- Her pazaryeri iletimi gönderdiği linki kendi kaydında saklar (`marketplace_delivery_states.InvoiceLink`); yeniden deneme,
  Hepsiburada değişim iletimi, doğrulama ve link kaldırma o linki kullanır. Politika yalnız henüz linki olmayan iletimin
  linkini seçer.
- E-Faturam linki eksik ya da geçersizse (https değil, 2048 karakterden uzun) iletim durur (`INVOICE_PROVIDER_LINK_MISSING` /
  `INVOICE_PROVIDER_LINK_INVALID`, **Fatura İletilemedi**, **Tekrar Gönder** ile yeniden denenir); panel linkine geçilmez.
- Fatura belgesi kaydı değişmezdir (silinmez, baytı, özeti, dosyası, sağlayıcı kimliği ve zamanı değişmez). Tek istisna (13 Ara
  2026): linksiz saklanmış eski bir PDF kaydı, belge okuması aynı baytları yeniden getirdiğinde E-Faturam linkini bir kez alır
  (boştan dolu değere; başka hiçbir alan değişmeden) ve iletim o linkle kuyruğa girer. Dolu link asla değişmez ya da silinmez;
  farklı bir link gelirse saklı olan kalır (`AppendOnlyRows.cs` › `IsMissingLinkFill`).
- Ayar: `Invoicing:MarketplaceInvoiceLink` = `Provider` (varsayılan) ya da `Panel` (her pazaryerine panel linki); sunucuda
  `production.env` içindeki `MARKETPLACEHUB_INVOICE_LINK_SOURCE` ve yeniden deploy ile değişir. `Panel` dışındaki her değer
  varsayılan sayılır.

Panel linkinin süresi dolmaz; yalnız iptal edilen faturanın linki kaldırılınca kapanır. Mağazanın pasif olması ya da E-Faturam
bağlantı testinin geçmemesi alıcıdaki linki kapatmaz (`InvoiceDocumentReadService.cs` › `OpenPublicAsync`). O sırada panelde fatura
detayı ve belgesi de açılır, ama detay hiçbir işlem sunmaz; verileri gizlenen ya da silinen bağlantının faturası açılmaz
(`InvoiceReadableConnections.cs` › `OfAsync`). Link bir anahtar gibidir (oturum
açmadan faturayı gösterir); bu yüzden Salt Okunur role listelerde verilmez (`InvoiceDocumentLink.cs` › `IsWithdrawnAsync`;
`InvoiceLinkVisibility.cs` › `InvoiceLinkVisibility`).

| Pazaryeri | İletim | Sonra doğrulama |
|---|---|---|
| Trendyol | `seller-invoice-links`, yalnız https | pazaryerinin fatura durumu |
| Hepsiburada | fatura PUT (İstanbul saati); satırlarda fatura bilgisi yoksa gönderilmez, inceleme | paket yeniden okunur |
| N11 | `SaveLinkSellerInvoice`; yeni link eskisinin yerine | yok (`UNVERIFIED`) |
| Pazarama | `order/invoice-link`, sipariş başına tek link | yok (`UNVERIFIED`) |
| PttAVM | `SaveInvoince` | siparişteki `IsInvoice`; çelişkili yanıt `PTTAVM_INVOICE_RESULT_UNCLEAR` |
| Shopify | sipariş metafield'ı; fatura durumu elle: "Fatura Durumunu Değiştir" | — |

- İletim işi iptal edilen elle eklenmiş belge yeniden iletilebilir; iş çalışmadan iptal olduğu için pazaryerine bir şey gitmemiştir
  (`ManualOrderInvoiceDocumentService.Delivery.cs` › `ReleaseLastDeliveryJobAsync`).
  Belge yeniden iletime alındıysa eski iş İşlem Takibi'nden yeniden denenemez (`JobOperationsService.cs` › `RetryAsync`).
- **Elle eklenen belgenin iletimi** önce pazaryerini okur; iletildiği doğrulanmış belge için iş okumadan ve göndermeden biter. Hiç gönderilmemiş belgede okuma geçici bir hatayla (ağ, 5xx, istek sınırı) düşerse
  iş kendiliğinden yeniden denenir; başka bir okuma hatasında durur ve sahip belgeyi yeniden iletebilir. Sonucu belirsiz bir gönderimden
  sonra ise yalnız okunur, ikinci kez gönderilmez (N11, Pazarama ve PttAVM'de ikinci gönderim eskisinin yerine geçtiği ya da satırlardan
  görülebildiği için yapılır; ekran bunu önceden söyler, düğme **Kontrol Et ve Tekrar İlet**'tir). İptal edilmiş siparişin belgesi bu yolla da
  yeniden gönderilmez, incelemeye düşer; bildirim bunu söyler, paketi iptal edilmiş satırda düğme **Sonucu Denetle**'dir (`ManualOrderInvoiceDelivery.cs` › `PrecheckMarketplaceAsync`).
- Hepsiburada'nın faturasız sipariş listesi okunamazsa açılan sorun yalnız liste baştan sona okununca kapanır
  (`InvoiceReconciliationService.cs` › `ReconcileHepsiburadaMissingInvoiceStatuses`).
- Pazaryerinin fatura durumu: Unknown, NotInvoiced, Received, Invoiced, Rejected. N11, PttAVM ve Pazarama yüklenmiş
  faturayı göremez: **Bilinmiyor** sayılır, asla "Fatura Kesilmedi" değil. Fatura numarası ya da linkin bulunması tek başına
  kanıt değildir (`OrderModels.cs` › `MarketplaceInvoiceStatePolicy`).
- **Faturası Yüklendi** (elle işaret; "Fatura Bekliyor" / "Faturası Yüklendi", not "Elle İşaretlendi"): yalnız panel kaydı
  güncellenir; mali fatura kesilmez, link iletilmez.
- İletim Kanıtı etiketleri: "Platforma gönderildi", "Platformda doğrulandı", "Yeniden denenecek", "Platform aktarımı
  başarısız", "Aktarım sonucu bekleniyor", "İptal edilen faturanın bağlantısı pazaryerinden kaldırılmalı".

**Tekrar Gönder ve elle onay düğmeleri** (`invoicing/pages.tsx` › `InvoiceReferenceActionsMenu`):

| Düğme | Ne yapar |
|---|---|
| **Tekrar Gönder** | Yeni fatura kesmez. Gerekirse belgeyi E-Faturam'dan yeniden alır ve pazaryerine iletir; pazaryerine ulaşmış olabilecek bir iletimi tekrar göndermez. Görünme şartı: Shopify değil, faturası var, iletim tekrarı var, şu an yürümüyor. Sahibin denemesi otomatik deneme sayacını sıfırlar. |
| **Pazaryerinde Gördüm, Tamamla** | Faturayı tamamlandı işaretler; bir daha gönderilmez. |
| **İletildi Say** | Yalnız panel kaydını tamamlar; dışarıya bir şey gitmez. |
| **Portalda İptal Ettim, Yeni Fatura Kes** | Faturayı panelde iptal kapatır; aynı siparişe yeni fatura kesilebilir. Portalda iptal edilmemiş fatura için kullanılmamalı. |
| **Sağlayıcıda Fatura Yok, Yeniden Gönder** | "E-Faturam'da baktım, bu fatura kesilmemiş" kutusu işaretlenince faturayı yeniden onaya açar ve güncel önizlemeyi gösterir; kendisi bir şey göndermez, fatura önizleme onaylanınca gider (`use-no-remote-invoice.ts` › `useNoRemoteInvoice`). Bağlantıda fatura oluşturma kapalıysa önizleme açılmaz. Kutunun onayı istekle birlikte gider; onaysız istek kabul edilmez (400). Siparişin alıcısı ya da tutarı değiştiyse yeni onayda fatura yeni bilgilerle hazırlanır. Fatura numarası ya da sağlayıcı kaydı olan faturada verilmez. Kimin ne zaman onayladığı denetim kaydına yazılır. Portalda fatura varsa **mükerrer fatura** oluşur. |
| **Eski Faturayı Kullan** | Yalnız eski faturası bulunduğu için duran satırda: farkı gösterir, onayla E-Faturam'daki eski faturayı siparişin faturası yapar, yeni taslağı kapatır; fatura kesmez |

**"Portalda İptal Ettim, Yeni Fatura Kes" ne yapar, ne yapmaz** (`InvoiceOwnerStatements.cs` › `ReplaceCancelledInvoiceAsync`):

- E-Faturam'da hiçbir şey iptal etmez, kendisi yeni fatura kesmez; yalnız kaydı siparişin satış yerinden çeker (`REPLACED`),
  böylece sipariş yeniden önizlenip onaylanabilir. Kayıt silinmez; pazaryerindeki linki "kaldırılmalı" olarak işaretlenir.
- Sağlayıcı kimliği olan faturada sahibin sözü yetmez: panel o anda E-Faturam'dan durumu okur. İptal görünüyorsa kayıt
  **İptal Edildi** olur; görünmüyorsa reddeder (`INVOICE_NOT_CANCELLED_AT_PROVIDER`), okunamazsa ya da sağlayıcı
  bağlantısı okumaya uygun değilse kayıt değişmez (`INVOICE_PROVIDER_STATUS_UNAVAILABLE`). Sağlayıcı kimliği olmayan ama
  fatura numarası olan, reddedilmemiş faturada sahibin sözü esas alınır; durumu zaten İptal Edildi olan kayıtta sağlayıcı
  okunmaz.
- Sağlayıcının **reddettiği** fatura kimliksizse değişmez (`INVOICE_PROVIDER_STATUS_UNAVAILABLE`). Taze okuma iptal
  gösterirse kayıt **İptal Edildi** olur; 29 ya da 405 gösterirse ve fatura e-Fatura ise kenara çekilir (durumu ve kodu kalır,
  iptal sayılmaz; e-Arşivde bu yol kapalıdır). Okuma artık geçerli diyorsa yeni kesim açılmaz, durum yeniden okunur
  (`REMOTE_REJECTED_NOW_ACCEPTED`); başka her okumada reddeder.
- Kenara çekilen kayıt 30 gün boyunca günde bir okunur (yalnız durum okuması). Okuma yeniden başarılı olunca uyarının sorun kaydı ve hâlâ açık duran bildirimi kendiliğinden
  kapanır (`InvoiceRejectedReplacementWatch.cs` › `ReadsWorkAgainAsync`); sonra yine üç gün okunamazsa yeniden haber verilir. Üç gün üst üste okunamazsa sahip zilde bir kez
  uyarılır (`INVOICE_REJECTED_WATCH_UNREADABLE`; işareti bir operasyon sorunu kaydıdır). Bildirim kayıttan sonra yazılır; yazılamadıysa
  (hata ya da süreç kesildi) sonraki tarama, kayıt açık ve 1 günden genç olduğu sürece ve o kayıttan beri bu bildirimden hiç
  yazılmadıysa bir kez daha yazar. Okunmuş, kapatılmış ya da "İncelendi" işaretlenmiş bildirim ve Görüldü/Çözüldü yapılmış kayıt
  yeniden bildirim çıkarmaz (`InvoiceRejectedReplacementWatch.cs` › `NoticeLostAsync`).
- Reddeder: gönderimi ya da iptal isteği bitmemiş fatura, sağlayıcıda hiç oluşmamış fatura (`INVOICE_NOT_ISSUED`; yerine "Sağlayıcıda Fatura
  Yok"), işi sürerken (`INVOICE_JOB_STILL_RUNNING`) ve alıcının reddettiği ticari fatura (`INVOICE_BUYER_REJECTED`).

**Alıcının reddettiği fatura (E-Faturam 105; 8 Ara 2026)**: alıcı ticari faturaya ret yanıtı verdiğinde fatura **kesilmiştir**, yalnız
artık geçerli değildir. Satır "Fatura Oluşturulamadı" ya da "Fatura Sonucu Belirsiz" demez, **Alıcı Reddetti** der ("Kesildi, Alıcı
Reddetti"); süzgeçte "Fatura Oluşturulamadı ya da Alıcı Reddetti" grubundadır; zilde ve sorunlarda kendi başlığı vardır ("Fatura Alıcı
Tarafından Reddedildi"). Panel yenisini kesmez: **Tekrar Gönder**, "Sağlayıcıda Fatura Yok, Yeniden Gönder", **Pazaryerinde Gördüm,
Tamamla** ve portalda iptal düğmeleri verilmez ve sunucu bu eylemleri `INVOICE_BUYER_REJECTED` ile reddeder (fatura E-Faturam'da kayıtlıdır;
ticari fatura iptal olarak da okunmaz, yalnız e-Arşiv portalda iptal edilir). Yol: alıcıyla görüşülür, gerekiyorsa yeni fatura E-Faturam
portalında düzenlenir ve **Faturalar › İşlemler › Manuel Fatura Ekle** ile siparişe eklenir. Bu belge o andan siparişin satış faturası
olur; reddedilen kayıt `REPLACED` olarak kenara çekilir (listelerde, sayaçlarda ve raporlarda satış faturası sayılmaz, durumu ve
sağlayıcı kodu kalır, denetim satırı `INVOICE_SET_ASIDE_AFTER_BUYER_REJECTION` yazılır). **Reddedilmiş faturanın yerine manuel belge
eklemek yalnız Sahip ve Yönetici'ye açıktır** (`PERMISSION_DENIED`; menü öğesi diğer rollerde pasiftir); diğer manuel belgeler fatura
rollerinindir (`InvoiceProblemNoticeContracts.cs` › `InvoiceProblemNoticePolicy`; `BuyerRejectedInvoices.cs` › `BuyerRejectedInvoices`;
`invoicing/pages.tsx` › `InvoiceReferenceActionsMenu`). İletimi mağaza kapalıyken ya da yazma anahtarı kapalıyken duran belge yeniden iletilebilir:
duran iş iptal edilir, yerini yenisi alır; sonucu belirsiz iletim yeniden başlatılmaz (`ManualOrderInvoiceDocumentService.Delivery.cs` ›
`ReleaseLastDeliveryJobAsync`).

**İptal ve link kaldırma**

- **E-Arşiv iptali** (**E-Arşiv İptal İsteği Gönder** / **E-Arşiv İptalini Yeniden İste**): Accepted, Completed,
  AdjustmentRequired, CancellationRejected durumlarında istenebilir. e-Fatura (Temel, Ticari) panelden iptal edilmez: istek 422
  `EINVOICE_CANCELLATION_WORKFLOW_REQUIRED` ile reddedilir (`InvoiceJobCommands.cs` › `EnqueueCancellationAsync`). Ağ hatası, kota ya da sunucu hatasında 5 dk sonra
  yeniden denenir; ret (400/422) "İptal Reddedildi" olur ve yeniden istenebilir (`InvoiceCancellationOutcomePolicy.cs` › `InvoiceCancellationOutcomePolicy`).
  Eski bir iptal işi yalnız istek hâlâ geçerliyken iptal gönderir: fatura CancellationPending ya da CancellationRejected ise, ya da
  ManualReview'a bu işin kendi cevabı yüzünden düştüyse. Başka her durumda (ör. sonradan tamamlanan fatura) **Manuel Yeniden Dene** 409
  `INVOICE_CANCELLATION_NOT_REQUESTED` verir, iş kendiliğinden çalışırsa aynı kodla engellenir; yeni iptal "Fatura İptal Et"ten istenir.
  Sağlayıcı yine önce okunur: faturayı zaten iptal gösteriyorsa panelde kapatılır, istek gönderilmez (`InvoiceCancellationRequests.cs` › `RefusalAsync`).
  Sipariş okuması iptal bekleyen ya da iptal edilmiş faturanın durumunu değiştirmez ve linkini yeniden göndermez; pazaryerinin
  söylediği yalnız pakete ve iletim kaydına yazılır (`OrderIngestionService.OrderInvoiceState.cs` › `SetInvoiceDeliveryState`). İptali reddedilen fatura geçerli kalır: pazaryeri "fatura yok" derse, iptal edilmemiş tamamlanmış fatura gibi linki yeniden gönderilir
  (sipariş tamamen iade ya da iptal edildiyse gönderilmez).
- **Pazaryeri Fatura Linkleri** paneli: iptal edilen faturanın linki kaldırılmadan aynı pakete yeni fatura iletilemez.
  Trendyol'da link belgelenmiş silme uç noktasıyla kaldırılır; Hepsiburada'da satıcı panelinden elle kaldırılır, panel
  doğrular; diğerlerinde yalnız talimat gösterilir. Her işlem açık onay ister.

**İade ve fatura**

- **İade faturası panelde kesilmez** (6 Kas kuralı): asıl faturaya bağlı istek reddedilir — "Panel iade ya da düzeltme faturası kesmez (sahip kararı, 6 Kasım 2026)…"
  (`INVOICE_ADJUSTMENT_FLOW_UNAVAILABLE`, `InvoiceDraftService.cs` › `InvoiceIssuePolicy.AdjustmentFlowUnavailable`; `InvoiceIssuePolicy.cs` › `AdjustmentFlowUnavailable`). Belge türü sabit
  `SATIS`.
- **Henüz faturalanmamış siparişte iade** (`InvoiceSaleReturns.cs` › `InvoiceSaleReturns`): fatura, önizlemede **Dahil Et** seçilmedikçe, yalnız müşteride kalan adetler için
  kesilir; tamamı iade edildiyse kesilmez (sahibin uyarıyı onaylaması dışında); açık talepteki adetler faturaya girer; değişim iade sayılmaz.
- **Faturalanmış siparişte iade** (`InvoiceReturnAdjustmentPolicy.cs` › `InvoiceReturnAdjustmentPolicy`): **kısmi iade** — fatura yerinde kalır, iletim
  sürer, ayrıca "İade Belgesi Gerekli" işi açılır; **tam iade** — fatura "Fatura Düzeltme Gerekli" olur ve iletim durur.
  Ölçü faturanın tuttuğu adettir: fatura kesilmeden önce iade ya da iptal edilen adet, önizlemede dahil edilmediyse, faturada yoktur, sayılmaz (2 adetten 1'i iade edilip kalan 1'e kesilen
  fatura geçerlidir; o 1 de iade edilirse tam iadedir) (`InvoiceReturnAdjustmentPolicy.cs` › `RemovedUnits`).
  Pazaryeri sonradan "fatura yok" derse kısmi iadede link yeniden gönderilir, "İade Belgesi Gerekli" kalır. Tamamen iade ya da
  iptal edilmiş siparişte ve E-Faturam'ın ya da alıcının reddettiği faturada link yeniden gönderilmez; fatura neyi beklediğini göstermeye
  devam eder (`InvoiceAdjustmentTracking.cs` › `DroppedLinkAsync`; `OrderIngestionService.OrderInvoiceState.cs` › `MergeMarketplaceInvoiceState`).
  İki kaydın sorunu yaşlandığı için kapanmaz; fatura iptal edilince, iade geri çekilince ya da siz **Çözüldü** deyince kapanır
  (`OperationalIssueRetentionService.cs` › `ResolveStaleAsync`; `InvoiceAdjustmentTracking.cs` › `MarkLinkRevocationRequiredAsync`).
  "Fatura Düzeltme Gerekli" bekleyen faturanın kaydı eksikse ya da eskiden yaşından kapanmışsa fatura taraması onu geri açar: yeni sorun sayılmaz, zil ve
  telefon bildirimi gitmez, Görüldü işareti durur; sizin çözüldü dediğiniz kayıt kapalı kalır (`InvoiceAdjustmentTracking.cs` › `KeepAdjustmentNotesOpenAsync`).
  İade ile "fatura yok" aynı sipariş okumasında gelirse link yine gönderilmez: okuma önce kaydedilir, link ondan sonra değerlendirilip kuyruğa alınır
  (`DroppedInvoiceLinks.cs` › `SaveOrderReadAsync`).
  İade sonradan reddedilir ya da geri çekilirse fatura yeniden geçerlidir: sonraki fatura taraması "Fatura Düzeltme Gerekli"yi ve sorun kaydını kaldırır, faturayı
  iletiminin bulunduğu duruma döndürür (linki pazaryerinde duruyorsa **Faturası Mevcut**) ve bekletilen linki bir kez kuyruğa alır; burada 14 günlük pencere
  aranmaz. Tam iade kısmi iadeye dönerse aynı taramada "İade Belgesi Gerekli" açılır. Sahibin **Çözüldü Olarak İşaretle**diği "İade Belgesi Gerekli", eski kaydı
  silindikten sonra da aynı iade için yeniden açılmaz; yeni bir iade açar (`InvoiceAdjustmentTracking.cs` › `NoteReturnedPartAsync`). İncelemedeki faturanın yalnız notu kapanır, durumu sahibindir
  (`InvoiceAdjustmentTracking.cs` › `LiftAdjustmentsAsync`; `InvoiceDueScan.cs` › `QueueLinksDueAgain`).
  **Okunamayan bilinmiyor kalır**: sipariş "İnceleme Gerekli"deyse, iade talebi ya da satırı panelin tanımadığı bir durumdaysa veya onaylanmış iadenin adedi ya da ürünü
  saklanamadıysa tarama, sipariş okuması ve iletim işi faturayı olduğu gibi bırakır: "Fatura Düzeltme Gerekli" kalkmaz, not kapanmaz ya da değişmez, pazaryerinden
  kalkan link gönderilmez; durum netleşince kaldığı yerden sürer (`InvoiceSaleMeasure.cs` › `ReadAsync`). Okunamayan iade satırının sorun kaydı 30 günde yaşından kapansa da
  satır okunmamış sayılır ve kayıt silinmez (`OperationalIssueRetentionService.cs` › `DeleteResolvedAsync`). Satırlarından biri hiçbir sipariş satırına bağlı olmayan
  faturayı da tarama geri almaz. Pazaryeri teslim edilmiş pakete iptal derse panel bunu kabul etmez, sipariş incelemeye düşer ve link gönderilmez.

**Belge indirme**: siparişte **Faturayı Gör** ve Faturalar'da **Mali Sağlayıcı Belgesini Aç** E-Faturam'dan gelen son belgeyi
açar; elle yüklenmiş dosya yalnız E-Faturam belgesi yoksa açılır, varsa fatura detayındaki **Belgeler** listesindedir (`InvoiceDocumentReadService.cs` › `LatestDocumentIdAsync`). Belge
E-Faturam'dan güvenli indiriciyle alınır: en çok 20 MB, 3 yönlendirme; içeriğine bakılarak PDF olduğu denetlenir (PDF
değilse "henüz hazır değil" sayılıp yeniden denenir); özel/yerel IP adresleri engellenir
(`SafeRemoteDocumentDownloader.cs` › `SafeRemoteDocumentDownloader`). Pazaryerindeki fatura bağlantısı yalnız durum "faturalandı" ve adres güvenli
https ise açılır.

## 4.5 Stok
_Son doğrulama: 9 Aralık 2026._

- **Model** (`InventoryModels.cs`): her varyantın **eldeki stoğu** (`OnHand`), ayrılmış (`Reserved`), kullanılabilir
  (`Available`) ve pazaryerinde son görülen miktarı; her hareket **stok defterine** bir satır yazar.
- **Depo**: depo modeli var ama okuma ve yazmanın hepsi tek **ana depo** (`MAIN`) konumunda yapılır; ekranda "Depo" etiketi
  yok. Depo tanımları işleyiş ayarıdır, sıfırlamada silinmez. Ürün çekimi pazaryerinin depo depo stoğunu saklamaz, yalnız varyantın
  toplamını yazar.
- **Rezervasyon yok** (sahip kararı, 30 Eki 2026).

**Sipariş düşümü** (`InventoryImportPolicies.cs` › `OrderInventoryStockPolicy`):

- Sipariş **okunduğu anda** adet eldeki stoktan düşülür. Bağlantı izin vermedikçe stok sıfırın altına inmez.
  Bir istisna vardır: stok kartını ürün çekme açtıysa, pazaryerinin sayısı okunmadan **önce** verilmiş sipariş stoktan düşmez, çünkü o
  sayıda zaten yoktur; durumu ne olursa olsun, hangi mağazadan gelirse gelsin (`InventoryImportPolicies.cs` ›
  `OpeningStockOrderPolicy`). Sonradan iptal edilirse adedi stoğa döner. Stoğu 0 açılan kart için
  (pazaryeri 0 dediyse) aynı anı görünmeyen bir kayıt tutar (`IMPORT_OPENING_EMPTY`).
  Ürün çekmenin açtığı stok kartı, ürünü getiren pazaryerinin sayısıyla başlar; hangi pazaryeri olduğu fark etmez. İlk stoğu panelde elle yazılan kartta kural değişmez.
- **Yeni bağlanan mağazanın eski siparişi stoktan düşmez**: 31 Aralık 2026'dan sonra bağlanan mağazada, mağaza panelde ilk açılmadan önce verilmiş ve panel ilk okuduğunda
  çoktan kargolanmış, teslim edilmiş, iade ya da iptal edilmiş sipariş hiç düşmez; o adetler paneldeki sayıda zaten yoktur. Hâlâ gönderilmeyi bekleyen sipariş düşer
  (`ConnectionOpeningContracts.cs` › `NewStoreOrderPolicy`).
- Stoğun karşılayamadığı adet **eksik adet** (`ORDER_STOCK_SHORTFALL`) olarak kaydedilir; yalnız bilgi amaçlıdır ve
  **sonradan da düşülmez**. İptalde önce eksik adet geri alınır, sonra düşülmüş adetler stoğa döner.
- `STOCK_ORDER_CONSUMPTION_BLOCKED` sorunu satır stoktan tam düşülemediğinde açılır: "Sipariş stoğu kısmen düşürüldü: … N
  adet stoktan düşülemedi. Paneldeki stok sayısını kontrol edin. Rezervasyon tutulmaz; stok sıfırın altına inmedi (bilgi
  amaçlı)." Sorunlar'da ve zilde bu kayıtların yerine **model başına bir kayıt** görünür (sahip kararı, 25 Ara 2026; tür **Stok**, `STOCK_SHORTFALL`):
  "MODEL KODU: stok olmadığı için stoktan düşülemedi. Bu modelin stoklarını kontrol et." Sayaca girer, zil model başına bir kez çalar;
  Görüldü dedikten sonra aynı modelin yeni bir siparişi düşülemezse yeniden sayılır ve çalar (`OperationalIssueSync.cs` › `SyncStockShortfallsAsync`).
  Panel varyantına eşleşmemiş satır düşüm denemediği için bu kaydı açmaz, kendi **Eşleşmeyen Satış** kaydını açar (aşağıda); model kodu olmayan ürünün kaydı Diğer'de eski metniyle durur.
  Kapanma yolları: eksik adedin iptalle sıfırlanması (`OrderIngestionService.OrderLineAllocation.cs` › `StockShortfallNotices.DedupeKey`) ya da modelin herhangi bir rengi ya da bedeninin stoğunun
  **elle** düzeltilmesi, belirlenmesi veya dosyadan yüklenmesi; elle sayım sahibin sayımıdır, modelin bütün uyarılarını kapatır, yaşlandığı için kapanmaz
  (`StockShortfallNotices.cs` › `ResolveForInventoryItemsAsync`; `InventoryService.cs` › `SetOnHandAsync`; `ProductTransferApplyRun.cs` › `StockMovementWriter.CloseShortfallNoticesAsync`).

- **Satırın varyantı**: önce pazaryerinin kendi ilan kodu (Hepsiburada kodu, Shopify varyant numarası) bağlı olduğu varyantı verir, elle yazılan kod da
  budur; sonra bağın barkodu ve stok kodu, en son panelin barkodu ve stok kodu. Satır kendi ilan kodunu söylüyorsa panelin stok kodu, aynı mağazada
  başka bir ilana bağlı varyantı vermez: satır Eşleşmeyen Satış olur, stok yanlış varyanttan düşmez (`OrderLineVariantMatching.cs` › `Match`).
  Panelin Hepsiburada'da kendi açtığı, kodları henüz okunmamış ilanın bağı ve listelenmeyi bekleyen bağ buna engel olmaz: pazaryeri ilanı yeni kodla açarsa
  satış stok koduyla eşleşir (`HeldVariantLinks.cs` › `CandidatesAsync`).
- **Eşleşmeyen Satış** (`ORDER_LINE_UNMATCHED`): kodu paneldeki tek bir varyanta uymayan sipariş satırı stoktan düşülmez. Mağazanın her kodu için
  Sorunlar'da bir kayıt durur; siparişleri, kodu ve ne yapılacağını yazar (bu kodla varyant oluştur ya da ürünü bir varyanta eşle). Sayılır, Görüldü
  yapılabilir; işaretten sonra aynı kodla yeni bir sipariş gelirse yeniden sayılır. Zil yalnız kayıt açılınca ya da kapandıktan sonra yeniden açılınca
  çalar. Kod eşleşince, satır iptal edilince ya da mağaza silinince kapanır, yaşlandığı için kapanmaz (`UnmatchedOrderLineNotices.cs` › `RecordAsync`;
  `OrderIngestionService.OrderLineAllocation.cs` › `RematchUnmatchedOrderLines`). Yeni bağlanan mağazada siparişler ürünlerden önce okunur: ilk gönderim ürünleri
  beklerken (en çok 3 gün) bu kayıt açılmaz, sonra yalnız gerçekten eşleşmeyenler yazılır (`WaitForProductsAsync`).

**Hareket türleri**: eldeki stoğu değiştirenler — sipariş, elle düzeltme, pazaryeri stoğu çekimi, açılış stoğu, iade
stoğa ekleme; yalnız iz bırakanlar — eksik adet, sipariş baz çizgisi, kargo ilerlemesi, rezervasyon bırakma, iade
karantina/hasarlı/teslim alınmadı (`ProductActivityContracts.cs` › `OnHandLedger`). Ekranda: İşlem Takibi › Loglar › Ürün
Hareketleri (3.14).

**Pazaryerine giden stok ve Güvenlik Stoğu** (`InventoryModels.cs` › `InventoryProjection`):

- Gönderilen = max(0, eldeki stok − Güvenlik Stoğu) (rezervasyon tutulmadığı için).
- **Güvenlik Stoğu** teklif başına tutulur; bağlantıda kayıtlı bir varsayılan varsa yeni tekliflere kopyalanır, yoksa 0'dır
  (varsayılanı değiştiren ekran yoktur). Ürün düzenleyicide ve Toplu Değer Ata'da değişir, sınır 0–100.000.
- Trendyol: barkod başına en çok 20.000; aynı istek 15 dk içinde tekrarlanamaz (`TrendyolStockRules.cs` › `TrendyolStockRules`).
- **Stok düşüşü öne geçer** (sahip, 16 Ara 2026; satış ayrımı 17 Ara 2026): her mağazanın otomatik fiyat ve stok gönderimleri üç sırayla
  gider; giden değerler değişmez, yalnız sıra değişir (`JobPriorityPolicy.cs` › `ForStockSend`):
  1. **Satışın düşüşü**: bir siparişin satılabilir stoğu azaltması (`OrderIngestionService.OrderLineAllocation.cs` › `ProjectOrderReservations`).
  2. **Diğer düşüşler**: elle azaltma, düşük sayım, ürün dosyasından ya da pazaryerinden gelen düşük stok. 300 varyantlık bir stok dosyası
     da satışın önüne geçmez.
  3. **Fiyat değişikliği ve stok artışı** (iptal, iade, yüksek sayım), Tam Stok Uzlaştırma ve 15 dakikalık kontrol taraması. 15 dakikadan
     uzun bekleyen bir fiyat gönderimi diğer düşüşlerle aynı sıraya geçer, düşüşler onu sonsuza kadar bekletemez
     (`JobPriorityPolicy.cs` › `LeaseRank`). Bu bilerek böyledir: 15 dakikadan uzun bekleyen fiyat gönderimi, yeni gelen elle azaltmanın
     önüne geçer; satış düşüşü her zaman en öndedir.

  Ürün içeriği gönderimleri (yayın, ürün güncellemesi) kendi mağazasının bu üç sıradaki gönderimlerinin arkasında gider; fiyatlar ürün
  yazımlarına sıra kaptırmaz. Başka bir mağazanın fiyat yığını ise bir mağazanın ürün güncellemesini bekletmez
  (`JobPriorityPolicy.cs` › `ProductContentJobTypes`).

  Bir kayıtta aynı varyantın hareketleri birlikte sayılır: geri verilen bir adetle satılan bir adet stoğu düşürmez
  (`PriceStockSendPolicies.cs` › `FanOut`). Güvenlik Stoğu'nu yükseltmek stok hareketi değildir, sırasını bekler. Düşüşün değerleri kuyrukta daha geride, henüz
  başlamamış bir işte bekliyorsa yeni iş eklenmez, o iş düşüşün sırasına alınır; sahibin **Gönder** ile ya da satışa açarken başlattığı
  gönderim de, o varyantın stoğunu taşıyorsa; yalnız fiyatı seçilmiş bir gönderim sırasında kalır
  (`StockDecreaseFirst.cs` › `RaiseSameValuesAsync`). Ayrıntı ve şerit sırası 6. bölümde.
- **Toplu fiyat gönderimi** (pazaryeri başına ayarla açılır, canlıda Trendyol açık; `PriceSendGathering.cs` › `DispatchAsync`): her varyantın fiyat değişikliği ayrı bir
  istektir; 1.600 varyantlık bir toplu değişiklik altı pazaryerinde yaklaşık 9.000 istek eder. Ayar açıkken sırası gelen fiyat değişikliği ya da stok artışı, aynı mağazada
  bekleyen aynı tür değişiklikleri kendi isteğine toplar: kendisiyle birlikte Trendyol, Hepsiburada, N11 ve Pazarama'da en çok 500, Shopify'da en çok 25 iş
  (`PlatformProfile.cs` › `PriceSendGatherLimit`; Shopify satırları tek tek yazdığı ve mağazanın satış düşüşü bu sırada beklediği için azdır). PTT AVM toplamaz: onun isteği
  modelin değişen öteki varyantlarını zaten taşır. Aynı pazaryeri koduna bağlı iki varyant aynı isteğe girmez, kendi gönderimiyle gider. Satış ve diğer stok düşüşleri toplanmaz; düşüşü bekleyen ya da yolda olan varyantın fiyat değişikliği de dışarıda kalır. Hangi satırın hangi değerle
  gideceği tek tek gönderimdekiyle aynıdır. Toplanan işler İşlem Takibi'nde "Toplu gönderime katıldı" açıklamasıyla kapanır; işin
  Gidenler ve Değişenler bölümü katıldığı toplu gönderimi ve yalnız kendi varyantının satırını gösterir;
  sonraki bir değişiklik varyantı o gönderimden çıkardıysa yalnız katıldığını yazar (`JobChangesService.cs` › `ScopeAsync`, `PriceSendGathering.cs` › `JoinedSendAsync`).
  İstek gitmeden değişen satır yüzünden toplu gönderim düşmez: yeni fiyat değişikliği güncel değeriyle aynı istekte gider; stoğu düşen ya da sipariş okumasını bekleyen
  satır kendi gönderimine bırakılır (`PriceSendGathering.cs` › `RefreshAsync`).
  Trendyol, Hepsiburada, N11 ya da Shopify toplu isteği satır göstermeden bütünüyle reddederse hiçbir satır reddedilmiş ya da gönderilmiş yazılmaz, sorun kaydı açılmaz;
  her satır kendi gönderimiyle yeniden gider, gerçekten bozuk satır reddini orada alır (`PriceSendGathering.cs` › `RefusedOverItsLines`). Yarıda kesilen Shopify gönderiminin
  ulaşmadığı ve başarısız dönen Hepsiburada yüklemesinin adını vermediği satırlar da kendi gönderimine kalır. Adı verilmeyen satır Hepsiburada'ya ulaşmış olabilir, bu yüzden eski
  fiyatı artık onaylı sayılmaz. Oturum, yetki ya da kapalı yazma anahtarı reddi satırlarla ilgili değildir, bölünmez. Mağazanın otomatik gönderimi bu arada kapandıysa ret olduğu gibi kalır.
  Pazarama toplu isteği bütünüyle reddederse istek ikiye bölünerek yeniden gönderilir, sağlam satırlar gider, yalnız tek başına da
  reddedilen satır ret ve sorun kaydı alır. Bölme sınırına takılan satır reddedilmiş yazılmaz, kendi gönderimiyle yeniden gider (`PriceSendGathering.cs` › `LeaveToOwnSendsAsync`).
  Pazarama birden çok satırlık fiyat ya da stok listesinden hiçbir satırı almadıysa ret satırların değil isteğin sayılır: tek başına kalan satırlar da reddedilmiş ya da gönderilmiş
  yazılmaz, sorun kaydı açılmaz, hepsi kendi gönderimine bırakılır; gerçekten bozuk satır reddini orada alır (`PazaramaPriceStockPush.cs` › `LeaveAllUnsent`).
  Pazarama'nın bölünmeden dönen doğrulama reddinde de satırlar aynı biçimde kendi gönderimine bırakılır.
  Bölme bir gönderimde en çok 24 ek istektir ("değer zaten aynı" bölmesi de bu sınırdadır; `PazaramaPriceStockPush.cs` › `MaxSplitRequests`). Bölme sürerken mağazanın öteki
  gönderimleri, satış düşüşü de, bekler. Hesapla (istek arası 12,5 sn): 500 satırda bir bozuk satır yaklaşık 22 istek, 4,6 dakika; en çok 26 istek, 5,4 dakika. Bölmenin her adımı
  sunucu günlüğüne "Pazarama toplu istek bölünüyor", sonu süresiyle "bölmesi bitti" diye yazılır; İşlem Takibi'nde iş "Pazarama toplu istek bölündü" özetiyle biter. Toplu gönderim bitmeden içindeki ürün silinemez; Pazarama'nın yanıtı 8 saate kadar beklenebilir (`PriceInventorySendPolicy.cs` › `PollDeadline`).

**Otomatik fiyat/stok yazması** (sahip, 30 Kas 2026): bir bağlantıda üç şart birlikte gerekir — Dış Yazma Ana Anahtarı,
Fiyat Gönderimleri, Stok Gönderimleri (`AutomaticPriceStockWrites.cs` › `AutomaticPriceStockWrites.OpenConnectionIdsAsync`). Kapalı bağlantıda stok dağıtım işi kuyruğa
hiç girmez ve Bekleyen Stok ve Fiyat Gönderimi çalışmaz (`StockProjectionOutbox.cs` › `StockProjectionOutbox`). Bekleyen Stok ve Fiyat Gönderimi ilk kez gidecek fiyatı da gönderir (2.5). Her gece ayrıca Stok ve Fiyat Kontrolü (gece turu) çalışır
(İstanbul saatiyle 01:10 Trendyol, 01:25 Hepsiburada, 01:40 N11, 01:55 Pazarama, 02:10 PttAVM, 02:25 Shopify; 2.5; `FullStockReconcileContracts.cs` › `DefaultTime`); gece
çalışması da ilk kez gidecek fiyatı gönderir; yalnız pazaryerindekinden çok farklı fiyatı tutup sahibe sorar.
Kapalıyken yapılan değişiklikler, politika sonradan açıldığı anda gönderilmez; pazaryerinde farklı kalan stok ve fiyatı ilk zamanlanmış kontrol gönderir (2.5). Üründen elle başlatılan gönderim (Platformlarda Güncelle)
bu politikalara bakmaz; yalnız genel dış yazma anahtarı karar verir (`InventoryService.cs` › `EnqueueProductPriceInventorySyncAsync`).

## 4.6 Ürün Soruları
_Son doğrulama: 9 Aralık 2026._

- Desteklenen: Trendyol, Hepsiburada, N11, Pazarama. **PttAVM ve Shopify için soru okuyucusu yok** (`QuestionsPage.tsx` › `questionConnections`).
- Görünümler: "Ürün Soruları"; "Sipariş Soruları" (yalnız Hepsiburada ve Pazarama); "Hazır Cevaplar". Filtreler: Cevap
  Bekleyenler, Cevaplananlar, Süresi Dolanlar, Diğer Durumlar, Tümü; mağaza ve sıralama seçimi. Seçili liste boşken başka listede
  soru varsa "Soru Bulunamadı" ve listenin adı yazar; "Henüz Soru Yok" yalnız hiç soru yokken.
- Pazaryeri sayfa sayısını bildirmezse dolu sayfadan sonra sıradaki okunur; 100 dolu sayfadan sonra o liste durur, iş nedenini
  yazarak incelemeye düşer ve sonraki çalışma öteki listeyle sürer (`MarketplaceQuestionLiveCursorPolicy.cs` › `Capped`).
- Trendyol süresi dolan soruyu panelin okuduğu listelerde göstermez. Cevap bekleyen (ya da cevabı reddedilmiş) bir Trendyol sorusu 6 saattir
  hiçbir listede gelmediyse panel onu kendi numarasıyla yeniden okur (10 dakikada en çok 5 soru, yalnız okuma) ve Trendyol'un verdiği durumu
  yazar. Trendyol cevap vermezse ya da durum göndermezse soru olduğu gibi kalır; Trendyol'un bulamadığı soru günde bir kez
  yeniden denenir (`QuestionWaitingRecheck.cs` › `RunAsync`).
- Durum etiketleri: Cevap Bekliyor · Cevap Gönderildi · Doğrulanıyor · Cevap Onay Bekliyor · Cevaplandı · Süresi Doldu ·
  Reddedildi · İnceleniyor · Bilinmiyor (`QuestionsPage.tsx` › `questionStatus`).
- Uyarılar: N11'de bir soruya yalnız bir kez cevap verilir ve sonradan değiştirilemez; Pazarama'da cevap önce Pazarama
  onayına düşer, reddedilebilir.
- Muhasebe ve Salt Okunur soruları ve hazır cevapları okur; **Yenile**, cevap kutusu ve hazır cevap düzenleme onlarda yoktur,
  sayfayı açmaları eşitleme başlatmaz (`QuestionsPage.tsx` › `canAnswer`).
- Hazır cevap, elle yazılmış metnin yerine ancak onaydan sonra geçer. Liste yenilenemezse okunmuş sorular ekranda kalır ve altta
  "liste yenilenemedi" yazar.
- Eşitleme 2 dakikada bir; uzun süre yeni soru gelmeyen bağlantıda seyrekleşir (her yarım saatte aralık ikiye katlanır, en çok 10 dakika; `ScheduleCadencePolicies.cs` › `QuestionCadencePolicy`). İş, İşlem Takibi'nde **Sorular**
  sekmesinde görünür (`job-categories.ts` › `jobCategoryOf`).
