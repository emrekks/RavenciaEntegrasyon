[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 7

# 7. Sistem Ayarları, Kullanıcılar, Bildirimler ve Veri Temizliği
_Son doğrulama: 9 Aralık 2026._

**Sistem Ayarları** yedi grup sekmesinden oluşur (kurulumun kendi çalışma alanında **Paketim**, ötekilerde **Yapay Zekâ** yoktur); bir grubun birden çok bölümü varsa grup içinde ikinci sekme satırı çıkar.
Açık bölüm adreste `?tab=` ile tutulur; bilinmeyen değer Authenticator'ı açar (`SystemSettingsPage.tsx` › `settingsSectionFrom`).

| Grup | Bölüm (`tab`) | Kim görür / değiştirir |
|---|---|---|
| Güvenlik ve Oturumlar | Authenticator (`auth`), Parola (`password`), Oturumlar (`sessions`), Alarm Bildirimleri (`alerts`; kurulumun kendi çalışma alanında yoktur), Telefon Bildirimleri (`push`) | Authenticator, Parola, Oturumlar ve Telefon Bildirimleri: herkes, kendi hesabı için. Alarm Bildirimleri: Sahip ve Yönetici. |
| Kullanıcılar | Kullanıcılar (`users`) | Yalnız Sahip ve Yönetici (okuma dahil) |
| Paketim | Paketim (`package`) | Okuma herkes, değiştirilemez; kurulumun kendi çalışma alanında yoktur (paketi yoktur) |
| Veri | Veritabanı Temizliği (`database`) | Sahip ve Yönetici |
| Yapay Zekâ | Yapay Zekâ (`ai`) | Sahip ve Yönetici; yalnız kurulumun kendi çalışma alanında |
| Kargo Ayarları | Gönderici ve Yazdırma (`sender`), Etiket Ölçüleri (`dims`), Etiket Tasarımı (`designer`) | Okuma herkes; kaydetme Sahip ve Yönetici |
| Görünüm | Okunabilirlik ve Tema (`read`), Renk Paleti (`palette`), Kayıtlı Temalar (`themes`), Bildirimler (`notify`) | Okuma herkes; kaydetme Sahip ve Yönetici |

**Kurulumun kendi çalışma alanı** sunucunun kurulduğu çalışma alanıdır (`HostWorkspace.cs`; `iam.bootstrap_state`). Kurulumun sahibine para
harcatan ya da sunucunun kendisiyle ilgili olan işler yalnız onundur: Yapay Zekâ ve beden tablosu çizdirme (3.7), Hepsiburada'da
**Sayfa Boyutunu Dene**, test faturası denemesi, okuma sıklıkları (2. bölüm). Öteki çalışma alanlarında bunlar ekranda görünmez, sunucu da reddeder (403
`HOST_WORKSPACE_ONLY`; `EndpointRules.cs` › `RequireHostWorkspace`).

Sunucuyu işletmeye ait olanlar Sistem Ayarları'nda değil **Admin Paneli**'ndedir ve yalnız kurulumun yöneticisine açıktır (7.5): kuyruk ve kota
sayıları, Google Drive yedeği, sunucunun alarm e-postası (**Sunucu** sayfası) ve Sürüm Notları (üst çubuk).

Ayarlar **hesap düzeyinde** saklanır (`SettingsEndpoints.cs` › `MapSettingsEndpoints`). Kaydetme sürüm kontrolüyle yapılır; başka bir
oturum araya kaydettiyse "Ayarlar başka bir oturumda değişti" (`SettingsEndpoints.cs` › `Precondition`). Her ayarın
sürüm numarası kendi satırındadır ve her kayıtta bir artar; bu yüzden numaralar burada yazılmaz.

Kaydedilmemiş değişiklik varken sayfadan çıkmak sorar. Alarm Bildirimleri ve Yapay Zekâ bölümlerinde başka bir
ayar sekmesine geçmek de sorar; Kargo Ayarları ve Görünüm taslakları sekme değişince durur, sorulmaz (`settings-ui.tsx` › `SettingsLeaveGuard`).

## 7.1 Güvenlik ve Oturumlar
_Son doğrulama: 9 Aralık 2026._

**Authenticator** (iki adımlı doğrulama, TOTP — telefon uygulamasının ürettiği 6 haneli kod): kurulum üç adım.

1. **Parola**: Mevcut Parola; yalnız bu işlem için doğrulanır, saklanmaz.
2. **QR Kod**: Google Authenticator, Microsoft Authenticator ya da uyumlu uygulamayla taranır. Okunamazsa **Kurulum
   Anahtarını Elle Göster**. Ardından 6 haneli kod.
3. **Kurtarma Kodları**: **yalnız bir kez** gösterilir; pencere Esc ya da dışına tıklamayla kapanmaz, yalnız **Kodları
   Sakladım** ile. **Kopyala** panoya alır. 10 kod verilir, her biri bir kez kullanılır (`RecoveryCodes.cs` › `RecoveryCodes`).

QR kodun süresi 10 dakikadır. Kod doğrulanınca kişinin diğer bütün oturumları kapanır, o oturumlardan kayıtlı telefonlar silinir
(`AuthEndpoints.cs` › `MfaConfirmAsync`; `UserSessionStore.cs` › `EndOthersAsync`). Bundan sonra girişte paroladan sonra uygulamadaki kod ya da
bir kurtarma kodu istenir. Veritabanında tanınmayan bir doğrulama durumu da açık sayılır, ikinci adım atlanmaz (`IdentityModelConfiguration.cs` ›
`TotpStateConverter`). Doğrulama açıkken kayıtlı anahtar yoksa hiçbir kod denetlenemez: giriş bunu yazar, yanlış kod saymaz (409
`MFA_SECRET_MISSING`) ve kurtarma koduyla sürer; o da yoksa doğrulama sıfırlanır: başka kullanıcınınkini Sahip Kullanıcılar'dan, bir firmanın sahibininkini kurulumun yöneticisi
Admin Paneli'nden (**Yönet › İki Adımlı Doğrulamayı Sıfırla**), kurulumun yöneticisininkini yalnız sunucu komutu (`identity reset-mfa`, RUNBOOK-OLAY 2.2).

Doğrulama açıkken "Etkin" etiketi, kalan kurtarma kodu sayısı ve üç işlem görünür (`AuthenticatorSection.tsx` › `AuthenticatorSection`). Üçü de
**parolayı ve geçerli bir kodu** ister: uygulamadaki 6 haneli kod ya da bir kurtarma kodu. İkisi de bir kez kullanılır; girişte kullanılan
uygulama kodu burada yeniden geçmez, yenisi beklenir.

- **Authenticator’ı Değiştir**: yeni QR kod gösterilir. Yeni uygulamanın kodu doğrulanana kadar eskisi geçerli kalır; yarıda bırakılan
  değiştirme hiçbir şeyi bozmaz. Doğrulanınca eski uygulamanın kodları ve eski kurtarma kodları geçersiz olur, 10 yeni kurtarma kodu verilir,
  diğer oturumlar kapanır ve o oturumların telefonları silinir.
- **Kapat**: girişte yalnız parola sorulur. Kurtarma kodları geçersiz olur, diğer oturumlar kapanır ve o oturumların telefonları silinir. Hesap,
  zorunluluğun açık olduğu herhangi bir çalışma alanında Sahip ya da Yönetici ise ya da kurulumun yöneticisiyse (7.5) düğme görünmez, sunucu da reddeder (409
  `MFA_DISABLE_NOT_ALLOWED`; `TenantSecurityPolicy.cs` › `RequiresMfaOfUserAsync`). Doğrulama açık değilse de reddeder (409 `MFA_NOT_ENABLED`), oturum
  kapatmaz.
- **Kurtarma Kodlarını Yenile**: 10 yeni kod verilir, eskilerin hepsi geçersiz olur. Oturumlar açık kalır.

Yanlış parola ve yanlış kod, hatalı giriş gibi sayılır (`PasswordCheck.cs` › `RegisterFailureAsync`): art arda 5 yanlışta o ağdan giriş bir süre
engellenir. Yanlış kod, kurulumun son adımındaki yeni uygulamanın kodu da, ayrıca oturum içinde sayılır; 5. yanlışta oturum kapanır
(`MfaAttemptPolicy.cs` › `RegisterFailure`). İlk kurulumda da böyledir: 5 yanlış kod oturumu kapatır ve o ağdan girişi 15 dakika engeller. Her işlem ve her
yanlış deneme denetim kaydına yazılır; parola, kod ve gizli anahtar yazılmaz. Sunucu kurtarma kodlarının yalnız özetini saklar. Bu işlemler
için bildirim ya da e-posta gitmez.

**Sahip ve Yöneticiler İçin Zorunlu** (aynı bölümde, yalnız Sahip ve Yönetici görür; varsayılan **kapalı**): açıkken doğrulaması olmayan Sahip ya da
Yönetici giriş yapar, okur ve kurulumu yapar, ama başka hiçbir şeyi değiştiremez (403 `MFA_ENROLLMENT_REQUIRED`;
`ElevatedRoleMfaMiddleware.cs` › `ElevatedRoleMfaMiddleware`). Yalnız Sahip, parolasını (doğrulama açıksa kodunu da) girerek **Zorunlu Kıl** ya da
**Zorunluluğu Kaldır** ile değiştirir; açmak için önce kendi doğrulaması etkin olmalıdır (`SecurityPolicyEndpoints.cs` › `SaveAsync`). Sunucu ayarı
`Security:RequireMfaForElevatedRoles` aynı kuralı panelden bağımsız açar; o zaman kartta "Sunucuda Açık" yazar.

**Uygulama Kilidi** (yalnız iOS uygulamasında, Authenticator bölümünün altında): **Face ID İle Kilitle** açıkken uygulama açıldığında ve
arka planda en az bir dakika kaldıktan sonra dönüldüğünde (`AppLock.swift` › `gracePeriod`) Face ID ya da telefon parolası sorulur (`AppLockSection.tsx` › `AppLockSection`). Ayar o telefonda durur, hesaba yazılmaz;
panel oturumunun kuralları değişmez. Kilit ekranında logo, "Uygulama Kilitli" yazısı, telefonun kullandığı yöntemi (Face ID, Touch ID ya da telefon parolası)
adıyla söyleyen neden ve düğme durur; doğrulama tamamlanmazsa bunu yazar (`LockCover.swift` › `LockCoverViewController`). Uygulama değiştiricide kilitli değilken yalnız logo,
kilitliyken kilit kartı da görünür (`AppLock.swift` › `showCover`).

**Parola**: herkes, Salt Okunur da, kendi parolasını **Parolayı Değiştir** penceresinden değiştirir (`PasswordSection.tsx` › `PasswordSection`):
Geçerli Parola, Yeni Parola, Yeni Parola (Tekrar). Yeni parola 15-64 karakterdir, büyük ve küçük harf, rakam ve simge içerir, geçerli
paroladan farklıdır; yaygın, ardışık ya da adı veya e-postayı içeren parola kabul edilmez (`PasswordPolicy.cs` › `IsAcceptable`). Yanlış
geçerli parola, hatalı giriş gibi sayılır. Değişince (`AuthEndpoints.cs` › `ChangePasswordAsync`; hepsi tek adımda: biri
yapılamazsa parola da eskisi gibi kalır):

- Kişinin diğer bütün oturumları kapanır, bu cihazdaki oturum sürer. Doğrulama açıksa ve bu oturumda henüz kod girilmediyse panel
  önce iki adımlı doğrulama ekranını gösterir.
- Bütün telefonlarının bildirim kaydı silinir. Değişiklik iPhone uygulamasında yapıldıysa ve bildirimler açıksa o telefon sorulmadan
  yeniden kaydolur; diğer telefonlar yeniden giriş ister.

**Yeni Cihazdan Giriş**: hesabın son 90 günde giriş yapmadığı bir cihaz ya da ağdan tamamlanan giriş kişinin bildirimlerine, Sahip ve
Yöneticide çalışma alanının alarm e-postası kuruluysa e-postaya da düşer. 90 gündür hiç giriş yapılmadıysa hesabın bütün geçmişine bakılır; hesabın
ilk girişi bildirilmez (`NewSignInNotice.cs` › `AfterSignInAsync`).

**Oturumlar**: aktif oturumlar ("Bu Cihaz" en üstte; son etkinlik ve bitiş zamanı İstanbul saatiyle) ve ayrı listede kapalı
oturumlar. İşlemler: **Oturumu Sonlandır**, **Diğer Tüm Oturumları Kapat**, **Kaydı Sil**, **Kapalı Oturumları Sil**; hepsi
onay penceresiyle. Sonlandırmak o cihazın bağlantısını ve
telefonsa bildirimlerini keser (aşağıda); kaydı silmek yalnız geçmiş satırını kaldırır. (canlı: 2 aktif.)

**Telefon bildirim kaydı** (`PushEndpoints.cs` › `MapPushEndpoints`; `PushDeviceStore.cs` › `PushDeviceStore`): sunucu, iOS uygulamasının
bildirim alacağı telefonları kişi ve çalışma alanı başına tutar (`ops.push_devices`), en çok **10** telefon; on birincide en uzun süredir
görülmeyen gider. Bir telefonun tek sahibi vardır: başka kullanıcı ya da çalışma alanıyla kaydolunca öncekinin kaydı ve bekleyen
gönderimleri silinir. Telefonun anahtarı gizlidir; hiçbir yanıtta ve logda yer almaz. Kişi beş türü tek tek açıp kapatır: Yeni Siparişler, İptal Edilen
Siparişler, İşlem Hataları, Fatura Hataları (açık gelir) ve yalnız Sahip ile Yönetici'ye sunulan Okunamayan Siparişler (kapalı gelir).

- Her kayıt, telefonun son kaydolduğu oturuma bağlıdır. Uygulama her açılışta, uygulamaya her dönüşte ve yeniden girişte kaydını
  yeniler (`PushSettingsService.cs` › `RegisterDeviceAsync`); kapanmış oturumdan kayıt kabul edilmez.
- **Oturumu Sonlandır**, **Diğer Tüm Oturumları Kapat** ve Authenticator’ı kurmak, değiştirmek ya da kapatmak, kapattıkları oturumların telefonlarının kaydını siler
  (`PushDeviceStore.cs` › `RemoveForSessionsAsync`): o telefona bildirim gitmez, telefonda yeniden giriş yapılınca geri gelir. Bu
  cihazın oturumundaki telefon ve oturumu bilinmeyen kayıt (oturum tutulmadan önce kaydolmuş, o günden beri açılmamış) kalır.
  Onay pencereleri bunu söyler; **Diğer Tüm Oturumları Kapat** süresi dolmuş ama listede Aktif duran oturumu da kapatır.
- **Yönetici başkasının oturumunu kapatınca** da aynı kural işler; oturumlar ve telefonları tek adımda gider, biri yapılamazsa öteki de
  kalır (`SessionEnd.cs` › `WithPhonesAsync`). Kullanıcılar'daki **Oturumları Kapat** ve bir Sahip ya da Yönetici'nin rolünü değiştirmek, kişinin
  yalnız bu çalışma alanındaki oturumlarını kapatır: öteki çalışma alanlarındaki oturumları ve telefonları kalır. **İki Adımlı
  Doğrulamayı Sıfırla** (sunucudaki acil sıfırlaması da) bütün oturumlarını kapatır. **Paneli Tamamen Sıfırla** bu çalışma alanının bu
  oturum dışındaki bütün oturumlarını kapatır (`PanelFactoryResetService.cs` › `EndOtherSessionsAsync`). Kullanıcılar'daki işlemlerin denetim
  kaydı kapanan oturum ve silinen telefon sayısını yazar.
- Kaydı silen öteki işlemler: o telefondan çıkış yapmak (oturumun süresi dolmuş olsa da), üyeliği **Pasife Al** (yalnız o çalışma alanındaki
  telefonlar) ve parolanın değişmesi (kendi değiştirmesi, yöneticinin sıfırlaması, sunucudaki acil sıfırlama; bütün çalışma alanlarındaki telefonlar).
- 5. yanlış kodla kapanan oturumun telefon kaydı oturumla birlikte silinir (`AuthEndpoints.cs` › `EndSessionAfterFailuresAsync`).
- Kapanmış oturumdan geriye kalan telefona da bildirim gitmez (telefonunu bildirmeden yapılan çıkış, kaydı silinmiş oturum); kaydını bildirim
  gönderen tur siler, 15 saniyede bir (`PushDeviceStore.cs` › `RemoveOfEndedSessionsAsync`). Telefonda yeniden giriş yapılınca bildirimler geri
  gelir. Sunucuda Apple anahtarı kurulu değilken tur çalışmaz, kayıt durur.
- Silmeyenler: oturumun süresinin dolması (uygulama günlerce açılmasa da bildirimler gelir), kurtarma kodlarını yenilemek ve oturum kapatmayan
  rol değişiklikleri.
- Bildirimleri imzalayan Apple anahtarı kurulumundur, çalışma alanının değil: panelde girilmez ve görünmez; panel yalnız kurulu olup
  olmadığını bilir (`PushSettingsService.cs` › `GetAsync`; `docs/CI-CD-DEPLOY.md` "Telefon bildirimlerinin APNs anahtarı").

**Alarm Bildirimleri** (`AlertEmailSection.tsx`): alarmlar bir Gmail hesabından e-postayla gönderilir. Kurulumun kendi çalışma alanının ayarı
Admin Paneli › Sunucu › **Alarm E-postası**'ndadır ve yalnız kurulumun yöneticisine açıktır (`EndpointRules.cs` ›
`RequireAdministratorInHostWorkspace`); sunucunun **sağlık izleme, yedek, deploy ve geri alma** alarmları bu ayarla gider. Öteki firmalar
kendi alarmlarını **Sistem Ayarları › Alarm Bildirimleri**'nden kurar (Sahip ve Yönetici).

