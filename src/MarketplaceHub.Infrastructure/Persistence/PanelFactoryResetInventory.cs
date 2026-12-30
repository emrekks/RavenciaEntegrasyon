using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

public enum PanelResetAction
{
    // Every row of the tenant goes ("TenantId" = tenant) when its category is chosen.
    Delete,
    // Stays as it is.
    Keep,
    // Handled by its own statement (PanelFactoryResetService), when its category is chosen.
    Special
}

// One category of Ayarlar › Veri: Section is the heading it is listed under; Requires are the categories that must go
// with it (their rows point at its rows and mean nothing without them).
public sealed record PanelResetGroup(int Rank, string Key, string Label, string Description, string Section, string Step, string[] Requires);

public sealed record PanelResetTable(string Name, PanelResetAction Action, PanelResetGroup? Group, string Note);

// A row of another category that points at a category being emptied while its own category stays: it is detached
// (its link cleared, or the row removed when it is only that link's record) before the category's rows go.
public sealed record PanelResetDetach(string ChildTable, string ParentTable, string Sql);

// Every table of the database, classified for Ayarlar › Veri: each table that goes belongs to one category, and choosing
// every category is Paneli Tamamen Sıfırla (the same job and the same statements). A table that is not listed here
// stops a reset (PANEL_RESET_UNCLASSIFIED) instead of being guessed, and PanelFactoryResetInventoryTests fails when the
// EF model has a table this list misses. The categories run in rank order, a child table before its parent.
public static class PanelFactoryResetInventory
{
    public const string SalesSection = "Satış ve Faturalar";
    public const string CatalogSection = "Katalog";
    public const string MarketplaceSection = "Pazaryeri Kayıtları";
    public const string SystemSection = "Sistem Kayıtları";

