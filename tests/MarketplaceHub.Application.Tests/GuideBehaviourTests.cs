using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Facts the İşleyiş Kılavuzu states that the code can answer: each test reads the guide's section and the code's own source
// of that fact, and fails naming both. When one fails after a code change, the guide's section is updated in the same
// commit; when it fails after a guide edit, the guide said something the code does not do. No test here changes behaviour.
public sealed partial class GuideBehaviourTests
{
    private const string UpdateGuide = "If the code is what is meant, update the guide section; if the guide is what is meant, the code has drifted.";

    [GeneratedRegex("`(?<code>[^`]+)`")]
    private static partial Regex CodeSpanRegex();

    // 3.4 Ürünler listesi -------------------------------------------------------------------------------------------------

    [Fact]
    public void Section_3_4_names_every_action_of_the_selection_bar_under_its_group()
    {
        var source = File.ReadAllText(Path.Combine(TestRepository.Root(), "src", "MarketplaceHub.Web", "src", "features", "catalog", "products", "bulk-actions.ts"));
        var groups = Regex.Matches(source, @"\{ id: '(?<id>\w+)', label: '(?<label>[^']+)'").ToDictionary(match => match.Groups["id"].Value, match => match.Groups["label"].Value);
        var actions = Regex.Matches(source, @"id: '[\w.-]+', group: '(?<group>\w+)', label: '(?<label>[^']+)'").Select(match => (Group: match.Groups["group"].Value, Label: match.Groups["label"].Value)).ToList();
        Assert.True(groups.Count > 0 && actions.Count > 0, "bulk-actions.ts no longer reads as groups and actions; update this test.");
        var section = string.Join(' ', GuideDocument.Section("3.4").Split('\n', StringSplitOptions.TrimEntries));

        foreach (var (group, label) in groups)
        {
            var listed = Regex.Match(section, $@"\*\*{Regex.Escape(label)}\*\* \((?<actions>[^):]+)").Groups["actions"].Value.Split(", ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var inCode = actions.Where(action => action.Group == group).Select(action => action.Label).ToList();
            Assert.True(listed.SequenceEqual(inCode), $"{GuideDocument.PartOf("3.4")} section 3.4, \"{label}\": the guide lists {string.Join(", ", listed)}; bulk-actions.ts has {string.Join(", ", inCode)}. {UpdateGuide}");
        }
    }

    [Fact]
    public void Section_3_4_names_the_marketplaces_that_take_a_sale_request()
    {
        var names = SaleStatusPlatforms.All.Select(platform => PlatformProfile.Of(platform.Code).DisplayName).ToList();
        var heading = GuideDocument.Section("3.4").Split('\n').Single(line => line.StartsWith("**Tek pazaryerinde satışa açma ve kapatma**", StringComparison.Ordinal));
        var web = Regex.Match(File.ReadAllText(Path.Combine(TestRepository.Root(), "src", "MarketplaceHub.Web", "src", "shared", "platform-names.ts")), @"saleStatusPlatformCodes[^=]*= \[(?<codes>[^\]]+)\]").Groups["codes"].Value;

        Assert.True(names.All(name => heading.Contains(name, StringComparison.Ordinal)), $"{GuideDocument.PartOf("3.4")} section 3.4 names other marketplaces than SaleStatusPlatforms ({string.Join(", ", names)}). {UpdateGuide}");
        // The page offers it exactly where the API takes it.
        Assert.Equal(SaleStatusPlatforms.All.Select(platform => platform.Code).Order(StringComparer.Ordinal), web.Split(',').Select(code => code.Trim(' ', '\'')).Order(StringComparer.Ordinal));
    }

    // 6.4 Bütün iş tipleri ------------------------------------------------------------------------------------------------

    [Fact]
    public void Section_6_4_names_every_job_type_the_code_has_and_no_other()
    {
        var code = JobTypes();
        var rows = JobTypeRows();
        var patterns = rows.SelectMany(row => row.Patterns).ToList();

        var undocumented = code.Where(type => !patterns.Any(pattern => Matches(pattern, type))).Order(StringComparer.Ordinal).ToList();
        var unknown = patterns.Where(pattern => !code.Any(type => Matches(pattern, type))).Order(StringComparer.Ordinal).ToList();
        Assert.True(undocumented.Count == 0 && unknown.Count == 0,
            $"{GuideDocument.PartOf("6.4")} section 6.4 (\"Bütün iş tipleri\") and the job type constants (MarketplaceJobTypes, InvoicingJobTypes, PanelJobTypes, ProductMediaJobTypes, JobEnqueueSites) disagree. {UpdateGuide}\n"
            + $"Job types with no row in the guide: {string.Join(", ", undocumented)}\nGuide rows that name no job type of the code: {string.Join(", ", unknown)}");
    }

    [Fact]
    public void Section_6_4_gives_each_job_type_the_direction_and_the_name_the_panel_shows()
    {
        var catalogue = PanelJobCatalogue();
        var code = JobTypes();
        var problems = new List<string>();
        foreach (var row in JobTypeRows())
            foreach (var type in code.Where(type => row.Patterns.Any(pattern => Matches(pattern, type))))
            {
                if (!catalogue.TryGetValue(type, out var shown))
                {
                    problems.Add($"{type}: job-presentation.ts › catalogue has no entry, so the panel names it from its words");
                    continue;
                }

                if (shown.Direction != row.Direction) problems.Add($"{type}: the guide says Yön \"{row.Direction}\", the panel shows \"{shown.Direction}\"");
                if (!row.PanelName.Contains(shown.Action, StringComparison.Ordinal)) problems.Add($"{type}: the guide's Panel adı \"{row.PanelName}\" does not contain the panel's \"{shown.Action}\"");
            }

        Assert.True(problems.Count == 0,
            $"{GuideDocument.PartOf("6.4")} section 6.4 and src/MarketplaceHub.Web/src/features/operations/job-presentation.ts › catalogue disagree. {UpdateGuide}\n" + string.Join('\n', problems));
    }

    // 6.5 Kilit grupları --------------------------------------------------------------------------------------------------

    [Fact]
    public void Section_6_5_lists_exactly_the_lock_groups_the_job_types_fall_into()
    {
        var guide = GuideDocument.TableRows(GuideDocument.Section("6.5"))
            .Select(cells => CodeSpanRegex().Match(cells[0]))
            .Where(match => match.Success)
            .Select(match => match.Groups["code"].Value)
            .ToHashSet(StringComparer.Ordinal);
        var code = Constants(typeof(MarketplaceJobTypes)).Select(MarketplaceSyncExecutionLock.GroupFor).ToHashSet(StringComparer.Ordinal);
        Assert.True(guide.SetEquals(code),
            $"{GuideDocument.PartOf("6.5")} section 6.5 (\"Kilit grupları\") and MarketplaceSyncExecutionLock.GroupFor disagree. {UpdateGuide}\n"
            + $"Groups of the code with no row: {string.Join(", ", code.Except(guide).Order(StringComparer.Ordinal))}\nRows naming no group of the code: {string.Join(", ", guide.Except(code).Order(StringComparer.Ordinal))}");
    }

    // 2.3 Akışların sıklığı -----------------------------------------------------------------------------------------------

    [Fact]
    public void Section_2_3_states_the_scheduler_windows_and_cadences_of_the_policies()
    {
        var text = GuideDocument.Unwrapped(GuideDocument.Section("2.3"));
        var problems = new List<string>();
        void Pin(string what, string pattern, params (string Source, long Value)[] expected)
        {
            var match = Regex.Match(text, pattern, RegexOptions.CultureInvariant);
            if (!match.Success)
            {
                problems.Add($"{what}: the sentence was reworded, the test no longer finds /{pattern}/ (keep the numbers in the sentence, or update the pattern)");
                return;
            }

            for (var i = 0; i < expected.Length; i++)
            {
                var stated = long.Parse(match.Groups[i + 1].Value, CultureInfo.InvariantCulture);
                if (stated != expected[i].Value) problems.Add($"{what}: the guide says {stated}, {expected[i].Source} is {expected[i].Value}");
            }
        }

        var workerSettings = GuideDocument.Read("src/MarketplaceHub.Worker/appsettings.json");
        var scan = Regex.Match(workerSettings, "\"SchedulerScanSeconds\":\\s*(\\d+)", RegexOptions.CultureInvariant);
        Assert.True(scan.Success, "src/MarketplaceHub.Worker/appsettings.json no longer sets Worker:SchedulerScanSeconds.");

        // The lower bound is a number in the producer's own clamp, not a constant.
        var clamp = Regex.Match(GuideDocument.Read("src/MarketplaceHub.Infrastructure/Persistence/ScheduledJobProducer.cs"),
            @"Math\.Clamp\(row\.Policy\.IntervalSeconds, (\d+), ScheduledOrderPollingCadencePolicy\.MaximumIntervalSeconds\)", RegexOptions.CultureInvariant);
        Assert.True(clamp.Success, "ScheduledJobProducer.EnqueueDueAsync no longer clamps the policy interval the way this test reads it.");

        Pin("Scheduler scan", @"`Worker:SchedulerScanSeconds`, varsayılan (\d+)\)", ("Worker appsettings.json Worker:SchedulerScanSeconds", long.Parse(scan.Groups[1].Value, CultureInfo.InvariantCulture)));
        Pin("Kontrol Sıklığı bounds", @"\*\*Kontrol Sıklığı\*\* (\d+) sn – (\d+) gün arasına sıkıştırılır",
            ("the lower bound of ScheduledJobProducer.EnqueueDueAsync", long.Parse(clamp.Groups[1].Value, CultureInfo.InvariantCulture)),
            ("ScheduledOrderPollingCadencePolicy.MaximumIntervalSeconds in days", ScheduledOrderPollingCadencePolicy.MaximumIntervalSeconds / 86_400));
        Pin("Daily window", @"yalnız (\d+):00–(\d+):00 İstanbul arasında\*\*",
            ("DailyScheduleWindowPolicy.WindowStart", (long)DailyScheduleWindowPolicy.WindowStart.TotalHours), ("DailyScheduleWindowPolicy.WindowEnd", (long)DailyScheduleWindowPolicy.WindowEnd.TotalHours));
        Pin("Yayın Kontrolü window", @"Yayın Kontrolü \(gece çalışır\) (\d+):00–(\d+):00 İstanbul",
            ("ListingVerificationPolicy.WindowStart", (long)ListingVerificationPolicy.WindowStart.TotalHours), ("ListingVerificationPolicy.WindowEnd", (long)ListingVerificationPolicy.WindowEnd.TotalHours));
        Pin("Yayın Kontrolü row", @"\| Yayın Kontrolü \(gece çalışır\) \| her gece (\d+):00–(\d+):00",
            ("ListingVerificationPolicy.WindowStart", (long)ListingVerificationPolicy.WindowStart.TotalHours), ("ListingVerificationPolicy.WindowEnd", (long)ListingVerificationPolicy.WindowEnd.TotalHours));
        Pin("Reference read window", @"bir anda (\d+):00–(\d+):00 İstanbul arasında okunur",
            ("ReferenceReadSchedulePolicy.DefaultWindowStart", (long)ReferenceReadSchedulePolicy.DefaultWindowStart.TotalHours),
            ("ReferenceReadSchedulePolicy.DefaultWindowStart + DefaultWindowLength", (long)(ReferenceReadSchedulePolicy.DefaultWindowStart + ReferenceReadSchedulePolicy.DefaultWindowLength).TotalHours));
        Pin("Order interval", @"altı pazaryerinde (\d+) sn'ye indirilir", ("ScheduledOrderPollingCadencePolicy.UnnotifiedOrderIntervalSeconds", ScheduledOrderPollingCadencePolicy.UnnotifiedOrderIntervalSeconds));
        Pin("Return floor", @"hiçbir zaman (\d+) dakikadan sık yapılmaz", ("ReturnCadencePolicy.BaseSeconds in minutes", ReturnCadencePolicy.BaseSeconds / 60));
        Pin("Webhook safety net", @"sipariş okuması (\d+) dk'lık güvenlik ağına", ("WebhookPollingPolicy.SafetyNetSeconds in minutes", WebhookPollingPolicy.SafetyNetSeconds / 60));
        Pin("Webhook health", @"(\d+) saat sessizlik ya da (\d+) saatte (\d+) boşluk",
            ("WebhookPollingPolicy.SilenceLimit", (long)WebhookPollingPolicy.SilenceLimit.TotalHours), ("WebhookPollingPolicy.GapWindow", (long)WebhookPollingPolicy.GapWindow.TotalHours),
            ("WebhookPollingPolicy.GapLimit", WebhookPollingPolicy.GapLimit));
        Pin("Quiet returns", @"açık iade yoksa (\d+) dk \(1 gün sessiz\), (\d+) dk \(1 hafta sessiz\)",
            ("ReturnCadencePolicy.QuietSeconds in minutes", ReturnCadencePolicy.QuietSeconds / 60), ("ReturnCadencePolicy.LongQuietSeconds in minutes", ReturnCadencePolicy.LongQuietSeconds / 60));
        Pin("Notified returns", @"onda (\d+)/(\d+) dk",
            ("ReturnCadencePolicy.NotifiedOpenSeconds in minutes", ReturnCadencePolicy.NotifiedOpenSeconds / 60), ("ReturnCadencePolicy.NotifiedQuietSeconds in minutes", ReturnCadencePolicy.NotifiedQuietSeconds / 60));

        Assert.True(problems.Count == 0, $"{GuideDocument.PartOf("2.3")} section 2.3 (\"Akışların sıklığı\") and the scheduling policies disagree. {UpdateGuide}\n" + string.Join('\n', problems));
    }

    // Pazaryerleri: 2.3, 2.9, 2.10, 4.4, 8, 10 -----------------------------------------------------------------------------

    [Fact]
    public void The_marketplace_columns_are_the_six_marketplaces_in_the_panels_order()
    {
        var expected = PlatformProfile.All.Select(profile => profile.DisplayName).ToArray();
        foreach (var (section, firstCell) in new[] { ("2.3", "Akış"), ("2.9", string.Empty) })
        {
            var header = GuideDocument.TableRows(GuideDocument.Section(section)).FirstOrDefault(cells => cells[0] == firstCell && cells.Length == expected.Length + 1);
            Assert.True(header is not null, $"{GuideDocument.PartOf(section)} section {section}: the table whose header starts with \"| {firstCell} |\" and has one column per marketplace is gone.");
            Assert.True(header.Skip(1).SequenceEqual(expected, StringComparer.Ordinal),
                $"{GuideDocument.PartOf(section)} section {section}: the table's columns are {string.Join(", ", header.Skip(1))}; PlatformProfile.All is {string.Join(", ", expected)}. {UpdateGuide}");
        }
    }

    [Fact]
    public void Section_2_9_says_which_marketplaces_have_customer_questions()
    {
        var row = GuideDocument.TableRows(GuideDocument.Section("2.9")).SingleOrDefault(cells => cells[0] == "Soru");
        Assert.True(row is not null && row.Length == PlatformProfile.All.Count + 1, $"{GuideDocument.PartOf("2.9")} section 2.9 has no \"Soru\" row with one cell per marketplace.");
        var problems = PlatformProfile.All
            .Select((profile, index) => (profile, Stated: row[index + 1], Expected: profile.Questions is null ? "Yok" : "Var"))
            .Where(x => x.Stated != x.Expected)
            .Select(x => $"{x.profile.DisplayName}: the guide says {x.Stated}, PlatformProfile.Questions says {x.Expected}")
            .ToList();
        Assert.True(problems.Count == 0, $"{GuideDocument.PartOf("2.9")} section 2.9, row \"Soru\", and PlatformProfile disagree. {UpdateGuide}\n" + string.Join('\n', problems));
    }

    [Fact]
    public void Every_place_that_says_which_invoice_link_a_marketplace_gets_agrees_with_the_link_policy()
    {
        var provider = PlatformProfile.All.Where(profile => MarketplaceInvoiceLinkPolicy.UsesProviderLink(profile.Code, null)).Select(profile => profile.DisplayName).ToList();
        var panel = PlatformProfile.All.Where(profile => !MarketplaceInvoiceLinkPolicy.UsesProviderLink(profile.Code, null)).Select(profile => profile.DisplayName).ToList();
        var problems = new List<string>();
        void Compare(string section, string what, string pattern, bool panelOnlyStated = false)
        {
            var match = Regex.Match(GuideDocument.Unwrapped(GuideDocument.Section(section)), pattern, RegexOptions.CultureInvariant);
            if (!match.Success)
            {
                problems.Add($"{GuideDocument.PartOf(section)} section {section} ({what}): the sentence was reworded, the test no longer finds /{pattern}/");
                return;
            }

            if (!panelOnlyStated && !SameNames(match.Groups["provider"].Value, provider))
                problems.Add($"{GuideDocument.PartOf(section)} section {section} ({what}): E-Faturam's link is said to go to \"{match.Groups["provider"].Value}\"; the policy sends it to {string.Join(", ", provider)}");
            if (!SameNames(match.Groups["panel"].Value, panel))
                problems.Add($"{GuideDocument.PartOf(section)} section {section} ({what}): the panel's link is said to go to \"{match.Groups["panel"].Value}\"; the policy sends it to {string.Join(", ", panel)}");
        }

        Compare("4.4", "Fatura linki iletimi", @"- \*\*(?<provider>[^*]+)\*\*: E-Faturam'ın kalıcı belge adresi .*?- \*\*(?<panel>[^*]+)\*\*: panelin kalıcı linki");
        Compare("8", "Fatura iletimi", @"\((?<provider>[^():;]+): E-Faturam'ın kalıcı linki; (?<panel>[^():;]+): panel linki\)");
        Compare("10", "Fatura linki", @"Fatura linki: (?<provider>[^;:]+?)'\p{L}+ E-Faturam'ın kalıcı linki, (?<panel>[^;:]+?)'\p{L}+ panel linki");
        Compare("2.10", "InvoiceLinkPanelOnly", @"`InvoiceLinkPanelOnly`: (?<panel>[^)]+)\)", panelOnlyStated: true);

        Assert.True(problems.Count == 0, $"The guide and MarketplaceInvoiceLinkPolicy / PlatformProfile.InvoiceLinkPanelOnly disagree. {UpdateGuide}\n" + string.Join('\n', problems));
    }

    // 7.5 Kullanıcılar, roller, izinler -----------------------------------------------------------------------------------

    [Fact]
    public void Section_7_5_names_the_roles_the_gate_knows()
    {
        var guide = RoleNames().Values.ToHashSet(StringComparer.Ordinal);
        var source = GuideDocument.Read("src/MarketplaceHub.Api/Security/RoleAuthorizationMiddleware.cs");
        var start = source.IndexOf("private static string Normalize(", StringComparison.Ordinal);
        Assert.True(start >= 0, "RoleAuthorizationMiddleware.Normalize was renamed or moved; point this test at the place that lists the role codes.");
        var code = Regex.Matches(source[start..], "\"(?<role>[A-Z]+)\" => \"\\k<role>\"").Select(match => match.Groups["role"].Value).ToHashSet(StringComparer.Ordinal);
        Assert.True(code.Count > 0 && guide.SetEquals(code),
            $"{GuideDocument.PartOf("7.5")} section 7.5 (\"Roller\") names {string.Join(", ", guide.Order(StringComparer.Ordinal))}; RoleAuthorizationMiddleware.Normalize knows {string.Join(", ", code.Order(StringComparer.Ordinal))}. {UpdateGuide}");
    }

    public static TheoryData<string, string[]> PermissionRows => new()
    {
        { "Her okuma", ["GET /api/v1/orders", "GET /api/v1/products/1", "GET /api/v1/invoices"] },
        { "Fatura PDF ve belgelerini açma", ["GET /api/v1/invoices/1/content", "GET /api/v1/invoice-workspace/1/content", "CanOpenInvoiceDocuments"] },
        { "Etiket ve gönderi belgeleri", ["GET /api/v1/shipments/1/content"] },
        { "Pazaryerini canlı sorgulayan okumalar", ["GET /api/v1/orders/1/finance", "GET /api/v1/returns/1/rejection-reasons", "GET /api/v1/shipments/1/changeable-cargo-companies"] },
        { "Alarm Bildirimleri, Yapay Zekâ, Kullanıcılar, Paneli Tamamen Sıfırla (okuma dahil)",
            ["GET /api/v1/settings/alert-email", "GET /api/v1/settings/ai/usage", "GET /api/v1/settings/users", "GET /api/v1/settings/factory-reset", "POST /api/v1/settings/users"] },
        { "Maliyet, kâr, sermaye ve kâr oranı görme", ["CanSeeCostAndProfit", "GET /api/v1/products/transfer/export.xlsx"] },
        { "Alıcı kişisel verisini görme", ["CanSeePersonalData"] },
        { "Google Drive Yedeği: hedefi değiştiren her şey (kaydetme, Google ile Bağlan, Bağlantıyı Kes)", ["PUT /api/v1/settings/offsite-backup", "POST /api/v1/settings/offsite-backup/google/complete"] },
        { "Sipariş işleri (işleme alma, paket vb.)", ["POST /api/v1/orders/1/packages", "POST /api/v1/orders/pick"] },
        { "\"Etiket yazdırıldı\" kaydı", ["POST /api/v1/orders/1/label-printed"] },
        { "Ürün, katalog, stok, eşleştirme, iade ve soru işleri",
            ["POST /api/v1/products", "POST /api/v1/catalog/categories", "PUT /api/v1/inventory/1/on-hand", "POST /api/v1/mappings/categories", "POST /api/v1/returns/1/decision", "POST /api/v1/questions/1/answer"] },
        { "Toplu Değer Ata", ["POST /api/v1/products/bulk-field", "POST /api/v1/products/bulk-attribute"] },
        { "Tek pazaryerinde satışa açma, kapatma (Ürünler sayfası ve Pazarama bağlantısındaki satış durumu paneli)", ["POST /api/v1/products/sale-status", "POST /api/v1/products/sale-status/preview", "POST /api/v1/connections/1/sale-status-jobs"] },
        { "Hızlı Güncelle seçiminin kaydı (`/settings/platform-update`)", ["PUT /api/v1/settings/platform-update"] },
        { "Fatura kesme, iptal, pazaryerine iletme, link kaldırma",
            ["POST /api/v1/invoices/1/submit-jobs", "POST /api/v1/invoices/1/cancellation-jobs", "POST /api/v1/invoices/1/marketplace-delivery-jobs", "DELETE /api/v1/invoices/1/marketplace-link-revocations/2"] },
        { "Fatura önizlemesini onaylama, elle yüklenen faturanın linkini gönderme", ["POST /api/v1/invoice-workspace/1/confirm", "POST /api/v1/invoice-workspace/1/delivery-jobs"] },
        { "Diğer fatura işleri", ["POST /api/v1/invoices/1/validate", "POST /api/v1/invoice-workspace/1/preview"] },
        { "Bağlantı oluşturma, kimlik değiştirme, test siparişi, veri sıfırlama ve Tam Sıfırlama, webhook kaydı, dış yazma anahtarları",
            ["POST /api/v1/connections", "PUT /api/v1/connections/1/credential", "POST /api/v1/connections/1/stage-test-order-jobs", "POST /api/v1/connections/1/data-reset", "POST /api/v1/connections/1/full-reset",
                "POST /api/v1/connections/1/instant-notifications", "PUT /api/v1/connections/1/external-write-group"] },
        { "E-Faturam test ortamı yetki kontrolü (`stage-capability-probe-jobs`)", ["POST /api/v1/invoices/stage-capability-probe-jobs"] },
        { "Eşlenmeyen her yazma (ayarlar ve İşlem Takibi'nde yeniden dene/iptal dahil)", ["POST /api/v1/jobs/1/retry", "PUT /api/v1/settings/appearance", "POST /api/v1/an-area-no-rule-names"] },
    };

    [Theory]
    [MemberData(nameof(PermissionRows))]
    public void Section_7_5_gives_a_permission_row_the_roles_the_gate_lets_through(string row, string[] samples)
    {
        var names = RoleNames();
        var cells = GuideDocument.TableRows(GuideDocument.Section("7.5")).SingleOrDefault(cells => cells[0] == row);
        Assert.True(cells is not null && cells.Length >= 2,
            $"{GuideDocument.PartOf("7.5")} section 7.5 has no permission row \"{row}\" (renamed or removed: update PermissionRows in this test with the row's new name and requests).");
        var stated = RolesStated(cells[1], names);

        foreach (var sample in samples)
        {
            HashSet<string> allowed = sample switch
            {
                "CanOpenInvoiceDocuments" => [.. names.Values.Where(RoleAuthorizationMiddleware.CanOpenInvoiceDocuments)],
                "CanSeeCostAndProfit" => [.. names.Values.Where(RoleAuthorizationMiddleware.CanSeeCostAndProfit)],
                "CanSeePersonalData" => [.. names.Values.Where(RoleAuthorizationMiddleware.CanSeePersonalData)],
                _ => [.. RoleAuthorizationMiddleware.RolesFor(sample.Split(' ')[0], sample.Split(' ')[1]) ?? (IEnumerable<string>)names.Values]
            };
            Assert.True(stated.SetEquals(allowed),
                $"{GuideDocument.PartOf("7.5")} section 7.5, row \"{row}\": the guide allows {string.Join(", ", stated.Order(StringComparer.Ordinal))}; "
                + $"RoleAuthorizationMiddleware ({sample}) allows {string.Join(", ", allowed.Order(StringComparer.Ordinal))}. {UpdateGuide}");
        }
    }

    // 3.13 Eksikleri Gider ------------------------------------------------------------------------------------------------

    [Fact]
    public void Section_3_13_says_how_long_the_gap_tab_waits_and_who_saves_its_mappings()
    {
        const string waitFile = "src/MarketplaceHub.Web/src/features/catalog/publication-readiness-wait.ts";
        const string roleFile = "src/MarketplaceHub.Web/src/features/elevated-role.ts";
        var wait = GuideDocument.Read(waitFile);
        var stated = Regex.Match(GuideDocument.Unwrapped(GuideDocument.Section("3.13")), @"(?<poll>\d+) saniyede bir, en çok (?<limit>\d+) saniye", RegexOptions.CultureInvariant);
        Assert.True(stated.Success, $"{GuideDocument.PartOf("3.13")} section 3.13 no longer says \"N saniyede bir, en çok M saniye\" (the sentence was reworded: update this test).");
        Assert.Equal((Milliseconds(wait, "READINESS_WAIT_POLL_MS"), Milliseconds(wait, "READINESS_WAIT_LIMIT_MS")),
            (int.Parse(stated.Groups["poll"].Value, CultureInfo.InvariantCulture) * 1000, int.Parse(stated.Groups["limit"].Value, CultureInfo.InvariantCulture) * 1000));

        // The pickers are hidden from exactly the roles the mapping routes refuse.
        var roles = Regex.Match(GuideDocument.Read(roleFile), @"MAPPING_ROLES[^=]*= \[(?<roles>[^\]]+)\]", RegexOptions.CultureInvariant).Groups["roles"].Value.Split(',').Select(role => role.Trim(' ', '\''));
        Assert.Equal(RoleAuthorizationMiddleware.RolesFor("PUT", "/api/v1/mappings/categories/1")!.Order(StringComparer.Ordinal), roles.Order(StringComparer.Ordinal));

        static int Milliseconds(string source, string name) =>
            int.Parse(Regex.Match(source, name + @" = (?<value>[\d_]+)", RegexOptions.CultureInvariant).Groups["value"].Value.Replace("_", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture);
    }

    // 1.1 Menü ve sayfalar ------------------------------------------------------------------------------------------------

    [Fact]
    public void Section_1_1_lists_the_menu_in_the_order_the_panel_shows_it()
    {
        var app = GuideDocument.Read("src/MarketplaceHub.Web/src/app/App.tsx");
        var start = app.IndexOf("const menuGroups", StringComparison.Ordinal);
        var end = app.IndexOf("const entryItem", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "App.tsx › menuGroups / settingsEntry were renamed or moved; point this test at the menu's definition.");
        var entries = Regex.Matches(app[start..end], @"\{ to: '(?<to>[^']+)', icon: '[^']+', label: '(?<label>[^']+)'").Select(match => (Label: match.Groups["label"].Value, To: match.Groups["to"].Value)).ToList();
        Assert.True(entries.Count > 5, "The menu entries of App.tsx › menuGroups could not be read; the pattern may be broken.");

        var section = GuideDocument.Section("1.1");
        var sentence = Regex.Match(GuideDocument.Unwrapped(section), @"\*\*Sol menü\*\* sırasıyla: (?<list>[^.]+)\. Altta \*\*(?<settings>[^*]+)\*\*", RegexOptions.CultureInvariant);
        Assert.True(sentence.Success, $"{GuideDocument.PartOf("1.1")} section 1.1: the sentence \"**Sol menü** sırasıyla: …. Altta **…**\" was reworded; the test no longer finds the menu's order.");
        var stated = sentence.Groups["list"].Value.Split(", ").Append(sentence.Groups["settings"].Value).ToList();
        Assert.True(stated.SequenceEqual(entries.Select(entry => entry.Label), StringComparer.Ordinal),
            $"{GuideDocument.PartOf("1.1")} section 1.1 lists the menu as {string.Join(", ", stated)}; App.tsx › menuGroups and settingsEntry give {string.Join(", ", entries.Select(entry => entry.Label))}. {UpdateGuide}");

        var rows = GuideDocument.TableRows(section)
            .Select(cells => Regex.Match(cells[0], @"^\*\*(?<label>[^*]+)\*\* \(`(?<to>[^`]+)`"))
            .Where(match => match.Success)
            .Select(match => (Label: match.Groups["label"].Value, To: match.Groups["to"].Value))
            .ToList();
        Assert.True(rows.SequenceEqual(entries),
            $"{GuideDocument.PartOf("1.1")} section 1.1: the page table's rows are {string.Join(", ", rows.Select(row => $"{row.Label} ({row.To})"))}; "
            + $"the menu is {string.Join(", ", entries.Select(entry => $"{entry.Label} ({entry.To})"))}. {UpdateGuide}");
    }

    [Fact]
    public void Section_1_1_names_every_address_the_panel_routes_and_no_other()
    {
        var app = GuideDocument.Read("src/MarketplaceHub.Web/src/app/App.tsx");
        var routes = Regex.Matches(app, "<Route path=\"(?<path>/[^\"]*)\"").Select(match => match.Groups["path"].Value).ToHashSet(StringComparer.Ordinal);
        Assert.True(routes.Count > 20, "The routes of App.tsx could not be read; the pattern may be broken.");
        var guide = CodeSpanRegex().Matches(GuideDocument.Section("1.1"))
            .Select(match => match.Groups["code"].Value)
            .Where(code => code.StartsWith('/') && !code.Contains('?', StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(guide.SetEquals(routes),
            $"{GuideDocument.PartOf("1.1")} section 1.1 (\"Menü ve sayfalar\") and the routes of src/MarketplaceHub.Web/src/app/App.tsx disagree. {UpdateGuide}\n"
            + $"Routes the guide does not name: {string.Join(", ", routes.Except(guide).Order(StringComparer.Ordinal))}\nAddresses in the guide with no route: {string.Join(", ", guide.Except(routes).Order(StringComparer.Ordinal))}");
    }

    // Ayar anahtarları ----------------------------------------------------------------------------------------------------

    [Fact]
    public void Every_setting_key_and_environment_variable_the_guide_names_is_one_the_code_reads()
    {
        var root = TestRepository.Root();
        var guide = GuideDocument.AllText();
        var keys = Regex.Matches(guide, @"`(?<key>[A-Z][A-Za-z]+(?::[A-Z][A-Za-z]+)+)`").Select(match => match.Groups["key"].Value).ToHashSet(StringComparer.Ordinal);
        var variables = Regex.Matches(guide, @"MARKETPLACEHUB_[A-Z0-9_]+").Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
        Assert.True(keys.Count >= 10 && variables.Count >= 5, $"Only {keys.Count} setting keys and {variables.Count} environment variables were found in the guide; the patterns may be broken.");

        // The C# sources as written (a key is a string literal) and the shipped settings files; build output and the web app are left out.
        var source = string.Join('\n', Directory.EnumerateFiles(Path.Combine(root, "src"), "*", SearchOption.AllDirectories)
            .Where(file => Path.GetExtension(file) == ".cs" || Path.GetFileName(file).StartsWith("appsettings", StringComparison.Ordinal) && Path.GetExtension(file) == ".json")
            .Select(file => (Path: file, Name: Path.GetRelativePath(root, file).Replace('\\', '/')))
            .Where(file => !file.Name.Contains("/bin/", StringComparison.Ordinal) && !file.Name.Contains("/obj/", StringComparison.Ordinal) && !file.Name.Contains("/MarketplaceHub.Web/", StringComparison.Ordinal))
            .Select(file => File.ReadAllText(file.Path)));
        var deployment = string.Join('\n', new[] { "deploy", ".github", "tests/ops", "tests/MarketplaceHub.Application.Tests/ArchitectureTests" }
            .SelectMany(folder => Directory.GetFiles(Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar)), "*", SearchOption.AllDirectories))
            .Where(file => Path.GetExtension(file) is ".yaml" or ".yml" or ".sh" or ".cs" or ".env" or ".example")
            .Select(File.ReadAllText));

        // A key is read either whole ("Worker:SchedulerScanSeconds") or as a section and a name inside it.
        var unknownKeys = keys.Where(key => !source.Contains(key, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        // A name that ends in "_" is a family the guide names by its prefix (MARKETPLACEHUB_WRITE_GATE_…).
        var unknownVariables = variables.Where(variable => !deployment.Contains(variable, StringComparison.Ordinal) && !source.Contains(variable, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        Assert.True(unknownKeys.Count == 0 && unknownVariables.Count == 0,
            $"The guide names settings nothing reads (renamed or removed in the code: update the guide's sentence). "
            + $"Setting keys not found under src/: {string.Join(", ", unknownKeys)}. Environment variables not found under deploy/, .github/, tests/ or src/: {string.Join(", ", unknownVariables)}.");
    }

    // Helpers -------------------------------------------------------------------------------------------------------------

    private sealed record JobTypeRow(IReadOnlyList<string> Patterns, string PanelName, string Direction);

    private static HashSet<string> JobTypes() =>
    [
        .. Constants(typeof(MarketplaceJobTypes)), .. Constants(typeof(InvoicingJobTypes)), .. Constants(typeof(PanelJobTypes)), .. Constants(typeof(ProductMediaJobTypes)),
        .. JobEnqueueSites.All.Select(site => site.SampleJobType)
    ];

    // The public string constants of a job type class that are job types (upper-case words; a key prefix is not one).
    private static IEnumerable<string> Constants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Where(value => Regex.IsMatch(value, "^[A-Z0-9]+(?:_[A-Z0-9]+)*$"));

    private static List<JobTypeRow> JobTypeRows()
    {
        var rows = GuideDocument.TableRows(GuideDocument.Section("6.4"))
            .Where(cells => cells.Length == 4 && cells[0].StartsWith('`'))
            .Select(cells => new JobTypeRow([.. CodeSpanRegex().Matches(cells[0]).SelectMany(match => Expand(match.Groups["code"].Value))], cells[1], cells[2]))
            .ToList();
        Assert.True(rows.Count > 30, $"{GuideDocument.PartOf("6.4")} section 6.4: only {rows.Count} job type rows (| `TYPE` | Panel adı | Yön | Tetikleyici |) were found; the table changed shape.");
        return rows;
    }

    // "SHOPIFY_/HEPSIBURADA_PRODUCT_SYNC" is the guide's short form of two types that share an ending.
    private static IEnumerable<string> Expand(string token)
    {
        var parts = token.Split('/');
        var last = parts[^1];
        foreach (var part in parts)
            yield return part.EndsWith('_') && part != last ? part + last[(last.IndexOf('_', StringComparison.Ordinal) + 1)..] : part;
    }

    // "*_ORDER_SYNC" stands for every type with that ending.
    private static bool Matches(string pattern, string type) =>
        pattern.StartsWith('*') ? type.EndsWith(pattern[1..], StringComparison.Ordinal) : string.Equals(pattern, type, StringComparison.Ordinal);

    // job-presentation.ts › catalogue: each job type's direction (Okuma, Yazma, Bildirim, Panel İçi) and action name.
    private static Dictionary<string, (string Direction, string Action)> PanelJobCatalogue()
    {
        const string path = "src/MarketplaceHub.Web/src/features/operations/job-presentation.ts";
        const string call = @"job\(\s*'[^']*',\s*'[^']*',\s*(?<direction>[A-Z]+),\s*'(?<action>[^']*)'";
        var source = GuideDocument.Read(path);
        var directions = Regex.Matches(source, @"const (?<name>[A-Z]+): JobDirection = '(?<label>[^']+)'").ToDictionary(match => match.Groups["name"].Value, match => match.Groups["label"].Value, StringComparer.Ordinal);
        var shared = Regex.Matches(source, @"const (?<name>\w+) = " + call).ToDictionary(match => match.Groups["name"].Value, match => (directions[match.Groups["direction"].Value], match.Groups["action"].Value), StringComparer.Ordinal);
        var start = source.IndexOf("const catalogue", StringComparison.Ordinal);
        var end = source.IndexOf("\n}\n", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start && directions.Count == 4, $"{path} › catalogue changed shape; this test can no longer read it.");

        var result = new Dictionary<string, (string Direction, string Action)>(StringComparer.Ordinal);
        foreach (Match entry in Regex.Matches(source[start..end], @"\b(?<type>[A-Z][A-Z0-9_]+): (?:" + call + @"|(?<shared>[a-z]\w*)\b)"))
            result[entry.Groups["type"].Value] = entry.Groups["shared"].Success ? shared[entry.Groups["shared"].Value] : (directions[entry.Groups["direction"].Value], entry.Groups["action"].Value);
        Assert.True(result.Count > 60, $"{path} › catalogue: only {result.Count} entries were read; the pattern may be broken.");
        return result;
    }

    // "Sahip (`OWNER`), Yönetici (`ADMINISTRATOR`), …": the guide's own names of the role codes.
    private static Dictionary<string, string> RoleNames()
    {
        var line = Regex.Match(GuideDocument.Unwrapped(GuideDocument.Section("7.5")), @"\*\*Roller\*\*: (?<list>.+?) \(`RoleAuthorizationMiddleware\.cs`", RegexOptions.CultureInvariant);
        Assert.True(line.Success, $"{GuideDocument.PartOf("7.5")} section 7.5: the \"**Roller**: Ad (`KOD`), …\" line was reworded; the test no longer finds the roles.");
        var names = Regex.Matches(line.Groups["list"].Value, @"(?<name>\p{Lu}[\p{L} ]*?) \(`(?<code>[A-Z]+)`\)").ToDictionary(match => match.Groups["name"].Value, match => match.Groups["code"].Value, StringComparer.Ordinal);
        Assert.True(names.Count >= 5, $"{GuideDocument.PartOf("7.5")} section 7.5: only {names.Count} roles were read from the \"Roller\" line.");
        return names;
    }

    // The roles a permission cell opens with: "Sahip, Yönetici (…)", "Yalnız Sahip; …", "Salt Okunur hariç hepsi", "Bütün roller …".
    private static HashSet<string> RolesStated(string cell, Dictionary<string, string> names)
    {
        var clause = Regex.Split(cell.Replace("*", string.Empty, StringComparison.Ordinal), @"\. |;| \(|: ")[0];
        var named = names.Where(pair => Regex.IsMatch(clause, $@"(?<![\p{{L}}]){Regex.Escape(pair.Key)}(?![\p{{L}}])")).Select(pair => pair.Value).ToHashSet(StringComparer.Ordinal);
        if (clause.Contains("hariç hepsi", StringComparison.Ordinal)) return [.. names.Values.Except(named)];
        return clause.Contains("Bütün roller", StringComparison.Ordinal) ? [.. names.Values] : named;
    }

    // "Trendyol, Hepsiburada ve Shopify" names exactly these marketplaces (the guide writes n11 both ways).
    private static bool SameNames(string stated, IReadOnlyCollection<string> expected) =>
        Regex.Split(stated.Trim(), @",\s*|\s+ve\s+").Where(name => name.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected);
}