- **Gönderen Gmail Adresi**; **Uygulama Şifresi** (Google'ın 16 harflik uygulama şifresi, hesap şifresi değil; sunucu hiç geri
  göndermez, ekranda "Kayıtlı" ve **Değiştir**); **Alıcılar** (en çok 5).
- Kaydetmek **parolanızı** (Authenticator açıksa kodu da) yeniden ister. Alıcılardan çıkarılan adrese, o ana kadarki gönderen
  hesaptan bir haber e-postası gider; gönderilemezse kayıt yine geçerlidir (`AlertEmailEndpoints.cs` › `SaveAsync`,
  `AlertRecipientNotice.cs`).
- **Test E-postası Gönder** yalnız kaydedilmiş ayarlarla çalışır. Kayıtlı uygulama şifresi okunamıyorsa (şifreleme anahtarı
  değişmiş) "Şifreyi yeniden girin ve kaydedin" der.
- Sunucu, kurulumdaki ilk sahip hesabının ayarlarını kullanır; başka bir çalışma alanının ayarları sunucu alarmlarını almaz,
  yalnız kendi güvenlik uyarılarını gönderir (yeni cihazdan giriş, alıcı değişikliği); bölümün açıklaması orada bunu söyler
  (`AlertEmailSettingsService.cs` › `HostTenantQuery`).
- Sunucu bu ayarların bir kopyasını tutar; panel çökse de alarm gider. Panel ayarı tek doğru kaynaktır; her alarmdan önce ve
  her deploy'da eşitlenir (`deploy/scripts/alert-settings-sync.sh`). Alarmı üretenler: sağlık izleme, başarısız yedek ya da
  tatbikat, başarısız/geri alınmış deploy (`deploy/scripts/send-alert.sh`). (canlı: ayar kayıtlı, 3 Kas.)
- E-posta logolu ve düzenlidir: başlık (iletinin ilk cümlesi), ileti, **Paneli Aç** düğmesi, altta kaynağı (Panel ya da Sunucu) ve
  İstanbul saatiyle tarihi. Logo iletinin içindedir, panel kapalıyken de görünür; HTML göstermeyen okuyucu düz metni gösterir. Sunucunun
  uyarıları ve aylık raporları da Türkçedir: ne olduğu ve ne yapılacağı (`deploy/scripts/alert-texts.sh`)
  (`AlertEmailContent.cs`, `deploy/scripts/alert-email/`).
- Gmail'in kabul etmediği bir alıcı ötekileri engellemez: panelin gönderdiği e-posta geçerli adreslere gider, test hangi adrese
  gitmediğini yazar (`AlertEmail.cs` › `SmtpDialogue`).

## 7.2 Veri › Veritabanı Temizliği
_Son doğrulama: 9 Aralık 2026._


Bütün sayfa (kategori sayıları, pazaryerleri listesi ve sıfırlama) yalnız **Sahip ve Yönetici**'ye açıktır; diğer roller
"Veritabanı temizliğini yalnız hesap sahibi ve yöneticiler görür ve yapar." uyarısını görür ve sayfa başka bir şey sormaz
(`DataResetSection.tsx` › `forbidden`; `RoleAuthorizationMiddleware.cs` › `ReadRoles`). Üç parça var. Kategori silme ve pazaryeri
sıfırlaması alt çubuktaki onay kelimesiyle çalışır: bazı veri türleri seçiliyse **Verileri sil**, **bütün veri türleri**
seçiliyse **PANELİ SIFIRLA**; Paneli Tamamen Sıfırla'nın kendi onay kelimesi de **PANELİ SIFIRLA**'dır.

**a) Kategori grupları** (19 kategori, `PanelFactoryResetInventory.cs` › `Groups`). Bağımlılık: Siparişler seçilince Faturalar da
seçilir; Ürünler seçilince Stok ve Fiyatlar da seçilir; bir kategori kaldırılınca ona bağlı olanlar da kalkar.
Kutular, kayıt sayıları okunana kadar seçilemez.

| Bölüm | Kategori | Silinenler (özet) |
|---|---|---|
| Satış ve Faturalar | Faturalar ve Belgeleri | Faturalar, satırları, gönderim denemeleri, pazaryerine teslim kayıtları, elle yüklenen fatura belgeleri, gizlenen paket listesi |
| | Siparişler, Paketler ve İadeler (Faturalar'ı da seçer) | Siparişler, satırlar, durum geçmişi, paketler, gönderi belgeleri, iade talepleri, kararları, kanıtları, iade stok işlemleri |
| | Müşteri Soruları | Sorular ve soru eşitleme durumu |
| | Soru Cevap Şablonları | Hazır cevaplar |
| | Finans, Hakediş ve Kargo Faturaları | Finans hareketleri, hakediş siparişleri, kargo faturası kalemleri, finans eşitleme durumu |
| Katalog | Stok ve Fiyatlar | Stok kalemleri ve hareketleri, rezervasyonlar, kanal teklifleri ve fiyatları, fiyat geçmişi. Sonra elle yazılan stok, varyantın stok kaydını yeniden açar (`MissingMainStock.cs` › `OpenAsync`) |
| | Ürün Seçenekleri | Seçenek grupları, değerleri, varyant bağları |
| | Ürünler (Stok'u da seçer) | Ürünler, varyantlar, görseller, özellik atamaları, etiket atamaları (etiket adları kalır), beden tabloları, pazaryeri bağları, ilan profilleri, içe aktarma oturumları. Sipariş satırları metnini korur, yalnız varyant bağı boşalır. |
| | Kategori Özellikleri | Özellik başlıkları ve değerleri, kategori gereksinimleri, özellik/değer eşlemeleri, eşleme şablonları |
| | Varsayılan Özellik Değerleri | Bağlantıların sabit özellik değerleri (Platform Varsayılanları; ör. Menşei) |
| | Kategori Listesi | Kategori ağacı ve eşlemeleri; ürünlerin kategori bağı boşalır |
| | Marka Listesi | Markalar ve marka eşlemeleri; ürünlerin marka bağı boşalır |
| Pazaryeri Kayıtları | Pazaryeri Referans Listeleri | İndirilen kategori, özellik ve marka listeleri |
| | Promosyon, Komisyon ve Reklam Dosyaları | Komisyon tarifeleri, promosyon dosyaları, reklam raporları |
| Sistem Kayıtları | İşlem Takibi | Bütün işler ve denemeleri (çalışan sıfırlama işi hariç), mutabakat, dış işlem kayıtları, **değişiklik olayları** (iç olaylar; eskiden Bildirimler'deydi, `PanelFactoryResetInventory.cs` › `Jobs`), **eşitleme imleçleri** (sonraki eşitleme baştan başlar), bağlantı beklemeleri (`PanelFactoryResetService.cs` › `CleanUpConnectionsAsync`) |
| | Loglar (**yalnız hesap sahibi**) | API istek kayıtları, **yapay zekâ kullanım kaydı**, ürün etkinlik logu (Ürün Hareketleri), fiyat/stok gönderim logu, gelen webhook kayıtları. **Denetim kaydı (`ops.audit_logs`) silinmez** (SEC-002, 6 Ara 2026; `docs/SAKLAMA-SURELERI.md`). Yöneticiye 403 `OWNER_REQUIRED`; bütün türleri içerdiği için Paneli Tamamen Sıfırla da yalnız sahibe açık. |
| | Bildirimler | Sorun kayıtları ve alarmlar, **bildirim merkezi** (`ops.panel_notifications`); iş bitince **bu tarayıcıdaki** zil geçmişi de silinir (`PanelFactoryResetInventory.cs` › `Notifications`) |
| | Raporlar ve Özet Tabloları | Pano özeti, günlük ciro, düşük stok, eşitleme durumu; sonra yeniden hesaplanır |
| | Eski Bağlantı Kayıtları ve İptal Edilmiş Anahtarlar | Silinmiş bağlantıların kalan ayar satırları ve satırın kendisi, iptal edilmiş anahtarlar (`PanelFactoryResetService.cs` › `CleanUpLegacyConnectionsAsync`). 12 Kas'tan beri bunları saatlik temizlik de kendiliğinden siler; kategori çoğunlukla boş gelir. |

**Nasıl çalışır** (`PanelFactoryResetService.cs` › `RunAsync`):

- Tek bir `PANEL_FACTORY_RESET` işi kuyruğa girer; önce hesabın bekleyen işlerini iptal eder (Faturalar ya da İşlem Takibi silinmiyorsa bekleyen
  fatura işleri kalır ve sonra sürer; yalnız İşlem Takibi siliniyorsa bekleyen faturalar yeniden gönderilebilir olur), çalışanların bitmesini en çok 2
  dk bekler (bitmezse 30 sn sonra yeniden dener). Sürerken hesabın başka hiçbir işi başlamaz.
- Her bağlantının eşitleme kilitleri alınır; tablolar 20.000 satırlık partilerle, önce alt sonra üst tablolar silinir.
- Silinen kayıtların kullandığı ve başka hiçbir kaydın kullanmadığı dosyalar işaretlenir; saatlik temizlik siler.
- **Pazaryerine ve e-fatura sağlayıcısına hiçbir şey gönderilmez.**
- Sıfırlama **kendi izlerini kalan kayıt saymaz**: kendi işi ve denemesi, tek denetim satırı, çıkardığı olaylar ve yeniden
  kurulan boş pano özeti sayılan "kalan" kayıtlara girmez.
- Denetim kaydına iki satır yazılır: istekte `PANEL_RESET_REQUESTED` (kim, ne zaman, hangi türler), bitince
  `PANEL_FACTORY_RESET` / `PANEL_DATA_RESET` (türler, toplam ve tür başına silinen kayıt sayısı). Worker'ın kendi yeniden
  denemesi (meşgul bekleme, geçici hata) kaldığı yerden devam eder; **yarım kalan bir sıfırlama İşlem Takibi'nden Manuel
  Yeniden Dene ile çalıştırılamaz** (IND-004, 409 `JOB_RETRY_NEEDS_CONFIRMATION`): yenisi onay ve parolayla buradan
  başlatılır. Bağlantı Tam Sıfırlaması (`CONNECTION_FULL_RESET`) için de aynı kural geçerli. İlerleme sayfanın altındaki
  "Sıfırlama İlerlemesi" alanında.
- **Bütün veri türleri seçilirse** bu Paneli Tamamen Sıfırla'dır: bu oturum dışındaki **bütün oturumlar kapanır** (telefonlarına bildirim de gitmez), dosyaların
  tamamı silinir. Sayfa bunu onay kutusundan önce kalın uyarıyla söyler ("Bütün veri türleri seçili: bu, Paneli Tamamen Sıfırla
  demektir…") ve **PANELİ SIFIRLA** ister; sunucu bu durumda "Verileri sil" kelimesini reddeder
  (`PanelFactoryResetService.cs` › `RequestAsync`; `panel-factory-reset.ts` › `dataResetConfirmWord`).
- Listede olmayan bir tablo varsa sıfırlama durur (`PANEL_RESET_UNCLASSIFIED`); sistem tahmin yürütmez.

**b) Pazaryerleri (toplu Tam Sıfırlama).** Silinmemiş ve gizlenmemiş her pazaryeri bağlantısı listelenir; E-Faturam listede
yoktur (onun kayıtları faturalardır). Pasif bağlantının satırında "Bağlantı pasif." yazar. Seçilen bağlantının Tam
Sıfırlaması 2.7'deki listeyi siler (**eşleme şablonlarını ve Platform Varsayılanları'nı da**; kural 10.6); bağlantı ayarları korunur. Satırdaki sayı ürün bağlarını toplama katmaz;
sayı alınamadıysa satırda "Sayı alınamadı" yazar, kutusu kapalı kalır ve **Tümünü Seç** o pazaryerini seçmez. Bağlantının
Tam Sıfırlama sayıları ve ilerlemesi de yalnız Sahip ve Yönetici içindir (`RoleAuthorizationMiddleware.cs` › `ReadRoles`). Sayfadaki
bilgi kutusu "Yukarıdaki veri türleri bütün pazaryerleri için birlikte silinir. Yalnız bir pazaryerinin kayıtları için Pazaryerleri
bölümünü ya da Entegrasyonlar sayfasında bağlantının Verileri Sıfırla menüsünü kullanın." der.

- Önce pazaryerleri sıfırlanır, **sırayla**, her biri bitene kadar 2,5 sn'de bir izlenerek; **biri başarısız olursa** kalanlar
  ve kategori silme hiç başlamaz; başlatmasının sonucu bilinmeyen ya da durumu okunamayan bağlantıda da kalanlar başlamaz (o
  bağlantının silmesi arka planda sürüyor olabilir); sonra kategori silme başlar. Sayfadan çıkılırsa izleme durur, başlamış sunucu işi sürer
  (`marketplace-bulk-reset.ts` › `runMarketplaceResets`).
- (canlı: 12 Kas'ta 6 `CONNECTION_FULL_RESET` başarılı.)

**c) Paneli Tamamen Sıfırla** (sayfanın en altı, `PanelFactoryResetSection.tsx`):

- Onay kelimesi **PANELİ SIFIRLA**. Türkçe büyük harfe çevrilerek karşılaştırılır; baş/son ve çift boşluklar yok sayılır:
  "paneli sıfırla" kabul edilir, noktasız "PANELI SIFIRLA" reddedilir (`PanelFactoryResetService.cs` › `NormalizeConfirmation`).
- 19 kategorinin tamamını seçmekle aynı iştir (sunucu ikisini ayırmaz). **Silinenler** listesi kategori sayılarını gösterir.
- **Kalanlar** listesi: "Hesap, kullanıcılar ve bu oturum", "Entegrasyon bağlantıları ve giriş bilgileri", "Sistem ayarları",
  "Ürün etiketlerinin adları (ürünlerdeki atamaları silinir)", "Denetim kaydı (kim, ne zaman, ne yaptı)"
  (`PanelFactoryResetInventory.cs` › `KeptForPanel`).
- Uyarılar: **Geri alınamaz** notu sade metindir (yalnız uyarı simgesi, sarı bant yok; `DataResetSection.tsx` › `SettingsDataReset`; `PanelFactoryResetSection.tsx` › `PanelFactoryResetSection`; `settings-sade.css` › `ss-dr-note`); bu oturum açık kalır, diğer cihazlardaki oturumlar kapanır, bu oturumlardan kayıtlı telefonlara bildirim de gitmez. **Açık bağlantılar sıfırlamadan sonra
  pazaryerinin izin verdiği tarih aralığındaki siparişleri yeniden çeker**; hiç veri gelmesin isteniyorsa önce bağlantılar
  kapatılmalı.

**d) İşleyiş ayarları veri değildir** (sahibin kuralı). Aşağıdakiler hiçbir sıfırlamada silinmez ve Kalanlar listesinde de
anılmaz (`PanelFactoryResetInventory.cs`):

| Ayar | Tablo |
|---|---|
| Stok kuralları | `inventory.connection_inventory_policies` |
| Depo tanımları | `inventory.inventory_locations` |
| Eşitleme kuralları (akışlar) | `integration.connection_sync_policies` |
| Stok ve Fiyat Kontrolü zamanlaması | `integration.full_stock_reconcile_schedules` |
| Yetenek ve webhook kaydı | `integration.platform_capabilities`, `integration.webhook_subscriptions` |
| Fatura kuralları | `billing.invoice_policies` |
| Mağaza masraf tutarları | `integration.store_cost_figures` |

Stok kurallarını ve depo eşleşmelerini yazan bir ekran ya da kod yoktur: kayıt varsa okunur (yeni teklifin varsayılan Güvenlik
Stoğu, Shopify depo stoğunun iç depoyla eşleşmesi), yoksa Güvenlik Stoğu 0 sayılır ve depo eşleşmesiz kalır.
`sales.cargo_provider_mappings` bir ayar değildir: hiçbir kod onu yazmaz ya da okumaz (boş tablo; sıfırlama onu silmez, Bağlantıyı
Sil ve saatlik temizlik bağlantının satırlarını siler).

İstisna: **silinmiş** bir bağlantının bu ayarları, bağlantıyla birlikte kalkar (Bağlantıyı Sil ve saatlik temizlik; 2.7). Açık
ve pasif bağlantıların ayarlarına dokunulmaz.

## 7.3 Yapay Zekâ ve Kargo Ayarları
_Son doğrulama: 9 Aralık 2026._

**Yapay Zekâ** (`AiSettingsSection.tsx`; `AiEndpoints.cs`):

- **Claude API Anahtarı**: hesabın kendi Anthropic anahtarı; şifreli saklanır, gösterilmez ("Kayıtlı" / **Değiştir**). Anahtar
  değişirse eski anahtarla yüklenen beceriler unutulur; **Beceriyi Yükle** ile yeniden yüklenmeli.
- **Varsayılan Model** (fiyat 1 milyon token başına girdi / çıktı): Claude Sonnet 5.5 (varsayılan) 2 $ / 10 $; Claude Opus 5.5
  4 $ / 20 $; Claude Haiku 5.5 0,10 $ / 0,50 $, 100 bin token'ı aşan istekte 0,50 $ / 2,50 $ (`ClaudeService.cs` › `ClaudePricing`). Her özellik bu tek modeli kullanır. (canlı:
  `claude-sonnet-5-5`.) Fiyatı bilinmeyen model, listedeki en pahalı fiyatla (10 $ / 50 $) sayılır.