    public static readonly PanelResetGroup Invoices = new(1, "INVOICES", "Faturalar ve Belgeleri", "Faturalar, fatura PDF'leri, pazaryerine gönderimleri ve elle yüklenen fatura belgeleri.", SalesSection, "Faturalar ve belgeleri siliniyor", []);
    public static readonly PanelResetGroup Orders = new(2, "ORDERS", "Siparişler, Paketler ve İadeler", "Siparişler, kargo paketleri ve etiketleri, iadeler ve iade kararları. Faturaları da seçer.", SalesSection, "Siparişler, paketler ve iadeler siliniyor", ["INVOICES"]);
    public static readonly PanelResetGroup Questions = new(3, "QUESTIONS", "Müşteri Soruları", "Pazaryerlerinden gelen müşteri soruları ve cevapları.", SalesSection, "Müşteri soruları siliniyor", []);
    public static readonly PanelResetGroup QuestionTemplates = new(4, "QUESTION_TEMPLATES", "Soru Cevap Şablonları", "Sorulara cevap yazarken kullanılan hazır cevap şablonları.", SalesSection, "Soru cevap şablonları siliniyor", []);
    public static readonly PanelResetGroup Finance = new(5, "FINANCE", "Finans, Hakediş ve Kargo Faturaları", "Pazaryeri finans hareketleri, hakediş siparişleri ve kargo faturası kalemleri.", SalesSection, "Finans, hakediş ve kargo faturası kayıtları siliniyor", []);
    public static readonly PanelResetGroup Stock = new(6, "STOCK", "Stok ve Fiyatlar", "Stok kalemleri, stok hareketleri, rezervasyonlar, kanal fiyatları ve fiyat geçmişi.", CatalogSection, "Stok, fiyat ve fiyat geçmişi siliniyor", []);
    public static readonly PanelResetGroup Options = new(7, "OPTIONS", "Ürün Seçenekleri", "Ürün seçenek grupları, seçenek değerleri ve varyantlarla olan seçenek bağlantıları.", CatalogSection, "Ürün seçenekleri siliniyor", []);
    public static readonly PanelResetGroup Products = new(8, "PRODUCTS", "Ürünler", "Ürünler, varyantlar, görseller, pazaryeri bağları ve ürün çekim kayıtları. Stok ve fiyatları da seçer.", CatalogSection, "Ürünler, varyantlar ve görseller siliniyor", ["STOCK"]);
    public static readonly PanelResetGroup CategoryAttributes = new(9, "CATEGORY_ATTRIBUTES", "Kategori Özellikleri", "Özellik başlıkları ve değerleri, kategori atamaları, ürünlerin özellik değerleri ve pazaryeri özellik eşleştirmeleri (eşleme şablonları dahil).", CatalogSection, "Kategori özellikleri siliniyor", []);
    public static readonly PanelResetGroup AttributeDefaults = new(10, "ATTRIBUTE_DEFAULTS", "Varsayılan Özellik Değerleri", "Bağlantıların, ürünün değeri olmadığında pazaryerine gönderdiği sabit özellik değerleri (ör. Menşei).", CatalogSection, "Varsayılan özellik değerleri siliniyor", []);
    public static readonly PanelResetGroup Categories = new(11, "CATEGORIES", "Kategori Listesi", "Kategori ağacı ve pazaryeri kategori eşleştirmeleri; ürünlerin kategori bağı boşalır.", CatalogSection, "Kategori listesi siliniyor", []);
    public static readonly PanelResetGroup Brands = new(12, "BRANDS", "Marka Listesi", "Markalar ve pazaryeri marka eşleştirmeleri; ürünlerin marka bağı boşalır.", CatalogSection, "Marka listesi siliniyor", []);
    public static readonly PanelResetGroup References = new(13, "REFERENCES", "Pazaryeri Referans Listeleri", "Pazaryerlerinden indirilen kategori, özellik ve marka listeleri.", MarketplaceSection, "Pazaryeri referans listeleri siliniyor", []);
    public static readonly PanelResetGroup Promotions = new(14, "PROMOTIONS", "Promosyon, Komisyon ve Reklam Dosyaları", "Yüklenen komisyon tarifeleri, promosyon teklif dosyaları ve reklam raporları.", MarketplaceSection, "Promosyon, komisyon ve reklam dosyaları siliniyor", []);
    public static readonly PanelResetGroup Jobs = new(15, "JOBS", "İşlem Takibi", "Bütün işler ve denemeleri (çalışan sıfırlama hariç), eşitleme imleçleri, mutabakat ve dış işlem kayıtları, iç değişiklik olayları; eşitleme baştan başlar.", SystemSection, "İşler ve eşitleme kayıtları siliniyor", []);
    // SEC-002 (audit 6 Dec 2026): the audit log (ops.audit_logs: who did what and when) is not in this category and no
    // reset deletes it (docs/SAKLAMA-SURELERI.md); the category is the owner's alone (OwnerOnlyGroups).
    public static readonly PanelResetGroup Logs = new(16, "LOGS", "Loglar", "API istek kayıtları, yapay zekâ kullanım logu, ürün etkinlik logu (Ürün Hareketleri), fiyat/stok gönderim logu ve gelen webhook kayıtları. Denetim kaydı (kim, ne zaman, ne yaptı) silinmez. Yalnız hesap sahibi silebilir.", SystemSection, "Loglar siliniyor", []);
    public static readonly PanelResetGroup Notifications = new(17, "NOTIFICATIONS", "Bildirimler", "Sorun bildirimleri ve alarmlar, bildirim merkezi ve bu tarayıcıdaki bildirim geçmişi.", SystemSection, "Bildirimler siliniyor", []);
    public static readonly PanelResetGroup Dashboard = new(18, "DASHBOARD", "Raporlar ve Özet Tabloları", "Pano özeti, günlük ciro, düşük stok ve eşitleme durumu tabloları; yeniden hesaplanır.", SystemSection, "Rapor ve özet tabloları siliniyor", []);

    public static readonly PanelResetGroup LegacyConnections = new(19, "LEGACY_CONNECTIONS", "Eski Bağlantı Kayıtları ve İptal Edilmiş Anahtarlar", "Silinmiş bağlantıların kalan kayıtları ve yerine yenisi girilmiş eski giriş bilgileri; açık bağlantılar ve geçerli anahtarları kalır.", SystemSection, "Eski bağlantı kayıtları ve iptal edilmiş anahtarlar siliniyor", []);

    public static readonly IReadOnlyList<PanelResetGroup> Groups =
        [Invoices, Orders, Questions, QuestionTemplates, Finance, Stock, Options, Products, CategoryAttributes, AttributeDefaults, Categories, Brands, References, Promotions, Jobs, Logs, Notifications, Dashboard, LegacyConnections];

