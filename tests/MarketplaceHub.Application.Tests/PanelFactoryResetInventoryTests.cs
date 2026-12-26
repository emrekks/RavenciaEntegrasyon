using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Ayarlar › Veri: every table the application has is classified; the categories together are exactly what Paneli Tamamen
// Sıfırla removes (every tenant table but the kept ones); every choice of categories plans without a broken key, and the
// delete order runs the categories in the order the page lists them.
public sealed class PanelFactoryResetInventoryTests
{
    // The tables the migrations create with SQL, outside the EF model.
    private static readonly string[] RawTables = ["integration.connection_backoffs", "integration.rate_limit_buckets", "integration.rate_limit_usage", "integration.rate_limit_bucket_connections", "integration.marketplace_circuits", "integration.job_quota_parks", "integration.quota_full_buckets", "public.__EFMigrationsHistory"];

    private static IModel Model()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=unused").Options);
        return db.Model;
    }

    private static string? TableOf(IEntityType entity) => entity.GetTableName() is { } name ? $"{entity.GetSchema() ?? "public"}.{name}" : null;

    private static (List<string> Tables, HashSet<string> TenantColumns, List<PanelFactoryResetService.ForeignKey> Keys) Schema()
    {
        var model = Model();
        var entities = model.GetEntityTypes().Where(x => TableOf(x) is not null).ToList();
        var tables = entities.Select(x => TableOf(x)!).Concat(RawTables).Distinct(StringComparer.Ordinal).ToList();
        var tenant = entities.Where(x => x.FindProperty("TenantId") is not null).Select(x => TableOf(x)!).ToHashSet(StringComparer.Ordinal);
        var keys = entities.SelectMany(x => x.GetForeignKeys().Where(fk => TableOf(fk.PrincipalEntityType) is not null)
                .Select(fk => new PanelFactoryResetService.ForeignKey(TableOf(x)!, TableOf(fk.PrincipalEntityType)!, fk.DeleteBehavior is DeleteBehavior.Cascade or DeleteBehavior.SetNull)))
            .Distinct().ToList();
        return (tables, tenant, keys);
    }

    [Fact]
    public void EveryTable_IsClassifiedOnce_AndEveryListedTableExists()
    {
        var (tables, _, _) = Schema();
        Assert.Equal([], tables.Where(x => PanelFactoryResetInventory.Find(x) is null).ToList());
        Assert.Empty(PanelFactoryResetInventory.Tables.GroupBy(x => x.Name).Where(x => x.Count() > 1).Select(x => x.Key));
        Assert.Empty(PanelFactoryResetInventory.Tables.Select(x => x.Name).Except(tables).Except(PanelFactoryResetInventory.CreatedByALaterRelease));
        // A table a later release creates is not in this model yet (once it is, it leaves CreatedByALaterRelease).
        Assert.Empty(PanelFactoryResetInventory.CreatedByALaterRelease.Intersect(tables));
        Assert.All(PanelFactoryResetInventory.Tables.Where(x => x.Action != PanelResetAction.Keep), x => Assert.NotNull(x.Group));
        Assert.All(PanelFactoryResetInventory.Groups, group => Assert.Contains(PanelFactoryResetInventory.Tables, x => x.Group == group && x.Action != PanelResetAction.Keep));
    }

    [Fact]
    public void TheCategoriesTogether_AreExactlyTheFullReset_EveryTenantTableButTheKeptOnes()
    {
        var (tables, tenant, keys) = Schema();
        var byCategory = PanelFactoryResetInventory.Groups.SelectMany(group => PanelFactoryResetInventory.Tables.Where(x => x.Group == group && x.Action == PanelResetAction.Delete).Select(x => x.Name)).Except(PanelFactoryResetInventory.CreatedByALaterRelease).Order(StringComparer.Ordinal).ToList();
        var full = PanelFactoryResetService.BuildPlan(tables, tenant, keys, PanelFactoryResetInventory.Groups).Order.Select(x => x.Name).Order(StringComparer.Ordinal).ToList();
        var kept = PanelFactoryResetInventory.Tables.Where(x => x.Action != PanelResetAction.Delete).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var tenantTablesButKept = tenant.Where(x => !kept.Contains(x)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(tenantTablesButKept, byCategory);
        Assert.Equal(tenantTablesButKept, full);
        Assert.Equal(PanelFactoryResetInventory.Groups.Select(x => x.Key), PanelFactoryResetInventory.Close(PanelFactoryResetInventory.Groups.Select(x => x.Key))!.Select(x => x.Key));
    }

    [Fact]
    public void EveryChoiceOfCategories_PlansChildrenFirst_InCategoryOrder_WithoutABrokenKey()
    {
        var (tables, tenant, keys) = Schema();
        var groups = PanelFactoryResetInventory.Groups;
        // A key joins two categories: every single one, every pair and every all-but-one choice meets each key both ways.
        var choices = groups.Select(x => new[] { x.Key })
            .Concat(groups.SelectMany((x, i) => groups.Skip(i + 1).Select(y => new[] { x.Key, y.Key })))
            .Concat(groups.Select(x => groups.Where(y => y != x).Select(y => y.Key).ToArray()))
            .Append(groups.Select(x => x.Key).ToArray());
        foreach (var choice in choices)
        {
            var chosen = PanelFactoryResetInventory.Close(choice)!;
            var plan = PanelFactoryResetService.BuildPlan(tables, tenant, keys, chosen);
            Assert.True(plan.Problem is null, $"{string.Join(',', chosen.Select(x => x.Key))}: {plan.Problem}");
            Assert.Equal(plan.Order.Select(x => x.Group!.Rank).Order(), plan.Order.Select(x => x.Group!.Rank));
            var order = plan.Order.Select(x => x.Name).ToList();
            foreach (var key in keys.Where(x => x.Child != x.Parent && order.Contains(x.Child) && order.Contains(x.Parent)))
                Assert.True(order.IndexOf(key.Child) < order.IndexOf(key.Parent), $"{key.Child} must go before {key.Parent}");
        }
    }

    [Fact]
    public void ACategoryBringsWhatItRequires_AndDetachesWhatStays()
    {
        var (tables, tenant, keys) = Schema();
        Assert.Equal(["INVOICES", "ORDERS"], PanelFactoryResetInventory.Close(["ORDERS"])!.Select(x => x.Key));
        Assert.Equal(["STOCK", "PRODUCTS"], PanelFactoryResetInventory.Close(["PRODUCTS"])!.Select(x => x.Key));
        Assert.Null(PanelFactoryResetInventory.Close(["NOPE"]));
        var brands = PanelFactoryResetService.BuildPlan(tables, tenant, keys, PanelFactoryResetInventory.Close(["BRANDS"])!);
        Assert.Equal(["catalog.brand_mappings", "catalog.brands"], brands.Order.Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.Contains(brands.Detaches, x => x.Sql.Contains("\"BrandId\" = NULL", StringComparison.Ordinal));
        var products = PanelFactoryResetService.BuildPlan(tables, tenant, keys, PanelFactoryResetInventory.Close(["PRODUCTS"])!);
        Assert.Contains(products.Detaches, x => x.Sql.Contains("sales.order_lines", StringComparison.Ordinal));
        Assert.Contains(products.Detaches, x => x.Sql.Contains("sales.return_stock_dispositions", StringComparison.Ordinal));
        Assert.Empty(PanelFactoryResetService.BuildPlan(tables, tenant, keys, PanelFactoryResetInventory.Groups).Detaches);
        Assert.Contains("catalog.categories", products.SelfReferencing.Concat(PanelFactoryResetService.BuildPlan(tables, tenant, keys, PanelFactoryResetInventory.Groups).SelfReferencing));
    }

    // KATALOG-14 D5 step C (review of release 2a): this code on a database a later release migrated (the deploy overlap, a
    // code-only rollback 2b -> 2a) knows the table that release adds: the reset plans and empties it with Ürünler, and a
    // database without it plans as before.
    [Fact]
    public void ATableALaterReleaseCreates_IsResetWithItsCategory_WhetherOrNotItExistsYet()
    {
        var (tables, tenant, keys) = Schema();
        var all = PanelFactoryResetInventory.Groups;
        foreach (var later in PanelFactoryResetInventory.CreatedByALaterRelease)
        {
            var withIt = PanelFactoryResetService.BuildPlan([.. tables, later], tenant.Append(later).ToHashSet(StringComparer.Ordinal), keys, all);
            Assert.Null(withIt.Problem);
            Assert.Contains(withIt.Order, x => x.Name == later && x.Group == PanelFactoryResetInventory.Find("catalog.products")!.Group);
            var without = PanelFactoryResetService.BuildPlan(tables, tenant, keys, all);
            Assert.Null(without.Problem);
            Assert.DoesNotContain(without.Order, x => x.Name == later);
        }
        Assert.Contains("catalog.product_field_copies_archive", PanelFactoryResetInventory.CreatedByALaterRelease);
    }

    // The next release drops the nine empty tables no code uses (UnusedTablesTests). While it migrates, and after a code-only rollback
    // to this release, this code runs without them: the reset plans with the rest and Ayarlar › Veri counts none of them.
    [Fact]
    public void ATableTheNextReleaseDrops_StopsNeitherAResetNorTheCounts_OnceItIsGone()
    {
        var (tables, tenant, keys) = Schema();
        var dropped = PanelFactoryResetInventory.DroppedByTheNextRelease;
        Assert.Equal(9, dropped.Length);
        Assert.Empty(dropped.Except(tables));
        Assert.DoesNotContain(keys, x => dropped.Contains(x.Parent) && !dropped.Contains(x.Child));
        Assert.DoesNotContain(PanelFactoryResetService.CountedTables(), x => dropped.Contains(x.Name));
        var with = PanelFactoryResetService.BuildPlan(tables, tenant, keys, PanelFactoryResetInventory.Groups);
        var without = PanelFactoryResetService.BuildPlan([.. tables.Except(dropped)], tenant, [.. keys.Where(x => !dropped.Contains(x.Child))], PanelFactoryResetInventory.Groups);
        Assert.Null(without.Problem);
        Assert.Equal(with.Order.Where(x => !dropped.Contains(x.Name)), without.Order);
    }

    [Fact]
    public void ThePlan_StopsOnAnUnknownTable_AndOnAKeptTablePointingAtADeletedOne()
    {
        var (tables, tenant, keys) = Schema();
        var all = PanelFactoryResetInventory.Groups;
        Assert.Contains("ops.new_log", PanelFactoryResetService.BuildPlan([.. tables, "ops.new_log"], tenant, keys, all).Problem);
        Assert.Contains("iam.tenant_settings → sales.orders", PanelFactoryResetService.BuildPlan(tables, tenant, [.. keys, new("iam.tenant_settings", "sales.orders", false)], all).Problem);
        Assert.Contains("sales.orders", PanelFactoryResetService.BuildPlan(tables, tenant.Where(x => x != "sales.orders").ToHashSet(), keys, all).Problem);
        // A key between categories with no way to detach it asks for the other category.
        Assert.Contains("Müşteri Soruları", PanelFactoryResetService.BuildPlan(tables, tenant, [.. keys, new("sales.marketplace_questions", "catalog.brands", false)], PanelFactoryResetInventory.Close(["BRANDS"])!).Problem);
    }

    [Fact]
    public void EveryStoredFileReference_IsKnown()
    {
        var model = Model();
        var references = model.GetEntityTypes().Where(x => TableOf(x) is not null)
            .SelectMany(x => x.GetProperties().Where(p => p.Name.EndsWith("AssetId", StringComparison.Ordinal)).Select(p => (TableOf(x)!, p.GetColumnName())))
            .Distinct().Order().ToList();
        Assert.Equal(references, PanelFactoryResetService.FileReferences.Select(x => (x.Table, x.Column)).Order().ToList());
    }

    [Fact]
    public void TheConnectionsAndTheirCredentialsStay_TheirDataAndCursorsGo()
    {
        foreach (var kept in new[] { "integration.platform_connections", "integration.platform_credentials", "integration.connection_sync_policies", "iam.users", "iam.tenants", "iam.tenant_memberships" })
            Assert.NotEqual(PanelResetAction.Delete, PanelFactoryResetInventory.Find(kept)!.Action);
        foreach (var removed in new[] { "integration.sync_cursors", "integration.jobs", "ops.ai_usage_logs", "ops.api_idempotency_records", "ops.operational_issues", "catalog.product_change_entries", "integration.price_stock_send_log", "sales.orders", "catalog.products", "integration.reference_items", "dashboard.revenue_daily" })
            Assert.Equal(PanelResetAction.Delete, PanelFactoryResetInventory.Find(removed)!.Action);
        Assert.Equal(PanelFactoryResetInventory.Groups.Count + 3, PanelFactoryResetInventory.Steps.Count);
        Assert.Equal("Tamamlandı", PanelFactoryResetInventory.Steps[^1]);
    }

    // Ürün etiketleri: a reset keeps the tag names and removes their links with the products; the screen's Kalanlar says so.
    [Fact]
    public void TheTagNamesStay_TheirLinksGoWithTheProducts_AndThePanelSaysSo()
    {
        Assert.Equal(PanelResetAction.Keep, PanelFactoryResetInventory.Find("catalog.product_tags")!.Action);
        Assert.Equal(PanelResetAction.Delete, PanelFactoryResetInventory.Find("catalog.product_model_tags")!.Action);
        Assert.Equal(
            ["Hesap, kullanıcılar ve bu oturum", "Entegrasyon bağlantıları ve giriş bilgileri", "Sistem ayarları", "Ürün etiketlerinin adları (ürünlerdeki atamaları silinir)", "Denetim kaydı (kim, ne zaman, ne yaptı)"],
            PanelFactoryResetInventory.KeptForPanel);
    }

    // SEC-002 (audit 6 Dec 2026): the audit log is never emptied by a reset, the full one included; Loglar is the owner's,
    // and so is every choice holding it (Paneli Tamamen Sıfırla holds every category).
    [Fact]
    public void TheAuditLogStays_AndLoglarIsTheOwnersAlone()
    {
        Assert.Equal(PanelResetAction.Keep, PanelFactoryResetInventory.Find("ops.audit_logs")!.Action);
        Assert.Contains(PanelFactoryResetInventory.KeptForPanel, x => x.StartsWith("Denetim kaydı", StringComparison.Ordinal));
        Assert.DoesNotContain("denetim logu", PanelFactoryResetInventory.Logs.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([PanelFactoryResetInventory.Logs], PanelFactoryResetInventory.OwnerOnlyGroups);
        Assert.True(PanelFactoryResetInventory.NeedsOwner(PanelFactoryResetInventory.Groups));
        Assert.True(PanelFactoryResetInventory.NeedsOwner(PanelFactoryResetInventory.Close(["LOGS"])!));
        Assert.True(PanelFactoryResetInventory.NeedsOwner(PanelFactoryResetInventory.Close(["ORDERS", "LOGS"])!));
        foreach (var group in PanelFactoryResetInventory.Groups.Where(x => x != PanelFactoryResetInventory.Logs))
            Assert.False(PanelFactoryResetInventory.NeedsOwner(PanelFactoryResetInventory.Close([group.Key])!), group.Key);
        // The owner's working settings (stock, cargo, sync rules) are never listed in a category (owner, 12 Nov 2026).
        foreach (var setting in new[] { "inventory.connection_inventory_policies", "sales.cargo_provider_mappings", "integration.connection_sync_policies", "integration.full_stock_reconcile_schedules", "inventory.connection_location_mappings" })
            Assert.Equal(PanelResetAction.Keep, PanelFactoryResetInventory.Find(setting)!.Action);
    }

    [Fact]
    public void TheResetRow_NamesEachCategorysCount_WithinTheColumn()
    {
        Assert.Equal("LOGS,ORDERS;removed=7;by=ORDERS:5,LOGS:2", PanelFactoryResetService.DoneReason(["ORDERS", "LOGS"], 7, [("ORDERS", 5), ("LOGS", 2)]));
        var every = PanelFactoryResetInventory.Groups.Select(x => (x.Key, 999_999_999L)).ToList();
        Assert.True(PanelFactoryResetService.DoneReason(every.Select(x => x.Key), long.MaxValue, every).Length <= 512);
    }

    [Theory]
    [InlineData("PANELİ SIFIRLA", true)]
    [InlineData("  paneli   sıfırla ", true)]
    [InlineData("Paneli Sıfırla", true)]
    [InlineData("PANELI SIFIRLA", false)]
    [InlineData("paneli sifirla", false)]
    [InlineData(null, false)]
    public void TheConfirmation_IsComparedInTurkishCapitals(string? typed, bool accepted) =>
        Assert.Equal(accepted, PanelFactoryResetService.NormalizeConfirmation(typed) == PanelFactoryResetService.ConfirmationWord);

    [Fact]
    public void TheCategoryConfirmation_VerileriSil_IsComparedTheSameWay() =>
        Assert.Equal(PanelFactoryResetService.PartialConfirmationWord, PanelFactoryResetService.NormalizeConfirmation(" verileri  sil"));

    // Every category chosen one by one is the full reset (the other sessions end, every stored file goes): it is refused
    // with the partial word and asks for PANELİ SIFIRLA, before anything is read or queued.
    [Fact]
    public async Task EveryCategoryChosen_TakesTheFullResetWord()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=unused").Options);
        var service = new PanelFactoryResetService(db, TimeProvider.System, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<PanelFactoryResetService>.Instance);
        var every = PanelFactoryResetInventory.Groups.Select(x => x.Key).ToList();
        var result = await service.RequestAsync(Guid.CreateVersion7(), Guid.CreateVersion7(), null, new PanelFactoryResetCommand("Verileri sil", every), "corr", CancellationToken.None);
        Assert.False(result.Succeeded);
        Assert.Equal(422, result.Error!.Status);
        Assert.Contains(PanelFactoryResetService.ConfirmationWord, result.Error.Message, StringComparison.Ordinal);
    }
}