- **Bağlantıyı Sına**: kayıtlı anahtar ve modelle küçük bir istek gönderir.
- **Beceriler** (Claude'a yüklenen talimat paketi): şimdilik yalnız **Beden Tablosu** (3.7). **Beceriyi Yükle** / **Beceriyi
  Güncelle** (`.skill` ya da `.zip`, en çok 10 MB); **Panelle Gelen Sürümü Yükle** yalnız hiç yükleme yapılmadıysa. Panelle
  gelen kopya koddakinden eskiyse "Güncel Değil".
- Beden tablosu üretimini İşletme rolü de yapabilir; ayarları yalnız Sahip ve Yönetici görür.
- **Kullanım Kaydı** (son 50 çağrı): Tarih, Özellik (Bağlantı Sınaması, Beceri Yükleme, Beden Tablosu), Kişi, Konu, Token,
  Maliyet, Durum (Başarılı / Başarısız / İptal Edildi). **Maliyet tahminidir**: liste fiyatı × token; Anthropic'in ayrıca
  faturaladığı kod çalıştırma süresi dahil değildir. Başarısız çağrı da ücret yazar. "Loglar" kategorisiyle silinir. (canlı: 7
  çağrı; 12 Kas'ta 3 başarısız Beden Tablosu çağrısı toplam 0,2604 $.)

**Kargo Ayarları** (`ShippingLabelSection.tsx`):

- **Gönderici ve Yazdırma**: Gönderici Adı (bir ad kaydedilene kadar çalışma alanının adı), Varsayılan Kargo Çıktısı (A4 / Sticker), Gönderici Adresi, A4 Sayfa Düzeni (1, 2
  ya da 4 etiket), **A4 Yazdırma Butonunu Göster** / **Sticker Yazdırma Butonunu Göster**.
- **Etiket Ölçüleri**: Sticker genişlik/yükseklik 40–300 mm; Bloklar Arası Boşluk 0–20 mm; **Müşteri İletişim Alanını Göster**.
- **Etiket Tasarımı**: sürükle-bırak tasarım alanı. Bloklar: Takip Barkodu, Teslimat Adresi, Paket / Sipariş Bilgileri, Paket
  Barkodu, Gönderici ve Kargo Bilgileri, Özel İçerik Bloğu. Blok ayarları: hizalama, başlık biçimi, satırda 1–3 alan, çerçeve,
  yazı boyutu, büyük harf, **Yazıyı Kutuya Sığdır**, barkod numarası, döndürme (köşe tutamacıyla derece derece, düğmelerle 90°). Klavye: Tab ile blok seçilir, oklarla taşınır
  (Shift ile 5 kat). Özelliklerin **Barkod** sekmesi yalnız barkod bloklarında dolar: **Alan**, bloğu Takip Barkodu ile Paket Barkodu arasında çevirir, elle
  yazılmamış başlığı da onunla değişir. **Düzeni Toparla**; **Varsayılanı Yükle** (Sticker için Trendyol Express 100 × 100 mm'ye benzer).
  Taşma riskinde "Baskıda Sorun Çıkabilir". Kayıt düğmesi **Ayarları Kaydet** (hesaba yazılır);
  hesabın kargo ayarları sunucudan okunamadıysa kaydetme sunulmaz, ekrandaki geçici ayarlar hesaba yazılmaz.
- **Kenar durum**: **Şablon Kaydet** ile kaydedilen tasarım şablonları **hesaba** kaydedilir (hesap başına tek liste,
  `/settings/shipping-label-templates`); bütün cihazlarda görünür. Aynı adda bir şablon varsa pencere bunu yazar ve kayıt ancak
  **Üzerine Yaz** ile yapılır. Şablon seçmek Gönderici Adı ve Adresi'ni değiştirmez. Bu tarayıcıda eskiden kalmış bir şablon kopyası varsa hesabın
  listesi okunurken bir kez hesaba taşınır (`shipping-label-templates.ts` › `mergeShippingLabelTemplates`). Hesapta kargo ayarı yoksa tarayıcıda kalmış eski kopya bir kez sunucuya aktarılır; Sahip ya da Yönetici değilseniz
  bu aktarma **hiç denenmez**: sunucu reddedeceği için istek gönderilmez, tarayıcıdaki kopya ekranda kalır (`shipping-settings.ts` › `useShippingLabelSettings`).
  Tarayıcıda kalmış kopyalar (etiket ayarı, şablonlar, Hızlı Güncelle seçimi, yazdırılan etiketler, Fiyat Hesapla'ya yazılan değerler) kurulumun kendi çalışma alanınındır; o tarayıcıda ilk
  giriş yapan hesap alır: başka bir hesap girince ne ekranda görünür ne taşınır (`storage-scope.ts` › `ownsDeviceCopies`).

## 7.4 Görünüm ve Bildirimler (zil)
_Son doğrulama: 9 Aralık 2026._

**Görünüm** (`AppearanceSection.tsx`):

- **Okunabilirlik ve Tema**: Font Tipi (Inter, Sistem Yazı Tipi, Segoe UI, Arial); Yazı Boyutu (Çok Küçük … Ekstra Büyük);
  Tema (Ravencia — Aydınlık, Ravencia — Grafit, kayıtlı temalar). Değişiklikler önce **önizleme**dir; **Görünüm Ayarlarını
  Kaydet** gerekir, kaydetmeden çıkılırsa eski görünüm döner. Kayıtlı görünüm sunucudan okunamadıysa kaydetme sunulmaz.
- **Renk Paleti**: 20 renk değişkeni; düzenlenen palet o an seçili temanınkidir.
- **Kayıtlı Temalar**: ad (en çok 60 karakter) + **Renk Temasını Kaydet** — **anında** hesaba yazılır. Varsayılan tema silinemez.
  Zemini yazısından açık olan tema açık temanın, ötekiler koyu temanın renklerine uygulanır (`AppearanceSection.tsx` › `paletteTheme`).
  Önizlenen tema silinince kayıtlı renkler geri gelir; silinen tema kayıtlı görünümün kendisiyse varsayılan renkler gelir.
- **Bildirimler**: Başarılı, Bekliyor, Başarısız örnekleri; bu örnekler geçmişe yazılmaz.
- Font, boyut, renkler ve kayıtlı temalar **hesap düzeyindedir**; açık/koyu tema seçimi **tarayıcı başınadır**.

**Dört ayrı bildirim türü vardır, karıştırılmamalı:**

1. **Zil (Bildirim geçmişi)** — görünen liste tarayıcıda tutulur (`notifications.ts` › `capNotificationHistory`); zilin gösterdiği her bildirimin, okundu ve temizlendi bilgisinin bir kopyası ayrıca sunucuya gider ve **7 gün** **İşlem Takibi › Bildirimler**'de durur (6.10); zilden kaldırmak yalnız zilden kaldırır:
   - Hesap ve kullanıcı başına ayrı; başka cihazda görünmez; her türde en çok **20** kayıt (kendi sorunlarınız, kendi diğer bildirimleriniz ve sunucudan gelen her bildirim türü ayrı sayılır: 20 sipariş bir sorunu listeden düşüremez); 5 dakika içinde tekrarlanan aynı bildirim
     tek kayıtta birleşir ("N×").
   - Yazılanlar: her hata; sonuç doğuran başarılar (gönderim, iade kararı, fatura, etiket, kargo, paket, stok, yayın, silme,
     oturum, eşitleme, aktarım). Form doğrulama, önizleme, kopyalama ve "kuyruğa alındı" gibi ilerleme mesajları yalnız ekranda
     görünür.
   - Panel (sahip kararı, 27 Ara 2026): üstte dört sekme, her birinde okunmamış sayısı: **Tümü**, **Sorunlar** (hata ve uyarılar), **Siparişler**
     (yeni ve iptal edilen sipariş), **Bilgiler** (kalan her şey: yapılan işlerin sonucu, iade kabulü, soru yanıtı ve fatura sonucu da)
     (`notification-kind.ts` › `bellKind`). Zilin üstündeki sayı bütün okunmamışlardır.
   - Kayıtlar tek akışta, yeniden eskiye, Bugün / Dün / tarih başlıkları altındadır; her satır aynı görünür, türünü logonun köşesindeki küçük yuvarlak
     işaret söyler. İşaret sekmesinin çizgi ikonudur (Sorunlar ünlem, Siparişler menüdeki kutu, Bilgiler "i"; `BellKindIcon.tsx`, 16 piksele göre, 2 piksellik çizgilerle çizilidir: ince çizgiyi ekran kartı %100 ölçekli ekranda basamaklı çizer); yalnız sorununki kırmızıdır. Pazaryeri olmayan bildirimin ikonu
     İşlem Takibi satırlarındaki gibi koyu zeminli, ince çerçeveli karededir. Kapalı satırın metni en çok iki satırdır. Tümü'nde aynı gün art arda gelen yeni siparişler tek satırda toplanır ("3 Yeni Sipariş"), basınca açılır
     (`notification-stream.ts` › `notificationStream`).
   - Satırın neresine basılırsa basılsın ayrıntısı yerinde açılır, yeniden basınca kapanır (gidilecek sayfa ve **Kaldır** orada) ve bildirim okundu olur; satırın sağındaki yuvarlak düğme okundu ile
     okunmadı arasında değiştirir. **Yalnız Okunmamış** anahtarı her sekmede çalışır; açıkken okunan satır, sekme ya da anahtar değişene kadar yerinde kalır.
   - **Hepsini Okundu Yap** yalnız açık sekmeye uygulanır. **Okunmuşları Temizle** açık sekmenin okunmuş satırlarını kaldırır; okunmamışa ve sorunlara
     dokunmaz (sorun tek tek Kaldır ile kalkar). Üçünde de 7 saniye **Geri Al** çıkar; kaldırma sunucuya bu süre bitince ya da pencere kapanınca
     yazılır (`NotificationPanel.tsx` › `NotificationPanel`; `useUndoOffer.ts` › `useUndoOffer`; `notifications.ts` › `removeNotifications`).
   - **Sunucudan gelen dikkat bildirimleri** 5 dakikada bir okunur (`App.tsx` › `attentionNotices`). Veritabanına yazılmaz, her okumada
     durumdan hesaplanır (`AttentionNoticeService.cs` › `ListAsync`). İki türdür: (1) ürün onay kontrolünün süresi dolduğunda — **Ürüne Git** ya da **İşlem
     Takibine Git**; (2) Google Drive yedeği durduğunda (Google yetkisi geçersiz ya da gönderim art arda başarısız) —
     **Ayarlara Git** (Admin Paneli › Sunucu › Yedek); kurulumun yöneticisinde bu, kendi zilinde değil Admin Paneli'nin zilindedir (7.5). Aynı çalışma
     alanında Admin Paneli olmayan kişi bildirimi bağlantısız görür; bildirim kurulumun yöneticisine haber vermesini söyler. Art arda başarısız okuma artık dikkat bildirimi değil, operasyonel sorundur (aşağıda). Neden ortadan kalkınca kendiliğinden kaybolur; temizlenen bildirim, sorun yeniden başlamadıkça çıkmaz.
   - **Eşleşmeyen ürün bildirimi** ("N11: 12 Ürün Eşleşmedi"): çekim ya da Ürün Eşleme bitince mağaza başına tek satır, Bilgiler sekmesinde; aynı sorunları
     tek tek çalmaz (3. bölüm, Ürün Eşleme; `UnmatchedListingNoticePolicy.cs` › `UnmatchedListingNoticePolicy`).
2. **Operasyonel sorunlar** (sunucuda kayıtlı sorunlar; Açık / Kabul Edildi / Çözüldü): zilin kendi geçmişinden ayrıdır; zil her sorunu açıldığında bir kez haber verir
   (Görüldü işaretli sorun için hiç; `OperationalIssueAlerts.cs` › `OperationalIssueAlerts`), sorunun kendisi İşlem Takibi › Sorunlar'da ve
   ilgili ekranlarda durur (webhook paneli, fiyat-stok izleme, iş ayrıntısındaki hata nedenleri). 30 gün görülmeyen açık sorun çözüldü sayılır
   (sipariş aktarılamadı, Trendyol fiyat reddi, eşitlemenin durumdan türettiği sorunlar ve sizden iş bekleyen "Fatura Düzeltme Gerekli"
   ile "İade Belgesi Gerekli" hariç: bu ikisi iş yapılana ya da Çözüldü denene kadar açık kalır; eşleşmeyen pazaryeri ürünü, boş kalan
   Web Color ve stoktan düşülemeyen sipariş de düzelene kadar açık kalır, sahip kararı 25 Ara 2026; Hepsiburada siparişinin panelde olmayan satırı; Eşleşmeyen Satış, panele alınamayan ürün
   ve kodu birden çok panel ürününde bulunan ilan da öyle: ilan yeniden okunup alınınca ya da kodları tek ürüne düşünce kapanır; ilanının kimliğini
   söylemeyen kayıt yaşla kapanır);
   çözülmüş sorun 30 gün sonra silinir (`OperationalIssueRetentionService.cs` › `ResolveStaleAsync`). (canlı, 12 Kas: 1311 açık, 9933 çözülmüş;
   başta `PRODUCT_WEBCOLOR_MAPPING_REQUIRED` 734, `ORDER_LINE_VARIANT_UNMATCHED` 550.) Açık sorun yalnız iki durumda
   kendiliğinden çözülür: **konusu yok** (anahtarındaki panel varyantı ya da pazaryeri bağlantısı silinmiş) ya da **koşul
   artık geçerli değil** (uyarıyı yazan kontrolün kendi şartı artık tutmuyor: "birden fazla karta düştü" uyarısının ürün
   bağlantısı kuruldu; doğrulamanın gözlem dönemi bitti; KDV'si bilinmeyen tekliflerin modellerine KDV girildi, `OFFER_VAT_UNKNOWN`; eşleşmeyen
   pazaryeri ürününün ya da varyantının bağlantısı kuruldu ya da ilanın bir modele bağlı olduğu kesinleşti (renk kartları aynı modelin); rengin Web Color eşlemesi ürünün kategorisini satan her mağazada yapıldı, ürün
   kartında Web Color seçildi, eksik renk panele eklendi
   ya da varyant, Web Color alanı olan ve varyantın bağlı olduğu her pazaryerinde yayında: `WebColorIssues.cs` › `ResolveSettledAsync`). Aynı günlük bakım şunları da kapatır: panel özelliğinde
   artık bulunan ve varyanta (ya da ürün kartının ortak özelliklerine) atanmış değer, düzeltilen ya da değiştirilen kategori eşleştirmesi, kodu
   reddedilen varyantı kalmayan mağaza. Bütünüyle reddedilen sipariş okumasının uyarısını kapatmaz: kayıt hangi paketin reddedildiğini tutmaz,
   siparişin sonraki okuması da onu kanıtlamaz. Kapalı fiyat anahtarı yüzünden bekletilen stok ile stok kaydı eksik
   teklif uyarısını 15 dakikalık stok taraması kapatır, gönderilecek değişiklik bulmasa da; stok kaydı uyarısı için okuduğu tekliflerin hepsinin
   stok kaydı olmalıdır; eksik varken tarama uyarıyı her turda yeniler, yaşından kapanmaz (`PriceStockLineIssues.cs` › `CloseEqualNotSentAsync`, `TrendyolWriteComposers.cs` › `MissingInventorySkus`). Pazaryerinin bütün ürün listesini
   baştan sona okuyan çekim, listede artık olmayan ürünün "eşleşmedi" kaydını da kapatır (Trendyol'da onay bekleyenler dahil okunduysa;
   `UnmatchedListingIssues.cs` › `ResolveGoneAsync`). Aynı çekim, listede artık olmayan ilanın "panele alınamadı" ve kod çakışması kaydını da
   kapatır. Pazaryerinin fiyat ya da stok reddi (ve cevabı okunamayan gönderimin kaydı), kodun o mağazadaki bütün bağları kopuk (sahibin kaldırdığı) ya da bulunamadı
   durumundaysa da kapanır: panel bu koda artık hiçbir gönderim yapmadığı için reddi başka bir şey kapatamaz (`refusal-link-gone`; iki kez
   reddedilen kodun kaydı açık kalır, bulunamayan ilanın kendi kaydı ayrıca durur). Her kural tek bir sorun koduna bağlıdır (bu ret kuralı kaydın anahtarına bakar, çünkü kodu pazaryerinin cümlesidir); kuralı olmayan koda
   dokunulmaz (kod çakışması, yanlış varyanta bağlı ilan, başarısız aktarım, varyantı duran PttAVM renk uyarısı bunlardan:
   onları bir sonraki aktarım kendisi çözer). Ürün/bağlantı silmede ve günlük bakımda (worker açılışından 15 dk sonra, sonra
   günde bir; `Worker:IssueRetention:ResolveOrphaned=false` kapatır; 500'lük partiler, kural başına geçişte en çok 10 parti)
   çalışır; kayıt silinmez, özetine "Otomatik kapatıldı (sistem, …): konu artık yok / koşul artık geçerli değil" eklenir,
   aynı anahtarla yeniden görülürse yeniden açılır (`OrphanedOperationalIssues.cs` › `OrphanedOperationalIssues`, tarama 23 Kas).
3. **Alarm** — sunucunun e-postayla (ya da Telegram/Slack ile) gönderdiği operatör uyarısı (7.1). Zil ile bağlantısı yoktur.
4. **Telefon bildirimleri** — iPhone uygulamasına, uygulama kapalıyken de gelen bildirimler; **Güvenlik ve Oturumlar › Telefon
   Bildirimleri**'nden yönetilir (`PushNotificationsSection.tsx` › `PushNotificationsSection`):
   - **Bildirimleri Aç** yalnız uygulamada görünür; iPhone izni ancak bu düğmeye basılınca sorulur. İzin reddedildiyse ekran iPhone
     Ayarları'ndaki yeri gösterir. Tarayıcıda yalnız bildirim türleri seçilir.
   - **Bildirim Türleri** kullanıcıya aittir, bütün telefonlarında geçerlidir; her anahtar tek başına ve hemen kaydedilir.
   - Bildirime dokununca ilgili sayfa açılır; yalnız panelin kendi sayfaları açılır (`native-push.ts` › `pushHref`). Uygulama
     simgesindeki sayı, zilde okunmamış ve kaldırılmamış bildirimlerdir (gelen bildirimdeki sayıyla aynı hesap); uygulama açılınca
     ve uygulamaya dönülünce yenilenir.
   - Telefon, yalnız sunucu onu bu kullanıcı için kabul ettiyse **Açık** görünür; aynı telefonda başkası giriş yaptıysa kayıt
     ona geçer (`native-push-device.ts` › `pushTurnedOn`). Parola değişince yeniden kayıt sürerken durum yazılmaz
     (`native-push.ts` › `settledPushTurnedOn`).
   - **Çıkış Yap** telefonu bildirimlerden çıkarır (`sign-out.ts` › `signOut`); yeniden girişte tekrar açılır. Kapatılan
     oturumun telefonuna da, nasıl kapatılırsa kapatılsın, bildirim gitmez (7.1). Süresi dolan oturum bildirimleri kapatmaz.
   - Sunucuda bildirim gönderimi kurulu değilken her rolde "Telefon bildirimleri bu kurulumda henüz açılmadı." yazar ve **Bildirimleri
     Aç** sunulmaz.

## 7.5 Kullanıcılar, roller, izinler
_Son doğrulama: 9 Aralık 2026._

- **Roller**: Sahip (`OWNER`), Yönetici (`ADMINISTRATOR`), İşletme (`OPERATIONS`), Muhasebe (`ACCOUNTING`), Salt Okunur
  (`READONLY`) (`RoleAuthorizationMiddleware.cs` › `Normalize`). Veritabanında bu beşinden biri olmayan bir rol Salt Okunur sayılır
  (`IdentityModelConfiguration.cs` › `MembershipRoleConverter`).
- **Kullanıcı yönetimi: Ayarlar › Kullanıcılar** (sahip kararı, 13 Kas 2026; **yalnız Sahip ve Yönetici**, okuma dahil;
  `SystemSettingsPage.tsx`, `UserManagementSection.tsx`; `RoleAuthorizationMiddleware.cs` › `ReadRoles`). Listede ad, e-posta, rol, iki adımlı doğrulama, son giriş
  (başka bir çalışma alanının da üyesi olan kişide yalnız buraya son girişi) ve durum görünür. İşlemler: **ekleme** (yeni hesap tek seferlik parola alır, ilk girişte değiştirilir; var olan hesap
  **davet edilir**, aşağıda; e-posta gönderilmez), rol değiştirme, parola sıfırlama (yeni tek kullanımlık parola, oturumlar kapanır, telefon bildirim kayıtları silinir),
  iki adımlı doğrulamayı sıfırlama, Pasife Al / Etkinleştir ve oturumları kapatma. Oturum kapatan her işlemin onay penceresi, o
  oturumlardan kayıtlı telefonlara bildirim de gitmeyeceğini söyler (7.1). Her değişiklik çağıranın parolasını (ve
  doğrulama açıksa kodunu) yeniden ister ve denetim loguna yazılır. Korumalar: kimse kendi hesabını burada değiştirmez, Yönetici
  Sahip'e dokunamaz ya da Sahip yapamaz, son etkin Sahip'in rolü düşürülemez ya da pasife alınamaz, kurulumun yöneticisinin
  parolası ve iki adımlı doğrulaması sıfırlanamaz, girebildiği son açık çalışma alanında pasife alınamaz (409 `USER_IS_PLATFORM_ADMINISTRATOR`; sunucudaki `identity`
  komutlarıyla sıfırlanır, RUNBOOK-OLAY 2.2); yardım için davet edildiği başka bir çalışma alanında pasife alınabilir
  (`UserManagementEndpoints.cs`). Sahip hesabı ilk kurulumda zorunlu parola değişikliğiyle oluşturulur
  (`BootstrapService.cs` › `ForcePasswordChange`).
- **Etkinleştir**, kişinin başka bir firmada da hesabı varsa onu hemen açmaz: parola istenir, davet yazılır ve kodu ekranda görünür; kişi kodla kabul edince buradaki rolüyle
  yeniden etkin olur. Yalnız bu firmada hesabı olan hemen etkinleşir. Pasife Al, kişinin yanıt bekleyen davetini de siler (`UserManagementEndpoints.cs` › `ChangeStatusAsync`).
- **Davet** (sahip kararı, 16 Kas 2026; `iam.tenant_invitations`; `WorkspaceInvitationEndpoints.cs`,
  `UserManagementEndpoints.cs`, `WorkspaceInvitationsPrompt.tsx`): var olan bir hesabın e-postası eklenince üyelik açılmaz,
  **14 gün** geçerli bir davet yazılır. Kabul edilene kadar davet hiçbir yetki vermez. Davet edilen kişi kendi çalışma alanına
  girdiğinde daveti görür: davet eden kişinin ilettiği **davet kodunu** yazıp **Kabul Et** derse üyelik eklenir (çalışma alanı girişte
  seçilir), **Reddet** daveti kapatır. Kod (`InvitationCode.cs`, "ABCD-EFGH" biçiminde sekiz harf ve rakam) davetten sunucunun anahtarıyla
  türetilir, saklanmaz, yenilenen davette değişir; davet edene ekleme yanıtında ve listede gösterilir, Sahip davetininki yalnız Sahip'e, davet
  edilen hesaba ise hiçbir yerde. Nedeni: hesabı açan ya da parolasını sıfırlayan başka bir firmanın yöneticisi o hesapla girebilir; kod olmadan
  daveti kabul edemez (400 `INVITATION_CODE_WRONG`). Kabulde
  davet edenin yetkisi yeniden denetlenir: hesabı ve üyeliği etkin olmalı, rolü daveti verebilmeli (Sahip daveti yalnız
  Sahip'ten, diğerleri Sahip ya da Yönetici'den; üyesi olmadığı çalışma alanına davet eden kurulumun yöneticisinde ise yetkisi sürmelidir). Davet eden pasife alınınca davetleri geri çekilir; rolü düşürülünce artık
  veremeyeceği davetleri geri çekilir. Liste bekleyen davetleri gösterir; **Geri Çek** siler (Sahip davetini yalnız
  Sahip). Reddedilen davetten sonra **7 gün** aynı çalışma alanı aynı hesabı yeniden davet edemez; davet eden bunu "yanıt
  bekleyen bir davet var" diye görür, reddedildiğini öğrenmez. Süresi dolmuş davet yeniden eklemeyle aynı satırda yenilenir.
  Yeni hesap ile davet yanıtı aynı biçimdedir; yalnız yeni hesabın yanıtında tek seferlik parola vardır.
  **Açık çalışma alanı olmayan hesap**, yanıt bekleyen daveti varsa giriş yapabilir (`PendingInvitations.cs`): oturumunun çalışma alanı yoktur, yalnız
  davetlerini görür ve yanıtlar, başka her adres 403 `SESSION_STATE_FORBIDDEN` verir (`SessionStateBoundaryMiddleware.cs`). Kabul edince aynı oturum o çalışma
  alanında sürer. Daveti de yoksa giriş 403 `TENANT_NOT_AVAILABLE` alır ve ekran nedeni yazar. Zorunlu parola değişikliği
  sırasında daveti geri çekilmiş ya da çalışma alanı kapanmışsa yeni parola yine geçerli olur; oturum çalışma alansız sürer.

- **Kurulumun yöneticisi** (`iam.platform_administrators`; `IdentityModels.cs` › `PlatformAdministrator`): bütün çalışma alanlarını yöneten hesap. Yetki
  hesaba aittir, hiçbir rol vermez; Sahip olmak da yetmez. İlk satır, kurulumu yapan ilk Sahip'tir (`BootstrapService.cs`). `/api/v1/platform` altındaki
  her adres, okuma dahil, yalnız ona açıktır (`EndpointRules.cs` › `ApiGate.Platform`; `RoleAuthorizationMiddleware.cs` › `IsPlatformArea`): başkası 403
  `PERMISSION_DENIED` alır. İki adımlı doğrulaması kapalıysa ona da açılmaz (403 `MFA_ENROLLMENT_REQUIRED`; `ElevatedRoleMfaMiddleware.cs`), açıkken
  kod her girişte sorulur ve kapatılamaz (7.1). Yetki her istekte yeniden okunur; geri alınınca (`RevokedAt`) hemen biter. Ekranı
  **Admin Paneli**'dir (menüde yalnız ona görünür) ve kendi menüsü, zili ve rengi vardır (aşağıda). **Firmalar** sayfası (`/admin`; `features/platform/PlatformPage.tsx`): Toplam, Açık, Kapalı ve Sorunlu kartları, firma listesi,
  **Yönet** penceresi (`TenantWindow.tsx`: dikkat isteyenler, mağazalar, sahip, paket, işlem geçmişi; **Paneline Gir**, **Adını Değiştir**, **Çalışma Alanını Kapat**, **Aktif Et**, **Parolasını Sıfırla**, **İki Adımlı Doğrulamayı Sıfırla**, sahibi
  yoksa **Sahip Ata**) ve **Yeni Firma** (`NewTenantWindow.tsx`; açma ayarı kapalıyken düğme de kapalıdır). Kendi çalışma alanında kapatma, parola ve doğrulama sıfırlama düğmesi yoktur. Çözülecek bir şeyi olan
  firmanın durumunda sorun sayısı yazar ("5 Sorun"); sayı pencerenin saydığıyla aynıdır, listede en çok bir dakika geriden gelir (`PlatformTenantProblemCounts.cs`). Sorunlu kartı böyle firmaları sayar. **Sunucu** sayfası (`/admin/sunucu`) dört sekmedir: **Durum**, **Kuyruk ve Kota** (`?bolum=kuyruk`), **Yedek** (`?bolum=yedek`) ve **Alarm E-postası** (`?bolum=alarm`). **Durum** (`ServerView.tsx`) son Google Drive yedeklerini (tam yedek, 15 dakikalık, sıradaki) ve sunucunun doluluğunu sınırıyla yazar (`TenantHealthReader.cs`, `InstallationRoomPolicy.cs`):
  Sunucu Diski (en çok %70), Yedek Alanı (Google Drive, en çok %70; son 3 günde okunmadıysa "Okunamadı"), Kuyruk Beklemesi (sahibin kendi sipariş okuma, iade, arka plan ve toplu işlerinin son 30 dakikadaki p95 beklemesinin
  en kötüsü, en çok 5 saniye; sipariş okuma, iade ve arka planda hiç iş başlamadıysa en uzun bekleyen iş; elle başlatılan toplu işler bilerek sırada beklediği için sayılmaz) ve Veritabanı Bağlantısı (en çok %80). Sınırlar `Platform:Room:<DISK|BACKUP|QUEUE|CONNECTIONS>` ayarıyla değişir. Biri aşılınca Firmalar ve Sunucu sayfaları uyarır, **Yeni Firma** kapanır ve sunucu yeni firmayı
  409 `PLATFORM_TENANT_NO_ROOM` ile reddeder; açık firmalara dokunulmaz, okunamayan değer hiçbir şeyi durdurmaz. Authenticator kapalıysa ekran listeyi değil, kurulum bağlantısını gösterir. Uçları (`PlatformTenantEndpoints.cs`, `PlatformTenantService.cs`, `PlatformTenantOwnerEndpoints.cs`, `PlatformTenantOwnerService.cs`):
  - **Sunucu › Kuyruk ve Kota** (6.10): bütün firmaların kuyruğunu birlikte sayar; kota ve hata satırları firmanın adını taşır. Başka bir firmanın
    hata veren işi açılamaz, yalnız iş türü ve bilinen nedeni yazar (`PlatformQueueEndpoints.cs`; `/api/v1/platform/queue/*`).
  - **Sunucu › Yedek**: Google Drive yedeğinin ayarı, durumu, **Bağlantıyı Test Et** ve **Şimdi Gönder** (`OffsiteBackupEndpoints.cs`). age anahtarı ya da
    Google hesabı değişince Sahip'e alarm e-postası ve paylaşılan bildirim gider (`OffsiteBackupChangeAlert.cs`).
  - **Sunucu › Alarm E-postası**: sunucunun alarmlarını gönderen Gmail ve alıcılar (7.1).
  - **Kendi arayüzü** (sahip kararı, 30 Ara 2026: "Admin panelinin bildirimleriyle benimki aynı olmasın admin paneline gecince arayüz değişsin"; `app/admin-panel.ts`): `/admin` altında sol menü **Firmalar**, **Paketler**
    (`/admin/paketler`), **Sunucu** ve **Kendi Panelime Dön** olur, üst çubukta yalnız Sürüm Notları, zil ve tema düğmesi kalır, ana renk kişinin seçtiği renk yerine mavidir; telefonda alt çubuk da bu dört yeri gösterir. Kendi paneline dönünce menü, zil ve renk eski hâline gelir.
  - **Admin Paneli'nin zili** (`AdminNotices.tsx`, `AdminNoticePolicy.cs`, `PlatformNotificationEndpoints.cs`): kendi panelin zilinden ayrıdır, bildirimleri yalnız kurulumun yöneticisi ve yalnız kurulumun kendi çalışma alanında görür. Sekmeleri **Tümü**, **Firmalar** ve
    **Sunucu**'dur; okundu, okunmadı ve **Kaldır** sunucuda durur, her cihazda aynıdır. **Tüm Bildirimler** (`/admin/bildirimler`) zilden kaldırılanlar dahil son 7 günü gösterir. Bildirimler (`TenantHealthReader.cs`, `InstallationRoomPolicy.cs`):
    **Siparişler Okunmuyor** (firma başına günde bir), **Mağaza Kurulumu Tamamlanmadı** (aşağıda), **Ürün Sınırı Doldu** ve **Dosya Alanı Doldu** (sınır başına bir; dolu kaldıkça haftada bir), **Firma Sahibi İlk Kez Girdi**, **Bir Mağaza İki Firmada Bağlı**, **Firma Kalıcı Olarak Silindi**, **Yeni Firma Alımı Durdu**
    (aşılan sınır başına günde bir; yalnız başka açık firma varken), duran Google Drive yedeği (7.4; neden kalkınca zilden kendiliğinden çıkar, sonraki başarısız denemeler onu yeniden okunmamış yapmaz, yedek hâlâ duruyorsa kaldırılmış olsa da haftada bir yeniden gelir) ve bir pazaryerinin sunucunun adresini engellemesi. Sınır bildirimleri yalnız sınırlar uygulanırken (`enforce`) yazılır.
    **Mağaza Kurulumu Tamamlanmadı** (`NewStoreStalls.cs`; mağaza ve adım başına haftada bir) bir firmanın mağazasında şunlardan biri beklenenden uzun sürünce gelir: bağlantı 2 saatte açılmadı, ilk okuma durdu ya da 4 saatte bitmedi,
    Trendyol'un sipariş bildirimi 2 saatte açılmadı (bu üçü bağlandıktan sonraki 14 gün); gönderimi açık mağazada ilk gönderim zamanından 2 saat sonra başlamadı,
    eşleşmiş varyantın teklifi 3 saatte açılmadı ya da açılan teklif 26 saatte hiç gitmedi (bu sonuncusu her gece tam gönderim yapan mağazada). Sahibin kapattığı gönderim, henüz aktarılmamış ya da eşleşmemiş ürünler ve sahibinin başlatmasını bekleyen ilk gönderim için gelmez: bunlar firmanın kendi işidir, kendi panelinde yazar.
    Bunlar yöneticinin kendi zilinde görünmez. Aynı çalışma alanında çalışıp yönetici olmayanlar ve Authenticator'ı kapalı yönetici (Admin Paneli onsuz açılmaz; zili ve Bildirimler sayfası kurulum bağlantısını gösterir) yedeğin ve adres engelinin bildirimini kendi zillerinde görmeyi sürdürür, firmalarınkini hiç görmez; ikisi de onların telefonuna gitmez. Bir kesinti üçten çok firmanın siparişini durdurursa telefona tek bildirim gider ("12 Firmanın Siparişleri Okunmuyor").
  - **Kırmızı kalkan**: Admin Paneli'nde hata düzeyinde okunmamış bildirim varken yöneticinin kendi panelinde, zilin solunda sayısıyla kırmızı bir kalkan çıkar ve menüdeki Admin Paneli'nin yanında aynı sayı yazar; basınca Admin Paneli › Bildirimler açılır. Aynı bildirimler
    telefona da gider (Admin Paneli › Bildirimler'de listenin altındaki **Acil Olanlar Telefonuma da Gelsin** anahtarı, 6.10). Sunucunun alarm e-postaları (7.1) bunlardan ayrıdır.
  - `GET /api/v1/platform/tenants` çalışma alanlarını durumu (`ACTIVE`, `CLOSED`, `READING_ORDERS`; kalıcı silmede `DELETION_WAITS`, `DELETING`, `DELETED`), sahibi, mağaza ve sorun sayısı, son giriş,
    son sipariş okuması ve bekleyen iş sayısıyla listeler; `GET …/{id}` sahiplerini, bekleyen sahip davetini, sorunlarını, mağazalarını ve yöneticinin orada yaptıklarını verir.
    Listedeki **Bekleyen İş** sırada, pazaryerinin yanıtını bekleyen (`JobWaitingPolicy.cs`) ve yeniden denenecek işlerin toplamıdır; parça parça süren iş (`SLICE_CONTINUES`) girmez.
    Ürün, sipariş, müşteri, fatura ve hata metni hiçbirinde yoktur; panelin tanımadığı kod `OTHER` yazar.
  - **Dikkat İsteyenler** (`TenantProblems.tsx`, `tenant-problems.ts`; `PlatformTenantProblems.cs`, `PlatformTenantFacts.cs`, `PlatformTenantProblemKinds.cs`): solda sorunlar ve kimin çözeceği, sağda seçilenin ne olduğu, ne yapılacağı ve ne zamandır sürdüğü; telefonda seçilen satırın altında açılır. Sorun yoksa bölüm yoktur, durum **Sorun Yok** yazar.
    - **Sen Çözersin**: anahtar reddedildi, bağlantı testi geçmedi, bağlantı hiç test edilmedi, sipariş okuması durdu (`OrderReadStallPolicy.cs`), başka bir okuma durdu (iade, soru, ürün, kategori, fatura kontrolü, hakediş, stok kontrolü), sahibin girişi engelli, firmanın sahibi yok, ürün sınırı ya da dosya alanı doldu.
    - Yine **Sen Çözersin**: eksik erişim izni, başka firmada kayıtlı mağaza, yeniden açılışta 30 dakikadan uzun bekleyen gönderimler, panelin içeri alamadığı sipariş ve iade, duran iş: bütün denemeleri bitmiş (`JobStatus.Dead`) ya da mağazanın anahtarı, izni veya panelin kendi hatası yüzünden durmuş (`PlatformProblemCodes.IsPanelFault`). İçeriği reddedilen ya da karar bekleyen öteki işler (`Blocked`, `ManualReview`) mağazanındır, yazılmaz; fatura işi de yalnız panelin kendi hatasıysa yazılır.
    - **Mağazanın kendi işi burada yoktur**: reddedilen fiyat ve stok, stok farkı, yetersiz stok, eşleşmeyen sipariş satırı, bulunamayan ilan, faturada sorun. Onlar yalnız firmanın kendi panelinde, Sorunlar ve **Başka Ekranda Bekleyenler**'de durur (`ShopWork.cs`, 6.10); kurulumun kendi çalışma alanınınkiler de öyle. Sorun sayısına, firma listesindeki rozete ve Admin ziline girmezler.
    - **Yazılım Hatası**: çalışma alanları arasındaki duvarın durdurduğu iş. Kendiliğinden yeniden denenen iş sorun sayılmaz; Mağazalar'ın altında tek sessiz satırdır ve pazaryerinin yanıt vermediğini yalnız hata kodu öyle diyorsa yazar.
    - Bir nedenin iki belirtisi tek satırdır: anahtarı reddedilen mağazanın duran okumaları ve gönderimleri ayrıca yazılmaz; anahtar yeniden çalışınca o arada tamamlanamayan gönderimler yazılır. E-Faturam'ın satırları kendi yazısıyladır.
      Kapalı firmanın sorunu yoktur. Kurulumun kendi çalışma alanı için sahip ve paket satırı ile **Firmaya Bildir** yoktur.
  - **Mağazalar** (`TenantStores.tsx`): her mağazada sipariş, iade, soru, ürün, stok, fiyat ve faturanın son başarılı aktarım saati; sorun varsa yerine kısa hâli ("Durdu", "4 Hata"), bilinmiyorsa "—" yazar. Stok ve fiyatın saati pazaryerinin kabul ettiği son değişiklik, faturanınki son iletilen faturadır; son 14 günde yoksa "—" görünür. Bütünüyle çalışmayan mağazada saatler yerine nedeni yazar.
    Satır açılınca `GET …/{id}/stores/{connectionId}/today` (`PlatformTenantStoreDay.cs`) İstanbul gününün sayılarını verir: yeni sipariş, iade ve soru, gönderilen ürün, pazaryerinin kabul ettiği beden ve fiyat, iletilen fatura; reddedilenler yazılmaz. Yanıtı beklenen ya da gelmeyen gönderim ile Trendyol'un fiyatı yüzünden reddettiği satırın yazılmamış stoğu sayılmaz.
  - `POST …/{id}/owners/{userId}/unlock` (**Kilidi Aç**, `PlatformTenantOwnerService.cs` › `UnlockAsync`) art arda yanlış parola ya da kod yüzünden engellenen sahibin girişini açar: süren ağ engeli (`SignInThrottle.cs`; sunucunun belleğindedir) ve hesap kilidi kalkar, parolası değişmez. Aynı ağ yanlış denemeyi sürdürürse sonraki engeli yine öncekinin iki katıdır; hesabın 15 dakikalık yanlış deneme sayısı ise baştan başlar. Neden, yöneticinin parolası ve kodu sorulur; işlem geçmişine yazılır,
    firmanın sahip ve yöneticilerinin ziline **Sahibin Giriş Engeli Kaldırıldı** düşer, e-posta gitmez. Engelli olmayana 409 `PLATFORM_OWNER_NOT_LOCKED`.
  - `POST …/{id}/notices` (**Firmaya Bildir**, `PlatformTenantNoticeService.cs`, metinler `PlatformTenantNotices.cs`) firmanın çözebileceği sorunu sahip ve yöneticilerinin ziline hazır bir yazı ve bağlantısıyla düşürür; yazı göndermeden önce gösterilir, parola sorulmaz. Aynı mağazanın aynı sorunu 12 saatte bir bildirilir (409 `PLATFORM_TENANT_TOLD_ALREADY`),
    geçmiş sorun bildirilmez (409 `PLATFORM_TENANT_PROBLEM_OVER`), görecek kimse yoksa 409 `PLATFORM_TENANT_NOBODY_TO_TELL`. İşlem geçmişine yazılır.
  - `POST …/{id}/close` ve `POST …/{id}/reopen` çalışma alanını kapatır ve açar (2. bölüm, "Kapalı çalışma alanı"). Neden zorunludur, parola ve
    doğrulama kodu yeniden sorulur, denetim kaydına yazılır. Yöneticinin üye olduğu ve kurulumun kendi çalışma alanı kapatılamaz (409 `PLATFORM_TENANT_IS_OWN`).
  - `PUT …/{id}/name` (**Adını Değiştir**) çalışma alanının adını düzeltir: 1-160 karakter (açarken istenenle aynı), neden, parola ve doğrulama kodu sorulur; eski ve yeni ad işlem geçmişine yazılır (`TENANT_RENAMED`). Okunan sürümün üstüne yazılır; eskiyse 412 `PLATFORM_TENANT_STALE` döner ve pencere firmayı yeniden okur. Aynı ad hiçbir şey yazmaz, kalıcı silmesi istenmiş
    olanın adı değişmez (409 `PLATFORM_TENANT_BEING_DELETED`). Kısa ad (sunucu komutları, indirilen verinin dosya adı, Shopify ürün adresi) hiç değişmez. Ad şuralarda kullanılır: panelin üst satırı ve panelden indirilen dosyaların adı, gönderici adı yazılmamış kargo etiketi, girişteki çalışma alanı seçimi ve davetler,
    uyarı ve güvenlik e-postaları, telefon bildirimleri, Admin Paneli'nin listesi, uyarıları ve kalıcı silmenin onayı, markası yazılmamış ürünün Shopify'daki satıcısı (`vendor`; mağazadaki, ürün yeniden gönderilince değişir). Sunucu adın kopyasını tutmaz; açık bir panel yeni adı sayfa yenilenince gösterir, eskiden yazılmış bildirimler eski adla kalır.
  - `POST /api/v1/platform/tenants` yeni çalışma alanı açar: ad, kısa ad (küçük harf, rakam, aralarda tire; tekildir, aynısı 409 `PLATFORM_TENANT_CODE_TAKEN`),
    sahibinin adı ve e-postası. Yeni e-postaya hesap açılır ve bir kez görünen parola döner; hesabı olan kişiye Sahip daveti gider, üyelik eklenmez; davet kodu yanıtta ve Yönet penceresinde görünür, kişiye yönetici iletir.
    `Platform:TenantOpeningEnabled` ayarı (compose `MARKETPLACEHUB_TENANT_OPENING`) kapalıyken açılamaz (409 `PLATFORM_TENANT_OPENING_OFF`; canlıda açık, kodun varsayılanı kapalı). Sunucu doluluk sınırını aşmışsa da açılmaz (409 `PLATFORM_TENANT_NO_ROOM`). Sahibi hiç katılmamış çalışma
    alanına `POST …/{id}/owner` başka bir sahip verir; bekleyen sahip daveti silinir (sahibi varsa 409 `PLATFORM_TENANT_HAS_OWNER`,
    kapalıysa 409 `PLATFORM_TENANT_CLOSED`). Kurulumun yöneticisi sahip yapılamaz (409 `PLATFORM_TENANT_OWNER_IS_ADMINISTRATOR`).
  - **Kalıcı silme** yalnız kapalı çalışma alanı içindir (`PlatformTenantDeletionEndpoints.cs`, `TenantDeletionService.cs`) ve `Platform:TenantDeletionEnabled` ayarı (compose `MARKETPLACEHUB_TENANT_DELETION`) kapalıyken düğmesi
    görünmez, uç 409 `PLATFORM_TENANT_DELETION_OFF` verir (canlıda açık, kodun varsayılanı kapalı). `POST …/{id}/deletion` firmanın adını, nedeni, parolayı ve kodu ister; durum `DELETION_WAITS` olur, firma yeniden açılamaz. Worker beş dakikada bir bakar
    (`RunTenantDeletionAsync`) ve kapanıştan ve kapanışta süren işlerin bitişinden sonra başlamış, doğrulanmış, en çok 26 saatlik bir yedek varsa başlar (`DELETING`); verisi son bir saatte indirildiyse o saatin dolmasını bekler. O ana kadar `POST …/{id}/deletion/cancel` (**Silmekten Vazgeç**) isteği geri alır. Önce webhook kayıtları pazaryerlerinden
    kaldırılır (kaldırılamayan mağaza işlem geçmişine yazılır, silmeyi durdurmaz), sonra `deploy/backup/tenant-tables.txt` listesindeki tablolar tek tek, üyelikler, başka yerde kaydı olmayan hesaplar ve firmanın dosya klasörü silinir. Yarıda kalan silme sonraki
    turda baştan sürer. Bitince durum `DELETED` olur ve Admin Paneli'nin ziline **Firma Kalıcı Olarak Silindi** düşer; firmanın adı ve işlem geçmişi kalır. Geri dönüşün tek yolu yedektir (`docs/RUNBOOK-GERI-ALMA.md` bölüm 3b);
    yedek diski doluyken kopyalanamayan ürün resimleri yedekte olmayabilir (`MEDIA_ARCHIVE_WARNING`).
  - **Paneline Gir** (Yönet penceresinde; `SupportSessionEndpoints.cs`, `SupportSessionService.cs`): yönetici firmanın panelini kendi sekmesinde açar, her şeyi görür ve yalnız panel ayarlarını değiştirir. `POST …/{id}/support-session` yalnız kendi doğrulama kodunu (ya da bir kurtarma kodunu) ister, parola sormaz (`AuthEndpoints.ReauthenticateByCodeAsync`): kod bir kez geçer, beşinci yanlış kod oturumu kapatır, yanlış denemelerle engellenen ağdan kod hiç denenmez (429), iki adımlı doğrulaması kurulu olmayan hesap giremez. Firma sahibinin parolası
    gerekmez, yönetici firmaya üye olmaz. Sayfa Admin Paneli'ne geçer gibi firmanın paneline döner; üstte her ekranda turuncu şerit firmanın adını ve kalan süreyi yazar, **Kendi Panelime Dön** (`POST /api/v1/auth/support/end`) yöneticinin kendi oturumunu geri verir. En çok 1 saat sürer, 15 dakika kullanılmazsa kapanır,
    aynı anda tek firmaya girilir. Süre dolunca, firma kapanınca ya da yöneticinin yetkisi ya da kendi oturumu bitince istek 401 `SUPPORT_SESSION_ENDED` alır; sunucu hiçbir zaman kendiliğinden yöneticinin kendi oturumuna geçmez. Kendi panelinin açık kalan öteki sekmeleri o sırada reddedilir (`ScreenAccount.cs`), bekler ve dönünce sürer.
    - Değiştirebildikleri `SupportSettings.cs` listesinde adres adres yazılıdır: mağaza bağlantısının adı, **Dış Yazma** ve aktif olması, yeni API bilgisi yazmak (kayıtlı olan hiç gösterilmez) ve bağlantı testi, veri akışları ile otomatik fiyat ve stok gönderimi, mağaza masrafları, sipariş masrafları, **Stok ve Fiyat Kontrolü** zamanı, **Görünüm**, **Kargo Etiketi** ve etiket şablonları.
      Ürün gönderten bir ayarı ya da pasif bir mağazayı açarken panel kaç bedenin etkileneceğini ya da ne olacağını yazıp onay sorar; bu soru yalnız destek oturumunda çıkar (`support-send-asks.ts`). Her değişiklik firmanın işlem geçmişine yöneticinin adıyla yazılır (`TENANT_SUPPORT_SETTING_CHANGED`, `SupportSettingChanges.cs`): ne değiştiği ve okunur bir değeri varsa eskisiyle yenisi; API bilgisinin, görünümün ve etiketin yalnız değiştiği yazılır. Hiçbir şey değişmediyse kayıt düşmez.
      Firmaya bildirim gitmez, yeniden açılan mağazanın **yetişme** bildirimi de. Panelin kendi bildirimleri (mağaza bağlandı, ilk gönderim başlıyor ya da onay bekliyor, bir arıza) her zamanki gibi gelir.
    - Mağazanın işleri kapalıdır: sipariş, kargo, iptal, iade, fatura, soru, ürün, fiyat, stok, toplu işlem ve yeniden deneme. Fatura anahtarları, **Fatura Durumu Takibi**, E-Faturam bağlantısı, kullanıcılar, parola ve doğrulama, mağaza eklemek ya da silmek, elle çekim ve ilk gönderim başlatmak ve anlık bildirimler de kapalıdır.
      `SupportSessionMiddleware.cs` listede olmayan her yazmayı 403 `SUPPORT_VIEW_ONLY` ile reddeder, listenin dışında yalnız okuduğu bildirilmiş önizlemeler geçer; yeni eklenen bir işlem kendiliğinden kapalıdır. İkinci engel veritabanıdır: destek oturumunun okuma isteğinde açılan her bağlantı salt okunurdur. Üçüncüsü dışarısıdır: okuma ve kimseye sormadan kaydedilen ayar firmanın anahtarıyla pazaryerine ya da E-Faturam'a hiçbir şey soramaz, ürün resmi dışında sunucudan istek çıkmaz (`SupportView.cs`).
      Fatura önizlemesi bu yüzden alıcının e-Fatura mükellefi olup olmadığını yalnız daha önce öğrenildiyse gösterir.
    - Kapalı okumalar: Admin Paneli, hesap sayfaları (oturumlar, doğrulama, davetler), pazaryerini o anda firmanın anahtarıyla soran okumalar (sipariş finansı, iade kayıtları, kargo firması listeleri) ve Excel dosyaları.
    - Her giriş ve dönüş firmanın işlem geçmişine yazılır (`TENANT_SUPPORT_ENTERED`, `TENANT_SUPPORT_LEFT`); tarayıcı kapatılıp dönülmediyse çıkış bir sonraki girişte yazılır. **Çıkış Yap** ve süresi dolmuş bir girişin ardından yapılan çıkış, yöneticinin kendi oturumunu da kapatır. Bu geçmişi yalnız Admin Paneli gösterir (Yönet penceresi); firmaya bildirim gitmez, neden sorulmaz.
    - Kendi firmasına (409 `PLATFORM_TENANT_IS_OWN`) ve kapalı firmaya (409 `PLATFORM_TENANT_CLOSED`) girilmez. `Platform:SupportSessionEnabled` ayarı (compose `MARKETPLACEHUB_SUPPORT_SESSION`) kapalıyken düğmesi görünmez, uç 409 `PLATFORM_SUPPORT_OFF` verir (canlıda açık, kodun varsayılanı kapalı).
  - `GET …/{id}/export` (**Firmanın Verisi › İndir**, `TenantExport.cs`) kapalı firmanın ürün, sipariş ve fatura listelerini (Excel) ve fatura PDF'lerini tek zip'te verir; indirme işlem geçmişine yazılır.
  - `POST …/{id}/owners/{userId}/password-reset` sahibin parolasını sıfırlar: bir kez görünen parola döner, bütün oturumları kapanır, ilk girişte parolasını
    değiştirir. O çalışma alanının sahip ve yöneticilerine zilde bildirim düşer, alarm e-postasında gönderici kayıtlıysa e-posta da gider.
    Yöneticinin kendi hesabı (409 `USER_IS_PLATFORM_ADMINISTRATOR`) ve kurulumun kendi çalışma alanında da çalışan hesap (409 `PLATFORM_TENANT_IS_OWN`; parola ve doğrulama hesaba bağlıdır, istek hangi firmadan gelirse gelsin) buradan sıfırlanmaz.
  - `POST …/{id}/owners/{userId}/mfa-reset` doğrulama uygulamasını ve kurtarma kodlarını kaybeden sahibin iki adımlı doğrulamasını kapatır; aynı kurallarla: neden, yöneticinin parolası ve kodu, aynı redler, bütün oturumlarının kapanması, işlem geçmişi,
    firmanın denetim kaydı ve aynı kişilere bildirim (`PlatformTenantOwnerService.cs` › `ResetAsync`, `SecondFactorReset.cs`). Parola değişmez: hesaba yeni doğrulayıcı kurulana kadar yalnız parolayla girilir. Doğrulaması açık olmayana (kurulumu yarıda kalan da) düğme görünmez, uç 409 `PLATFORM_OWNER_MFA_OFF` verir.
  - **İletişim Bilgisi** (Firmalar sayfasında listenin altındaki kart; `ContactCard.tsx`, `PlatformContact.cs`): firmaların kurulumun yöneticisine nasıl ulaşacağını söyleyen, isteğe bağlı tek satır (en çok 120 karakter); bütün kurulum için birdir.
    `GET` ve `PUT /api/v1/platform/contact` okur ve okunan sürümün üstüne yazar (eskiyse 412 `PLATFORM_CONTACT_STALE`); değişiklik kurulumun kendi çalışma alanının işlem geçmişine düşer. Metin o çalışma alanının ayarlarında durur; onu gösteren kayıt yoksa yazılamaz (409 `PLATFORM_CONTACT_NO_WORKSPACE`).
    Yazılıysa yöneticiye ya da desteğe gönderen metinlerin sonuna düz metin olarak "İletişim: …" eklenir: **Parolamı Unuttum**, açık çalışma alanı olmayan hesabın girişi (**Oturum Doldu** penceresinde de), açılamayan **Faturalama** anahtarı, **Paketim**, dolan paketin uyarısı, sıfırlanan sahip parolasının bildirimi ve silinemeyen dosya sorunu. Boşsa metinler olduğu gibi kalır.
    Giriş ekranında göründüğü için **herkese açıktır**: `GET /api/v1/auth/contact` oturumsuz yanıtlar ve yalnız bu metni verir.
  - **Paketler** (`iam.packages`; `WorkspacePackageService.cs`, `WorkspacePackageEndpoints.cs`): her çalışma alanı bir paketle çalışır, paketi yazılmamış olan ilk paketi (**Küçük**) kullanır;
    kurulumun kendi çalışma alanının paketi yoktur. Paketin sekiz sınırı vardır: mağaza, ürün (arşivdekiler hariç), kullanıcı (yanıt bekleyen davet de sayılır), dosya alanı (sunucuda duran
    dosyalar; pazaryerinin sunucusundaki görsel ve panelin görsellerden çıkardığı küçük kopyalar sayılmaz), aynı anda çalışan iş, Hepsiburada'da dakikadaki katalog isteği, aynı anda panel isteği ve ekran sorgusu süresi. İlk dördü aşağıdaki "Sınırların sorulması", ötekiler onun altındaki kurallar ile okunur.
    `GET /api/v1/platform/packages` paketleri ve kaç çalışma alanının kullandığını, `GET …/tenants/{id}` çalışma alanının paketini, geçerli sınırlarını ve ne kadarını kullandığını verir. `PUT …/packages/{id}` adı ve sınırları
    değiştirir (okunan sürümün üstüne; eskiyse 412 `PLATFORM_PACKAGE_STALE`). `PUT …/tenants/{id}/package` paketi ve yalnız o çalışma alanına özel sınırları (`iam.tenant_quotas`) verir; özel sınır paketinkinin yerine
    geçer, okunan sürümün üstüne yazılır, parola ve doğrulama kodu yeniden sorulur, işlem geçmişinde görünür. Kurulumun kendi çalışma alanına paket verilmez (409 `PLATFORM_TENANT_WITHOUT_PACKAGE`).
  - Firma paketini **Sistem Ayarları › Paketim**'de görür (`PackageSection.tsx`): paketin adı ve Mağaza, Ürün, Kullanıcı ve Dosya Alanı için birer kartta kullanılan ve sınır; dolan kart kırmızıdır ve **Dolu** yazar. `GET /api/v1/settings/package` yalnız oturumun kendi çalışma alanını okur, her rol açar;
    paketi olmayan çalışma alanı 404 `WORKSPACE_WITHOUT_PACKAGE` alır. Sayılar sınır sorulurken kullanılanlardır (`TenantQuotas.cs` › `UsedAsync`): her renk kartı bir üründür, Mağaza'ya fatura sağlayıcısının bağlantısı ve gizlenen bağlantı da girer. Admin Paneli'ndeki **Mağaza** sayısı (firma listesi ve firma penceresindeki paket) aynı sayıdır; penceredeki Mağazalar listesinde yalnız görünen pazaryeri mağazaları durur.
    Altında paketi büyütmek için kiminle görüşüleceği ve yazılmışsa iletişim bilgisi durur.
  - Paketin **okuma hızları** (`iam.package_cadences`; `WorkspaceReadPaces.cs`): zamanlanmış her okumanın her pazaryerinde ne kadar sık yapıldığı ve Stok ve Fiyat Kontrolü'nün sıklığı
    (Küçük günde bir, Orta 4 saatte bir, Büyük 2 saatte bir). Tek istisna Yayın Kontrolü'dür: her pakette her gece. Hızlar Küçük, Orta ve Büyük sırasıyla: Yeni Siparişler 8, 5 ve 3 dk; Sorular 15, 10 ve 5 dk;
    İadeler 25, 20 ve 15 dk; Açık Siparişler Hepsiburada ve Pazarama'da 15, 10 ve 5 dk, PTT AVM'de 30, 20 ve 20 dk, Trendyol ve Shopify'da 1 saat; sipariş geçmişi, kargo bilgisi ve son 24 saatin sipariş kontrolü 1 saat;
    açık iadeler ve son 24 saatin iade kontrolü 2, 1,5 ve 1 saat; son 90 günün kontrolü 3, 2 ve 2 günde bir (Shopify'da hep 3); fatura durumu 1 saat, 45 ve 30 dk (Shopify'da hep 6 saat); hakediş ve masraf 12, 12 ve 8 saat;
    kategori listeleri 3 günde bir, Trendyol ve Pazarama'nın marka listesi 9 günde bir. Hepsiburada ve N11'de cevap bekleyen sorular iki turda bir okunur (bir tur bütün listelere yetmez), soru gelmeyen mağazada Büyük
    pakette de sorular 10 dakikada bir okunur. Bildirimi sağlıklı mağazada yeni sipariş okuması yalnız güvenlik ağıdır, 8 dakikadan sık olmaz; bildirimi olmayan mağazada (N11, Pazarama, PTT AVM) satış bu aralık kadar geç görülür; ürün
    bitmediyse öteki mağazaya azalan stok o mağazanın kendi okumasını da bekler (en çok 10 dk), biten ürünün 0'ı beklemez (2.5). Paketin yazmadığı okuma uygulama varsayılanıyla çalışır. Pazaryerinin izin verdiği aralığın dışı kaydedilmez
    (`ScheduleCadencePolicies.cs` › `SyncCadencePolicy`). Kaydedince paketteki bütün çalışma alanlarının mağazalarına yazılır, çalışan iş kesilmez; yeni bağlanan mağaza da bu hızla başlar. Firmanın kapattığı kontrol açılmaz, yalnız
    yeniden açılınca kullanacağı sıklık değişir. Gün içi turlar yalnız farkı gönderir. PTT AVM'de kontrol her pakette günde birdir. Kurulumun kendi çalışma alanının hızlarına hiçbiri dokunmaz.
  - Ekranda **Paketler** sayfası (`/admin/paketler`; `PackagesView.tsx`, `PackageWindow.tsx`) her paketi yan yana bir kartta gösterir: üstte mağaza, ürün, kullanıcı ve dosya alanı, altta öteki sınırlar ve dört ana okumanın hızı; **Düzenle** adı, sınırları ve bütün okumaların hızını değiştirir; değişen hızın mağaza başına dakikada kaç istek harcayacağı kaydetmeden önce yazar.
    Yönet penceresindeki **Paket** bölümü (`TenantPackage.tsx`) ne kadarının kullanıldığını yazar; **Paketi Değiştir** başka paket ya da **Bu Firmaya Özel** sınır verir.
  - **Sınırların sorulması** (`TenantQuotas.cs`, anahtar `Tenants:Quotas`, canlıda `enforce`: uygular; kodun kendi varsayılanı `shadow` yalnız sayar): yeni mağaza, yeni ürün ya da arşivden açılan ürün, yeni kullanıcı ya da davet ve yeni görsel eklenmeden önce kullanılan sayı
    sınırla karşılaştırılır. `shadow` aşanı günlüğe yazar ("Workspace limits (counting only)"), hiçbir şeyi durdurmaz. `enforce` işlemi nedenini, paketi büyütmek için kiminle görüşüleceğini ve yazılmışsa iletişim bilgisini söyleyerek durdurur (`TENANT_QUOTA_REACHED`). Kurulumun kendi alanı sınırsızdır; onu gösteren kayıt yoksa
    kimsenin sınırı yoktur. Sayılar Paketim'dekilerle aynıdır; değişen sınır bir dakika içinde uygulanır, aynı anda eklenen mağaza, ürün ve kullanıcılar sırayla sayılır (`HoldAsync`), son yeri yalnız biri alır; ürün aktarımı ve görsel yüklemesi o sırada sürenler kadar aşabilir. Platformdan Ürün Aktar'da katalog okununca, yazma başlamadan yeni ürün
    sayısı sorulur: sığmayan aktarım hiçbir ürünü yazmaz, başlamış olan durdurulmaz; mevcut ürünleri güncelleyen çalışma ile yeni ürün açmayan Hepsiburada aktarımı sorulmaz. Sahibi olmayan çalışma alanına yöneticinin sahip vermesi de sorulmaz. Dosya alanı dolunca ürün görseli, beden tablosu ve görsel arşivinin yeni kopyası durur;
    fatura, kargo etiketi, iade kanıtı ve pazaryeri adresiyle eklenen görsel durmaz. İade kanıtının paketten ayrı, firma başına günlük kendi sınırı vardır (4. bölüm, **Kanıt**).
  - **Aynı anda çalışan iş ve kurulumun payı** (`TenantJobShare.cs`, aynı anahtar): Worker'ın 20 iş yerinden öteki çalışma alanları birlikte en çok 12'sini tutar, 8'i hep kurulumun kendi alanına kalır. Bunun içinde bir çalışma alanı
    kendi sınırı kadar iş çalıştırır; uzun işleri (toplu gönderim, katalog, arka plan) en çok bir eksiğini tutar, son yer sipariş, iade, müşteri sorusu, stok ve fiyata kalır. Kullanıcının düğmeye basıp beklediği iş kendi sınırına takılmaz.
    İlk çekimi (kategori ve marka listeleri) aynı anda tek çalışma alanı, birer birer yapar; bu iş onun kendi sınırından yer almaz. Hiçbir iş silinmez: sırada bekler. Sayım bütün Worker kopyalarını kapsar; istek içinde çalışan işler sayılmaz. `shadow` bekleteceği işi yine başlatır ve günlüğe yazar
    ("Workspace limits (counting only): a job of lane …", her worker kopyasında çalışma alanı ve şerit başına en çok 5 dakikada bir). Başka açık çalışma alanı yoksa hiçbir şey sorulmaz. Kendi sınırını ya da ilk çekim sırasını bekleyen iş şerit bekleme alarmı açmaz.
  - **Panel isteği ve ekran sorgusu** (`PanelRequestShare.cs`, `PanelRequestShareMiddleware.cs`, aynı anahtar): `enforce` olunca bir çalışma alanının ekranları aynı anda paketindeki **Aynı Anda Panel İsteği** kadar istek çalıştırır
    (her API kopyası kendi sayar). Fazlası hata almaz, sırada en çok 30 saniye bekler; sıra 256 isteği geçer ya da 30 saniye dolarsa `RATE_LIMITED` döner. Canlı yenileme, ürün görselleri ve düğmeye basıp beklenen işler (fatura, işleme alma, bağlantı testi) sayılmaz.
    Veri okuyan bir ekran sorgusu **Ekran Sorgusu Süresi**'ni aşarsa kesilir ve ekran tarih aralığını daraltmayı söyler (`SCREEN_QUERY_TOO_LONG`); Excel, PDF ve kayıt işlemleri 120 saniyede kalır. `shadow` bekletmez ve kesmez, günlüğe yazar.
    Kurulumun kendi alanı bunlara girmez.
  - **Hepsiburada katalog payı** (`HepsiburadaCatalogShare.cs`, aynı anahtar): Hepsiburada katalog isteğini sunucunun IP'sine göre saydığı için bütün mağazalar dakikada 180'lik tek sınırı paylaşır. Kurulumun dışındaki bir çalışma alanı önce
    paketindeki **Hepsiburada Katalog İsteği** kadar, hepsi birlikte dakikada en çok 60 istek gönderir; gerisi hep kurulumun kendi alanına kalır. `shadow` bekletmez, günlüğe yazar. Kuyruk ve Kota sayfasındaki ortak sayaçları
    yalnız kurulumun kendi alanı görür. `MARKETPLACEHUB_HEPSIBURADA_CATALOG_SHARING` `on` iken bu 60, kurulumun kendi mağazası 3 dakikadır istek göndermiyorsa 120, Hepsiburada kotayı reddettiyse 30 dakika 30 olur (2. bölüm, "Hepsiburada").
    Ortak sayaç okunamazsa her süreç isteklerini sınırın üçte biri hızında gönderir (n11, Pazarama, PTT AVM; Hepsiburada katalogda dakikada bir). Trendyol'da aynı anda en çok 8 istek sınırı satıcı başınadır.
  - **Sunucuyu engelleyen pazaryeri** (`PlatformBlocks.cs`, aynı anahtar): bir mağazanın isteği güvenlik geçidinde geri çevrilince ("403" ve sayfa, `…_GATEWAY_BLOCKED`) yalnız o mağazanın o iş grubu 15 dakika bekler; tek hesabın engeli de aynı
    göründüğü için başkası beklemez. Aynı anda başka bir çalışma alanının mağazası da aynı pazaryerinde aynı işte geri çevrilmişse ve pazaryeri o arada (en az son bir dakikada) o işte hiçbir mağazaya yanıt vermemişse engel sunucunun adresinedir; yanıt vermeyi sürdürüyorsa engel o iki hesabındır ve öteki mağazalar beklemez (sipariş, iade ve fatura okumasında en az bir kayıt gelmesi yanıt sayılır, boş dönen okuma sayılmaz). Adres engelinde `enforce` olunca o pazaryerindeki öteki çalışma alanlarının mağazaları da
    o iş grubunda birlikte, geri çevrilen mağazadan 5 dakika uzun bekler. Kendi engeli süren mağaza kendi süresini bekler, yalnız bu engel sayılır: başkalarıyla beklemek yeni bir kanıt değildir. Kurulumun kendi mağazaları başkalarının geçit engeli yüzünden hiç beklemez. Panelin kendi içinde çalışan istekler (bağlantı testi, işleme alma) hiç bekletilmez. Hepsiburada katalogunda 429 doğrudan ortak sayılır (`HEPSIBURADA_IP_RATE_LIMITED`):
    sınır IP'ye göre olduğundan bütün mağazaların katalog işi Hepsiburada'nın dediği süre kadar bekler. Bekleyen işler silinmez, siparişle katalog ayrı ayrı bekler. `shadow` kimseyi bekletmez, günlüğe yazar; başka açık çalışma alanı yoksa hiçbir
    şey sorulmaz. Kurulumun mağazası ya da aynı işte iki ayrı çalışma alanı engellenince (`shadow`'da da) kurulumun ziline (sunucunun adresi engellendiyse Admin Paneli'nin ziline) ve telefonuna **Pazaryeri Sunucuyu Engelliyor** uyarısı düşer (pazaryeri ve gün başına bir kez, engel herkese yayılırsa bir kez daha; iki başka alan geri çevrilirken pazaryeri o işte yanıt vermeyi sürdürüyorsa düşmez); pazaryerinin
    desteğine ne yazılacağını söyler. Kota bekletmesi (429) uyarı düşürmez. Zaman aşımı ve kopan bağlantı engel sayılmaz: kesintiden ayırt edilemez.
  - **Bellek ve bildirim payı**: rapor belleği (`ReportCache.cs`) çalışma alanı başınadır: kurulumunki 48, sınırı olan 12 rapor (sınırı olanların hepsi birlikte en çok 96; kalabalıklaşınca payları eşit küçülür). Sipariş ve iade özetleri dolunca yalnız dolduran alanınkiler silinir (`TenantMemory.cs`). `enforce` olunca ve başka açık alan varken öteki alanların
    webhook bildirimleri ayrı bir havuzdan geçer: aynı anda 16, sırada 128, gönderen adres başına dakikada 2.400. Kurulumunki 32, 256 ve 4.800 olarak kalır (`WebhookRateLimits.cs`, `OwnWebhookAddresses.cs`); yeni açılan adres en çok bir dakika öteki havuzda sayılır.
  - Panel açılmıyorsa kapatma ve açmayı sunucudaki `tenant` komutları yapar (RUNBOOK-OLAY 2.9).

Yedek ayarları, Sürüm Notları, kuyruk sayıları ve kurulumun kendi alarm e-postası kurulumun yöneticisinindir: aşağıdaki rollerden hiçbiri bunları
tek başına açmaz. Tablodaki **Alarm Bildirimleri** öteki firmalarındır.

| İşlem | İzinli roller | Kaynak |
|---|---|---|
| Her okuma | Bütün roller (aşağıdaki satırlardaki okumalar hariç) | `RoleAuthorizationMiddleware.cs` › `ReadRoles` |
| Fatura PDF ve belgelerini açma | Sahip, Yönetici, İşletme, Muhasebe | `RoleAuthorizationMiddleware.cs` › `ReadRoles` |
| Etiket ve gönderi belgeleri | Sahip, Yönetici, İşletme | `RoleAuthorizationMiddleware.cs` › `ReadRoles` |
| Pazaryerini canlı sorgulayan okumalar | Salt Okunur hariç hepsi | `RoleAuthorizationMiddleware.cs` › `IsLiveMarketplaceRead` |
| Alarm Bildirimleri, Yapay Zekâ, Kullanıcılar, Paneli Tamamen Sıfırla (okuma dahil) | Sahip, Yönetici. Paneli Tamamen Sıfırla'yı ve Loglar kategorisini yalnız Sahip başlatır (403 `OWNER_REQUIRED`; 7.2) | `RoleAuthorizationMiddleware.cs` › `ReadRoles` |
| Bildirim merkezi (okuma, okundu, okunmadı, zilden kaldırma) | Çalışan roller yazar; Salt Okunur okur. Tarayıcı yalnız kendi kişisel bildirimini yazar; herkese görünen (paylaşılan) ve `attention:` dikkat bildirimlerini yalnız sunucu yazar (`/jobs/attention` okunurken); bağlantı yalnız `/` ile başlayan panel içi yol olabilir (güvenlik taraması, 13 Kas). **Paylaşılan bildirimi her kişi kendisi için okur, okunmadı yapar ve zilden kaldırır** (8 Ara 2026): kişinin işareti `ops.panel_notification_user_states` tablosunda kişi başına tutulur, listeler, okunmamış sayacı ve zil o kişinin kendi işaretini okur; panelde "herkes için" işaretleme yoktur. Bildirimi yeniden yeni yapan yazıcılar (büyüyen dikkat salvosu, yeni yeniden etkinleştirme, büyüyen sorun özeti) herkesin okundu işaretini de siler. İşaret yalnız bu çalışma alanının var olan paylaşılan bildirimine yazılır; kaldırılmış, başka çalışma alanına ait ya da kişisel bildirime işaret yazılmaz | `RoleAuthorizationMiddleware.cs` › `RequiredRoles`; `NotificationEndpoints.cs`; `PanelNotificationService.cs` › `PanelNotificationService` |
| Telefon bildirimleri: kendi türlerini açıp kapatma, kendi telefonunu kaydetme ve kaldırma | Bütün roller, Salt Okunur dahil (yalnız kendi kayıtları). Okunamayan Siparişler türü yalnız Sahip ve Yönetici'ye sunulur | `RoleAuthorizationMiddleware.cs` › `RequiredRoles`; `PushEndpoints.cs` |
| Ürün silme (tek, toplu ve düzenleyicide varyant silme) | **Sahip ve Yönetici** her kartı siler. **İşletme yalnız düz taslağı** siler: pazaryeri ürün ya da varyant bağı, kanal teklifi, stok hareketi ve sipariş satırı olmayan taslak. Bir pazaryerinden eksik alanla içe aktarılmış kart taslak sayılsa da bağları ve satışı olduğundan İşletme silemez (`403 PRODUCT_DELETE_NOT_DRAFT` / `PRODUCT_DELETE_DRAFT_IN_USE`). Karar, kartların kilidi altında yeniden verilir (aynı anda satışa açılan kart silinmez); toplu silmede kimlikler ya hep ya hiç. Her silinen kart `PRODUCT_DELETED`, kayıtla silinen her varyant `VARIANT_DELETED` denetim satırı bırakır (8 Ara 2026) | `ProductDeleteService.cs` › `NotDraftDeleteCode` |
| Maliyet, kâr, sermaye ve kâr oranı görme | Sahip, Yönetici, İşletme, Muhasebe (ürün çalışma kitabını indirebilen roller). **Salt Okunur bunların hiçbirini görmez** (8 Ara 2026): ürün maliyeti, ürün hareketlerindeki maliyet değişimi, tarife ve promosyon kâr rozetleri/süzgeçleri, sipariş kârlılığı, Stok'taki sermaye ve kâr ile eksik maliyet sayısı; Genel Bakış'ta kâr, marj, ürün maliyeti ve net KDV satırları, kâr köprüsü ve Kârlılık kartı yoktur, rapor yanıtının maliyeti anlatan notları (kaç adedin maliyeti girili; ekranda gösterilmez) ona gönderilmez, Raporlar'da Kârlılık yerine Platformlar ve Sipariş Kârlılığı sekmesi yoktur; **En Çok Sermaye** ona hiç gönderilmez. Satışlar, adetler, pazaryeri kesintileri ve stok adetleri görünür; süzgeç ve sıralamalar ona uygulanmaz. Yalnız yanıt değişir, depodaki veri aynıdır | `CostProfitVisibility.cs` › `CostProfitVisibility`; `RoleAuthorizationMiddleware.cs` › `CanSeeCostAndProfit` |
| Alıcı kişisel verisini görme | Sahip, Yönetici, İşletme, Muhasebe. **Salt Okunur** alıcı adını baş harfe indirgenmiş, adres, telefon, e-posta ve vergi/kimlik numarasını maskeli görür (yer adları kalır); iade satır notları ve soru yazarları da maskelenir; sipariş, iade ve fatura listelerinde alıcı adı, telefon ya da e-postayla **arama yapamaz** (sipariş no, talep no, SKU, barkod, başlık ve neden aramaları aynı kalır) (SEC-009) | `PersonalDataVisibility.cs` › `PersonalDataVisibility`; `RoleAuthorizationMiddleware.cs` › `CanSeePersonalData` |
| **Sahip ve Yöneticiler İçin Zorunlu** iki adımlı doğrulama ayarını değiştirme | Yalnız Sahip (7.1) | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Sipariş işleri (işleme alma, paket vb.) | Sahip, Yönetici, İşletme. Yeniden gönderim kayıtları, değişim paketinin işareti, pakete fatura bilgisi bildirme (`INVOICED`) ve test ortamı etiket denemesi (`label-capability-probes`) yalnız Sahip ve Yönetici | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| "Etiket yazdırıldı" kaydı | Sahip, Yönetici, İşletme, Muhasebe | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Ürün, katalog, stok, eşleştirme, iade ve soru işleri | Sahip, Yönetici, İşletme. Aşağıda ayrı satırı olan işlemler bunun dışındadır | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| İadeler'de **Değişim Onaylandı Olarak İşaretle** ve **İşareti Kaldır** | Sahip, Yönetici. Yalnız panelde bir işarettir, pazaryerine bir şey gitmez | `RoleAuthorizationMiddleware.cs` › `RequiredRoles`; `ReturnExchangeMarkDialog.tsx` › `ReturnExchangeMarkDialog` |
| Siparişler › Yeniden Gönderimler'de **Kargoya Verildi Olarak İşaretle** ve **İşareti Kaldır** (değişim paketi ve elle eklenen kayıt); elle yeniden gönderim ekleme ve kaldırma | Sahip, Yönetici. Yalnız panelde bir kayıttır; listeyi herkes okur | `RoleAuthorizationMiddleware.cs` › `RequiredRoles`; `ExchangeResendShipDialog.tsx`; `ManualResendShipDialog.tsx`; `ManualResendDialog.tsx` |
| Toplu Değer Ata | Sahip, Yönetici. Tek kategori özelliğini modele yazma da (3.8) | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Tek pazaryerinde satışa açma, kapatma (Ürünler sayfası ve Pazarama bağlantısındaki satış durumu paneli) | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| **Stok ve Fiyatı Gönder** ve **Panel Fiyatlarını İlk Pazaryeri Fiyatından Doldur** (önizlemeleri dahil) | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `RequiredRoles`, `ReadRoles` |
| Excel içe aktarmada stok, mağaza fiyatı, panel fiyatı ve marka alanları | Sahip, Yönetici. Diğer alanları İşletme de aktarır | `ProductTransferContracts.cs` › `NeedsElevatedRole` |
| Stok ve Fiyat Kontrolü (çalıştırma, zamanlama ve sonuçları) ve Pazaryeri Karşılaştırması (okuma dahil) | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `RequiredRoles`, `ReadRoles` |
| Marka, kategori, özellik ve değer listelerinde **Küçülmeyi Onayla** ve **Onayı Geri Al** | Sahip, Yönetici. Onay 48 saat geçerlidir; süresi dolunca ekran yeniden onay ister | `CatalogEndpoints.ReferenceData.cs`; `brand-list-shrink.tsx` › `BrandListShrinkNotice`, `ReferenceListShrinkNotices` |
| Hızlı Güncelle seçiminin kaydı (`/settings/platform-update`) | Sahip, Yönetici, İşletme | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Fatura kesme, iptal, pazaryerine iletme, link kaldırma | Sahip, Yönetici (sahip kararı, 6 Kas) | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Fatura önizlemesini onaylama, elle yüklenen faturanın linkini gönderme | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Faturalar'da **Çözüldü Olarak İşaretle** ve **İşareti Kaldır**, **İadeler’e Taşı** ve **Geri Al** | Sahip, Yönetici. Yalnız panelde bir işaret ya da liste yeridir; fatura durumu değişmez | `RoleAuthorizationMiddleware.cs` › `RequiredRoles`; `InvoiceReferenceActionsMenu.tsx` › `InvoiceReferenceActionsMenu` |
| Faturalar'da **Sağlayıcıda Fatura Yok, Yeniden Gönder**, **Pazaryerinde Gördüm, Tamamla** / **İletildi Say**, **Portalda İptal Ettim, Yeni Fatura Kes**, **Sağlayıcı Reddetti, Yeni Fatura Kes**, **Eski Faturayı Kullan** (farkı gösteren penceresi de) | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `RequiredRoles`; `InvoiceReferenceActionsMenu.tsx` › `InvoiceReferenceActionsMenu` |
| Alıcının reddettiği faturanın yerine manuel belge ekleme | Sahip, Yönetici. Diğer manuel belgeleri fatura işlerini yapan her rol ekler (4.4) | `ManualOrderInvoiceDocumentService.cs`; `BuyerRejectedInvoices.cs` › `ElevatedRequiredCode` |
| Diğer fatura işleri | Sahip, Yönetici, İşletme, Muhasebe | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Bağlantı oluşturma, kimlik değiştirme, test siparişi, veri sıfırlama ve Tam Sıfırlama, webhook kaydı, dış yazma anahtarları | Sahip, Yönetici. Tam Sıfırlama, Bağlantıyı Sil ve Paneli Tamamen Sıfırla / Veritabanı Temizliği ayrıca **parolayı (doğrulama açıksa kodu da) yeniden ister**; bir doğrulama aynı oturumun 5 dakika içindeki sıfırlamalarını kapsar (Ayarlar › Veri birden çok pazaryerini sırayla sıfırlar) (13 Kas; `AuthEndpoints.ReauthenticateForResetAsync`) | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| E-Faturam test ortamı yetki kontrolü (`stage-capability-probe-jobs`) | Sahip, Yönetici (13 Kas) | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| **Eksik Teklifleri Aç**, PttAVM **REST Okumasını Dene**, Hepsiburada **Sayfa Boyutunu Dene** ve **10'luk Sayfaya Dön** | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Bağlantının Tam Sıfırlama sayıları ve ilerlemesi | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `ReadRoles` |
| Diğer bağlantı değişiklikleri | İşletme de. Aynı ayar kaydında dış yazmayı, fatura oluşturmayı ya da fatura takibini açıp kapatmak yalnız Sahip ve Yönetici (`ConnectionSettingsPolicies.cs` › `TouchesProtectedSettings`) | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Eşlenmeyen her yazma (ayarlar ve İşlem Takibi'nde yeniden dene/iptal dahil) | Sahip, Yönetici. Bunların içinde: hatalı işte **Görüldü Olarak İşaretle** ve **Geri Al**; Sorunlar'da **Çözüldü İşaretle**, **Eşleştirmeyi Kaldır** ve **Sorun Yok**; **Tüm Otomatik Yazmaları Durdur**; Okunamayan Siparişler'de **Yeniden Oku**, Okunamayan Siparişler ve İadeler'de **Görüldü** ve **Tümünü Görüldü Say** | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