    public const string WaitStep = "Süren işlerin bitmesi bekleniyor";
    public const string FilesStep = "Kullanılmayan dosyalar temizleniyor";
    public const string DoneStep = "Tamamlandı";

    // The steps of a run: waiting for running work, one per chosen category, the files, the end.
    public static IReadOnlyList<string> StepsFor(IEnumerable<PanelResetGroup> chosen) =>
        [WaitStep, .. chosen.OrderBy(x => x.Rank).Select(x => x.Step), FilesStep, DoneStep];

    public static readonly IReadOnlyList<string> Steps = StepsFor(Groups);

    // The categories only the owner may empty: the logs hold the trail of who changed prices and stock and what was sent
    // (SEC-002). A choice holding one of them (Paneli Tamamen Sıfırla holds every category) is the owner's.
    public static readonly IReadOnlyList<PanelResetGroup> OwnerOnlyGroups = [Logs];

    public static bool NeedsOwner(IEnumerable<PanelResetGroup> chosen) => chosen.Any(OwnerOnlyGroups.Contains);

    // The chosen categories with the ones they require; null for unknown keys.
    public static IReadOnlyList<PanelResetGroup>? Close(IEnumerable<string> keys)
    {
        var chosen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(keys.Select(x => x.Trim().ToUpperInvariant()));
        while (queue.Count > 0)
        {
            var key = queue.Dequeue();
            var group = Groups.FirstOrDefault(x => x.Key == key);
            if (group is null) return null;
            if (!chosen.Add(key)) continue;
            foreach (var required in group.Requires) queue.Enqueue(required);
        }
        return Groups.Where(x => chosen.Contains(x.Key)).ToList();
    }

    // What stays, as the panel lists it.
    public static readonly IReadOnlyList<string> KeptForPanel =
    [
        "Hesap, kullanıcılar ve bu oturum",
        "Entegrasyon bağlantıları ve giriş bilgileri",
        "Sistem ayarları",
        "Ürün etiketlerinin adları (ürünlerdeki atamaları silinir)",
        "Denetim kaydı (kim, ne zaman, ne yaptı)",
    ];

    // Bildirimler leaves the Admin Paneli's bell: what the installation says of its workspaces, of the server and of its backup
    // (AdminNoticePolicy.IsAdmin, as the database asks it; those rows are written in the installation's own workspace alone).
    internal static readonly string AdminNoticeRow = "\"UserId\" IS NULL AND (" + string.Join(" OR ", AdminNoticePolicy.KeyPrefixes.Select(prefix =>
        prefix == PlatformBlockPolicy.KeyPrefix
            ? $"(starts_with(\"ClientKey\", '{prefix}') AND right(\"ClientKey\", {AdminNoticePolicy.SharedBlockSuffix.Length}) = '{AdminNoticePolicy.SharedBlockSuffix}')"
            : $"starts_with(\"ClientKey\", '{prefix}')")) + ")";

    // The condition that leaves those rows, with their marks and phone pushes, in a table of the category; the count and the delete
    // ask it alike.
    internal static string AdminNoticeKeep(string table) => table switch
    {
        "ops.panel_notifications" => $" AND NOT ({AdminNoticeRow})",
        "ops.panel_notification_user_states" or "ops.push_claims" or "ops.push_deliveries" =>
            $" AND \"NotificationId\" NOT IN (SELECT \"Id\" FROM ops.panel_notifications WHERE \"TenantId\" = @tenant AND {AdminNoticeRow})",
        _ => string.Empty
    };

    private static PanelResetTable D(string name, PanelResetGroup group, string note = "") => new(name, PanelResetAction.Delete, group, note);
    private static PanelResetTable K(string name, string note) => new(name, PanelResetAction.Keep, null, note);
    private static PanelResetTable S(string name, PanelResetGroup group, string note) => new(name, PanelResetAction.Special, group, note);

    public static readonly IReadOnlyList<PanelResetTable> Tables =
    [
        // billing
        D("billing.invoice_documents", Invoices), D("billing.invoice_lines", Invoices), D("billing.invoice_party_snapshots", Invoices),
        D("billing.invoice_submission_attempts", Invoices), D("billing.invoices", Invoices), D("billing.invoice_review_marks", Invoices), D("billing.invoice_return_moves", Invoices),
        D("billing.manual_order_invoice_delivery_states", Invoices), D("billing.manual_order_invoice_documents", Invoices),
        D("billing.marketplace_deliveries", Invoices), D("billing.marketplace_delivery_states", Invoices),
        K("billing.invoice_policies", "e-fatura bağlantısının fatura kuralları (bağlantı ayarı)"),
        K("billing.legal_entity_profiles", "e-fatura bağlantısının yer tutucu profili; şirket bilgisi E-Faturam hesabında"),

        // sales
        D("sales.order_financial_allocations", Orders), D("sales.order_lines", Orders), D("sales.order_status_history", Orders), D("sales.orders", Orders),
        D("sales.order_quarantine", Orders, "okunamayan sipariş kayıtları (yalnız pazaryeri sipariş numarası)"),
        D("sales.return_quarantine", Orders, "okunamayan iade kayıtları (yalnız pazaryeri talep numarası)"),
        D("sales.package_line_allocations", Orders), D("sales.shipment_document_attempts", Orders), D("sales.shipment_documents", Orders), D("sales.shipment_packages", Orders),
        D("sales.return_claims", Orders), D("sales.return_decisions", Orders), D("sales.return_evidence", Orders), D("sales.return_lines", Orders), D("sales.return_stock_dispositions", Orders),
        D("ops.background_run_items", Orders, "arka planda çalışan toplu iade kararlarının iade satırları"), D("ops.background_runs", Orders, "arka planda çalışan toplu iade kararları"),
        D("sales.marketplace_invoice_reference_history", Orders), D("sales.manual_resends", Orders),
        D("sales.marketplace_questions", Questions), D("integration.marketplace_question_sync_states", Questions),
        D("sales.marketplace_cargo_invoice_items", Finance), D("sales.marketplace_finance_transactions", Finance), D("sales.marketplace_payout_orders", Finance),
        D("integration.marketplace_finance_sync_states", Finance),
        D("sales.marketplace_question_templates", QuestionTemplates),

        // inventory
        D("inventory.offer_write_states", Stock, "tekliflerin gönderim durumu (istenen, yoldaki, onaylanan); teklifle gider"), D("inventory.channel_offers", Stock), D("inventory.channel_price_history", Stock),
        D("inventory.inventory_items", Stock), D("inventory.stock_ledger_entries", Stock), D("inventory.stock_reservations", Stock),
        K("inventory.inventory_locations", "depo tanımları (ayar)"),
        K("inventory.connection_inventory_policies", "bağlantının stok kuralları (bağlantı ayarı)"),

        // catalog: options, products and what hangs on them
        D("catalog.product_options", Options), D("catalog.product_option_values", Options), D("catalog.variant_option_values", Options),
        D("catalog.products", Products), D("catalog.product_models", Products), D("catalog.product_model_attributes", Products), D("catalog.product_model_size_charts", Products), D("catalog.product_model_tags", Products, "ürünlere verilen etiketler; modelleriyle gider"),
        D("catalog.product_field_copies_archive", Products), D("catalog.product_variants", Products), D("catalog.product_media", Products),
        D("catalog.product_attribute_assignments", Products), D("catalog.product_size_charts", Products),
        D("catalog.marketplace_product_links", Products), D("catalog.marketplace_model_links", Products), D("catalog.marketplace_variant_links", Products), D("catalog.marketplace_listing_states", Products), D("catalog.marketplace_known_listing_values", Products),
        D("catalog.channel_listing_profiles", Products),
        D("catalog.channel_listing_variants", Products),
        D("catalog.product_import_sessions", Products), D("catalog.product_import_staging_records", Products), D("catalog.catalog_structure_runs", Products),
        D("catalog.connection_attribute_defaults", AttributeDefaults),
        K("catalog.product_tags", "ürün etiketlerinin adları (sahibin kendi düzeni, ayar gibi): ürünler silinince bağları gider, adlar kalır"),

        // catalog: the panel's own lists and their marketplace mappings
        D("catalog.attribute_definitions", CategoryAttributes), D("catalog.attribute_values", CategoryAttributes), D("catalog.category_attribute_requirements", CategoryAttributes),
        D("catalog.attribute_mappings", CategoryAttributes), D("catalog.attribute_value_mappings", CategoryAttributes),
        D("catalog.attribute_mapping_templates", CategoryAttributes), D("catalog.attribute_value_mapping_templates", CategoryAttributes), D("catalog.mapping_template_dismissals", CategoryAttributes),
        D("catalog.categories", Categories), D("catalog.category_mappings", Categories),
        D("catalog.brands", Brands), D("catalog.brand_mappings", Brands),

        // marketplace files and lists
        D("integration.reference_items", References), D("integration.reference_snapshots", References),
        D("catalog.commission_tariffs", Promotions), D("catalog.commission_tariff_rows", Promotions), D("catalog.commission_tariff_picks", Promotions),
        D("catalog.commission_tariff_selections", Promotions), D("catalog.commission_tariff_source_files", Promotions),
        D("catalog.promotion_offer_files", Promotions), D("catalog.ad_report_files", Promotions),

        // integration: jobs and sync state
        D("integration.jobs", Jobs, "çalışan sıfırlama işi kalır"), D("integration.job_attempts", Jobs, "çalışan sıfırlama işininki kalır"),
        D("catalog.marketplace_comparison_runs", Jobs), D("catalog.marketplace_comparison_rows", Jobs), D("catalog.marketplace_comparison_same_pages", Jobs),
        D("integration.job_read_summaries", Jobs), D("integration.job_variant_results", Jobs),
        D("integration.job_acknowledgements", Jobs, "İşlem Takibi'nin \"Görüldü\" işaretleri; işleriyle gider"),
        D("integration.failure_acknowledgements", Jobs,"Entegrasyon Durumu'nun \"Görüldü\" işaretleri; işler gidince anlamları kalmaz"),
        D("integration.external_effect_records", Jobs), D("integration.reconciliation_catches", Jobs),
        D("integration.full_stock_reconcile_runs", Jobs, "stok ve fiyat kontrolü çalıştırmaları"), D("integration.full_stock_reconcile_lines", Jobs, "gecelik kontrolün fark ve kanıt satırları"),
        D("integration.sync_cursors", Jobs, "eşitleme imleçleri: yeniden çekim baştan başlar"),
        D("integration.outbox_events", Jobs, "değişiklik olayları (panellere ve önbelleğe giden iç olaylar)"),
        S("integration.connection_backoffs", Jobs, "bağlantıların bekleme süreleri (TenantId yok; bağlantı kimliğiyle)"),
        S("integration.platform_connections", Jobs, "bağlantı kalır; yalnız son hata kodu temizlenir"),
        S("integration.platform_credentials", LegacyConnections, "geçerli giriş bilgileri kalır; iptal edilmişler ve silinmiş bağlantılarınki gider"),
        K("integration.store_claims", "bağlı mağazanın hangi çalışma alanına ait olduğu (mağaza dizini); bağlantıyla gider"),
        K("integration.store_cost_figures", "mağazaya girilen komisyon, kargo ve hizmet bedeli (bağlantı ayarı)"),
        K("integration.platform_capabilities", "bağlantının yetenek bilgisi (bağlantı ayarı)"),
        K("integration.connection_sync_policies", "bağlantının eşitleme kuralları (bağlantı ayarı)"),
        K("integration.full_stock_reconcile_schedules", "bağlantının stok ve fiyat kontrolü zamanlaması (bağlantı ayarı)"),
        K("integration.webhook_subscriptions", "bağlantının bildirim kaydı (bağlantı ayarı)"),
        K("integration.rate_limit_buckets", "sistem geneli kota kovası; kiracı sütunu yok"),
        K("integration.marketplace_circuits", "sistem geneli devre kesici durumu (API ailesi + hesap, anahtarı karma); kiracı sütunu yok, kendi saklama süresiyle silinir"),
        K("integration.job_quota_parks", "çalışan kopyalarının kota parkları; kiracı sütunu yok (iş kimliğiyle), biten parkları bir sonraki park siler"),
        K("integration.quota_full_buckets", "çalışan kopyalarının dolu bulduğu kota kovaları; kiracı sütunu yok (kova ve bağlantı kimliğiyle), kendi süresiyle biter, iş saklama turu siler"),
        K("integration.rate_limit_usage", "sistem geneli dakikalık kota sayacı; kiracı sütunu yok, kendi saklama süresiyle silinir"),
        K("integration.shared_reference_lists", "pazaryerinin herkese açık referans listesi (ortak depo, ARC-010); kiracı sütunu yok, bir sıfırlama başka satıcıların da okuduğu listeyi silmez"),
        K("integration.shared_reference_items", "pazaryerinin herkese açık referans listesinin kayıtları (ortak depo, ARC-010); kiracı sütunu yok"),
        K("integration.rate_limit_bucket_connections", "hangi bağlantının hangi kota kovasını kullandığı (Pazaryeri Kotası kartı); kiracı sütunu yok, kendi saklama süresiyle silinir"),

        // logs
        K("ops.audit_logs", "denetim kaydı: hiçbir sıfırlama silmez (SEC-002, docs/SAKLAMA-SURELERI.md); her sıfırlama buraya kim, ne zaman, hangi türler ve kaç kayıt diye yazılır"), D("ops.ai_usage_logs", Logs), D("ops.api_idempotency_records", Logs, "API istek kayıtları"),
        D("catalog.product_change_entries", Logs, "ürün etkinlik logu"), D("integration.price_stock_send_log", Logs, "fiyat/stok gönderim logu"),
        D("integration.inbox_messages", Logs, "gelen webhook kayıtları"),

        // notifications
        D("ops.operational_issues", Notifications, "sorun bildirimleri / alarmlar"),
        D("ops.panel_notification_user_states", Notifications, "ortak bildirimlerde kişi başına okundu / kapatıldı işaretleri"),
        D("ops.push_deliveries", Notifications, "telefonlara giden bildirimler; bildirimleriyle gider"),
        D("ops.push_claims", Notifications, "telefona gönderim için bakılmış bildirimlerin işaretleri; bildirimleriyle gider"),
        K("ops.push_devices", "bildirim alan telefonlar (kullanıcının kaydı); tam sıfırlamada kapanan oturumların telefonları silinir"),
        K("ops.push_kind_preferences", "kullanıcıların telefon bildirimi tercihleri (ayar)"),
        D("ops.panel_notifications", Notifications, "bildirim merkezi (zilde gösterilen bildirimler, 7 gün); Admin Paneli zilinin satırları kalır (AdminNoticeKeep)"),

        // dashboard
        D("dashboard.snapshot", Dashboard),

        // files: the ones no remaining row uses go after every run (PanelFactoryResetService.FileReferences)
        K("ops.file_assets", "kullanılmayan dosyalar her sıfırlamanın sonunda silinmek üzere işaretlenir"),
        K("ops.file_asset_archives", "görsel arşivi dosya kaydını izler: kaydı silinen görselin arşivi doğrulama geçişinde silinir"),

        // iam
        S("iam.tenant_settings", Invoices, "ayarlar kalır; yalnız fatura çalışma alanının gizlenen paket listesi silinir"),
        K("iam.user_sessions", "tam sıfırlamada isteyen oturum kalır, diğerleri silinir"),
        K("iam.tenants", "hesap"), K("iam.tenant_memberships", "kullanıcı üyelikleri"), K("iam.tenant_invitations", "bekleyen kullanıcı davetleri"), K("iam.bootstrap_state", "ilk kurulum kaydı"),
        K("iam.users", "kullanıcılar"), K("iam.roles", "roller"), K("iam.user_roles", "roller"), K("iam.role_claims", "roller"),
        K("iam.user_claims", "kullanıcı"), K("iam.user_logins", "kullanıcı"), K("iam.user_tokens", "kullanıcı (doğrulayıcı anahtarı)"),
        K("iam.user_security", "iki adımlı doğrulama"), K("iam.recovery_codes", "kurtarma kodları"),
        K("iam.platform_administrators", "Admin Paneli yetkisi hesaba aittir, çalışma alanına değil"),
        K("iam.packages", "paketler kurulumundur, çalışma alanının değil"), K("iam.package_cadences", "paketlerin okuma hızları kurulumundur"), K("iam.tenant_quotas", "çalışma alanına verilen özel sınırlar"),

        // Out of the application's model: EF's own history.
        K("public.__EFMigrationsHistory", "veritabanı sürüm geçmişi"),
    ];

    // The rows of a category that stays which point at a category being emptied: cleared first.
    public static readonly IReadOnlyList<PanelResetDetach> Detaches =
    [
        new("sales.return_stock_dispositions", "inventory.inventory_items", """DELETE FROM sales.return_stock_dispositions WHERE "TenantId" = @tenant"""),
        new("catalog.product_attribute_assignments", "catalog.attribute_definitions", """DELETE FROM catalog.product_attribute_assignments WHERE "TenantId" = @tenant"""),
        new("catalog.product_attribute_assignments", "catalog.attribute_values", """DELETE FROM catalog.product_attribute_assignments WHERE "TenantId" = @tenant"""),
        // KATALOG-14 D5 step B1: a model goes with its brand (ON DELETE CASCADE) but a card cannot lose its model any more
        // (products.FamilyId NOT NULL; its key is ON DELETE RESTRICT since 20261127170948_ProductFamilyRestrict, which refuses
        // the delete with restrict_violation while the model still has a card). Before the brands go:
        // - a model of its own ("#<card id>") and a model whose code no other model holds just drop their brand: the model, its
        //   fields (name, colour word, saved values), attributes and marketplace model links stay, its cards stay on it
        //   (review, 18 Nov 2026; before B1 such a model went with its brand and was opened again from its cards);
        // - the cards of a code several models hold (several brands, or a model without a brand beside them) move to models of
        //   their own without a brand, and the branded models go with their brand. The reset then reconciles the tenant
        //   (PanelFactoryResetService): the code's model without a brand stays and takes them, else one opens from the cards
        //   (the first brought in, its colour word, its own model re-keyed), as the nightly reconcile did before B1.
        //   KATALOG-14 D5 step B2a: the model of its own opens with the values of the model the card leaves (description,
        //   category, VAT, warranty, delivery days, desi), never the card's copies; the name is the card's own.
        // The pictures follow their card's model.
        // Ürün etiketleri: this reset is the one place outside the owner's own tag actions that writes tag links, and it is kept
        // after 16 Dec 2026 ("a moved card carries no tag") because here no card is moved by the owner: the reset itself deletes
        // the branded models of a shared code (they go with their brand, their tag links with them) and makes ONE model of the
        // code out of their cards. Without the copy every tag of those products would be lost by a reset of the brand list.
        // So the model that is left holds the tags of all the models merged into it: the tags of every branded model of the code
        // are copied to the code's model without a brand when there is one (it takes the cards), and to the model of its own of
        // every card of the code (the reconcile re-keys one of them into the code's model and the others go; whichever stays
        // holds them all). A tag's name is never written.
        new("catalog.products", "catalog.brands", """
            UPDATE catalog.products SET "BrandId" = NULL WHERE "TenantId" = @tenant AND "BrandId" IS NOT NULL;
            UPDATE catalog.product_models m SET "BrandId" = NULL, "UpdatedAt" = now(), "Version" = m."Version" + 1
            WHERE m."TenantId" = @tenant AND m."BrandId" IS NOT NULL AND m."ModelCodeKey" LIKE '#%'
              AND NOT EXISTS (SELECT 1 FROM catalog.product_models o WHERE o."TenantId" = m."TenantId" AND o."BrandId" IS NULL AND o."ModelCodeKey" = m."ModelCodeKey");
            UPDATE catalog.product_models m SET "BrandId" = NULL, "UpdatedAt" = now(), "Version" = m."Version" + 1
            WHERE m."TenantId" = @tenant AND m."BrandId" IS NOT NULL AND m."ModelCodeKey" NOT LIKE '#%'
              AND NOT EXISTS (SELECT 1 FROM catalog.product_models o WHERE o."TenantId" = m."TenantId" AND o."ModelCodeKey" = m."ModelCodeKey" AND o."Id" <> m."Id");
            INSERT INTO catalog.product_models ("Id", "TenantId", "BrandId", "ModelCode", "ModelCodeKey", "Title", "TitleColor", "Description", "CategoryId", "VatRate", "VatInclusion", "WarrantyMonths", "DeliveryDays", "Desi", "FieldsSavedAt", "CreatedAt", "UpdatedAt", "Version")
            SELECT gen_random_uuid(), p."TenantId", NULL, '', '#' || replace(p."Id"::text, '-', ''), left(p."Title", 320), NULL, m."Description", m."CategoryId", m."VatRate", m."VatInclusion", m."WarrantyMonths", m."DeliveryDays", m."Desi", NULL, now(), now(), 1
            FROM catalog.products p JOIN catalog.product_models m ON m."TenantId" = p."TenantId" AND m."Id" = p."FamilyId"
            WHERE p."TenantId" = @tenant AND m."BrandId" IS NOT NULL
            ON CONFLICT DO NOTHING;
            INSERT INTO catalog.product_model_tags ("TenantId", "ModelId", "TagId", "CreatedAt")
            SELECT DISTINCT m."TenantId", o."Id", l."TagId", now()
            FROM catalog.product_models m
            JOIN catalog.product_model_tags l ON l."TenantId" = m."TenantId" AND l."ModelId" = m."Id"
            JOIN catalog.product_models s ON s."TenantId" = m."TenantId" AND s."BrandId" IS NOT NULL AND s."ModelCodeKey" = m."ModelCodeKey"
            JOIN catalog.products p ON p."TenantId" = s."TenantId" AND p."FamilyId" = s."Id"
            JOIN catalog.product_models o ON o."TenantId" = p."TenantId" AND o."BrandId" IS NULL AND o."ModelCodeKey" = '#' || replace(p."Id"::text, '-', '')
            WHERE m."TenantId" = @tenant AND m."BrandId" IS NOT NULL
            ON CONFLICT DO NOTHING;
            INSERT INTO catalog.product_model_tags ("TenantId", "ModelId", "TagId", "CreatedAt")
            SELECT DISTINCT m."TenantId", o."Id", l."TagId", now()
            FROM catalog.product_models m
            JOIN catalog.product_model_tags l ON l."TenantId" = m."TenantId" AND l."ModelId" = m."Id"
            JOIN catalog.product_models o ON o."TenantId" = m."TenantId" AND o."BrandId" IS NULL AND o."ModelCodeKey" = m."ModelCodeKey"
            WHERE m."TenantId" = @tenant AND m."BrandId" IS NOT NULL AND m."ModelCodeKey" NOT LIKE '#%'
            ON CONFLICT DO NOTHING;
            UPDATE catalog.products p SET "FamilyId" = o."Id"
            FROM catalog.product_models m, catalog.product_models o
            WHERE p."TenantId" = @tenant AND m."TenantId" = p."TenantId" AND m."Id" = p."FamilyId" AND m."BrandId" IS NOT NULL
              AND o."TenantId" = p."TenantId" AND o."BrandId" IS NULL AND o."ModelCodeKey" = '#' || replace(p."Id"::text, '-', '');
            UPDATE catalog.product_media md SET "FamilyId" = p."FamilyId"
            FROM catalog.products p
            WHERE md."TenantId" = @tenant AND p."TenantId" = md."TenantId" AND p."Id" = md."ProductId" AND md."FamilyId" IS DISTINCT FROM p."FamilyId"
            """),
        // No key, but the same link: an order line keeps its text and loses its variant.
        new("sales.order_lines", "catalog.product_variants", """UPDATE sales.order_lines SET "VariantId" = NULL WHERE "TenantId" = @tenant AND "VariantId" IS NOT NULL"""),
    ];

    // Tenant settings that hold history rather than configuration.
    public static readonly string[] HistorySettingKeys = ["invoice-workspace-hidden-packages"];

    // Tables listed above that a later release's migration creates, so a database may not have them yet. KATALOG-14 D5
    // step C: release 2b creates catalog.product_field_copies_archive; this release (2a) already classifies it, so a reset
    // still runs with this code on a 2b database (the deploy overlap, a code-only rollback 2b -> 2a). A table missing from
    // the database is simply not in the plan (BuildPlan reads the tables that exist). Release 2b empties this list.
    public static readonly string[] CreatedByALaterRelease = ["catalog.product_field_copies_archive"];

    // The schemas a reset inspects for tables.
    public static readonly string[] Schemas = ["billing", "catalog", "dashboard", "iam", "integration", "inventory", "ops", "sales", "public"];

    public static PanelResetTable? Find(string name) => Tables.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal));
}
