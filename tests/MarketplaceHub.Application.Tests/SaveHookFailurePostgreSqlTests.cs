using System.Data;
using System.Data.Common;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The failure policy (SaveHookPolicies) of the save steps that run once the written rows stand: the refresh of the derived
// model values a serializable save left for later, and the invoice notices of a caller's transaction. Each step fails here
// on a real database: the save or the commit still returns, what was written stands, and the failure leaves its trace.
[Collection("postgres-integration")]
public sealed class SaveHookFailurePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Refuses the statements it is armed for, as a broken step would; every other statement runs.
    private sealed class Refusal(Func<string, bool> matches) : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public int Refused { get; private set; }

        private void Check(DbCommand command)
        {
            if (!Armed || !matches(command.CommandText)) return;
            Refused++;
            throw new InvalidOperationException("refused by the test");
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) { Check(command); return ValueTask.FromResult(result); }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) { Check(command); return ValueTask.FromResult(result); }
    }

    // The refresh of the derived model values locks each model row first (ProductModelValues.RefreshAsync).
    private static bool LocksAModel(string sql) => sql.Contains("FROM catalog.product_models", StringComparison.Ordinal) && sql.Contains("FOR UPDATE", StringComparison.Ordinal);

    private static bool WritesANotice(string sql) => sql.Contains("INSERT INTO ops.panel_notifications", StringComparison.Ordinal);

    private AppDbContext ContextWith(IInterceptor interceptor, InvoiceProblemNoticeFailureLogTests.CapturedLogs? logs = null)
    {
        using var plain = fixture.CreateContext();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(plain.Database.GetConnectionString()).AddInterceptors(interceptor);
        return new AppDbContext((logs is null ? options : options.UseLoggerFactory(logs.Factory)).Options);
    }

    private static Tenant NewTenant()
    {
        var now = DateTimeOffset.UtcNow;
        return new() { Id = Guid.CreateVersion7(), Code = $"hook-fail-{Guid.NewGuid():N}", DisplayName = "hooks", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
    }

    // A colour card of the one model "HF100".
    private static Product AddCard(AppDbContext db, Guid tenantId, Guid brandId, string colour)
    {
        var now = DateTimeOffset.UtcNow;
        var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, BrandId = brandId, Title = $"Model Kartı {colour}", Description = "Model açıklaması", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
        db.Products.Add(card);
        var code = $"HF100-{colour}-{Guid.NewGuid():N}"[..30].ToUpperInvariant();
        db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = card.Id, Sku = code, SkuNormalized = code, Barcode = code, BarcodeNormalized = code, ModelCode = "HF100", OptionSignature = $"Renk={colour}|Beden=M", CreatedAt = now, UpdatedAt = now, Version = 1 });
        return card;
    }

    private static async Task<(Tenant Tenant, Guid BrandId, Product Card)> SeedModelAsync(AppDbContext db)
    {
        var tenant = NewTenant();
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = tenant.CreatedAt, UpdatedAt = tenant.CreatedAt, Version = 1 };
        db.Tenants.Add(tenant);
        db.Brands.Add(brand);
        await db.SaveChangesAsync();
        var card = AddCard(db, tenant.Id, brand.Id, "Siyah");
        await db.SaveChangesAsync();
        return (tenant, brand.Id, card);
    }

    private async Task<List<OperationalIssue>> LinkFailuresAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenantId && x.Code == ProductModelLinks.LinkFailedCode).ToListAsync();
    }

    private async Task<bool> StandsAsync(Guid cardId)
    {
        await using var db = fixture.CreateContext();
        return await db.Products.AsNoTracking().AnyAsync(x => x.Id == cardId);
    }

    // CommitDeferredModelValuesRefresh: the commit has gone through when the refresh fails, so the caller sees no error and
    // the owner sees the issue.
    [PostgreSqlFact]
    public async Task ARefreshThatFailsAfterTheCallersCommit_LeavesTheCommitStanding_AndRecordsOneIssue()
    {
        var refusal = new Refusal(LocksAModel);
        await using var db = ContextWith(refusal);
        var (tenant, brandId, _) = await SeedModelAsync(db);

        Product added;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable))
        {
            added = AddCard(db, tenant.Id, brandId, "Mavi");
            await db.SaveChangesAsync();
            refusal.Armed = true;
            db.SaveHookTrace = [];
            await transaction.CommitAsync();
        }

        Assert.Equal(["CommitDeferredModelValuesRefresh", "CommitInvoiceProblemFlush"], db.SaveHookTrace);
        Assert.Equal(1, refusal.Refused);
        Assert.True(await StandsAsync(added.Id));
        var issue = Assert.Single(await LinkFailuresAsync(tenant.Id));
        Assert.Equal((IssueStatus.Open, 1), (issue.Status, issue.OccurrenceCount));
        Assert.Contains("refused by the test", issue.Summary, StringComparison.Ordinal);
    }

    // DeferredModelValuesRefresh: a transaction rolled back leaves its models for the next save of the context; that save has
    // nothing to do with the models, and a refresh that fails there neither fails it nor goes unseen.
    [PostgreSqlFact]
    public async Task ARefreshThatFailsAfterALaterSave_LeavesThatSaveStanding_AndRecordsOneIssue()
    {
        var refusal = new Refusal(LocksAModel);
        await using var db = ContextWith(refusal);
        var (tenant, brandId, _) = await SeedModelAsync(db);
        Product undone;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable))
        {
            undone = AddCard(db, tenant.Id, brandId, "Mavi");
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        Assert.Empty(await LinkFailuresAsync(tenant.Id));

        refusal.Armed = true;
        (await db.Tenants.SingleAsync(x => x.Id == tenant.Id)).DisplayName = "hooks renamed";
        await db.SaveChangesAsync();

        Assert.Equal(1, refusal.Refused);
        Assert.False(await StandsAsync(undone.Id));
        await using (var check = fixture.CreateContext())
            Assert.Equal("hooks renamed", (await check.Tenants.AsNoTracking().SingleAsync(x => x.Id == tenant.Id)).DisplayName);
        var issue = Assert.Single(await LinkFailuresAsync(tenant.Id));
        Assert.Equal((IssueStatus.Open, 1), (issue.Status, issue.OccurrenceCount));

        // The models were taken off the waiting list with the failure: the next save does not try them again.
        (await db.Tenants.SingleAsync(x => x.Id == tenant.Id)).DisplayName = "hooks renamed again";
        await db.SaveChangesAsync();
        Assert.Equal(1, refusal.Refused);
    }

    // CommitInvoiceProblemFlush: the notice of a save made inside the caller's transaction is written after the commit; one
    // that cannot be written fails neither the commit nor the invoice, and is logged.
    [PostgreSqlFact]
    public async Task ANoticeThatCannotBeWrittenAfterTheCallersCommit_LeavesTheInvoiceStanding_AndIsLogged()
    {
        var run = new GoldenRun(fixture, "TRENDYOL");
        var invoiceId = Guid.CreateVersion7();
        await run.SeedAsync(db => SeedInvoice(db, run, invoiceId));
        var refusal = new Refusal(WritesANotice) { Armed = true };
        var logs = new InvoiceProblemNoticeFailureLogTests.CapturedLogs();
        InvoiceProblemNotices.ResetFailureLogs();
        await using (var db = ContextWith(refusal, logs))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var invoice = await db.Invoices.SingleAsync(x => x.Id == invoiceId);
            invoice.Status = InvoiceStatus.MarketplaceFailed;
            invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED";
            invoice.Version++;
            await db.SaveChangesAsync();
            Assert.Equal(0, refusal.Refused);
            await transaction.CommitAsync();
        }

        Assert.Equal(1, refusal.Refused);
        await using var check = fixture.CreateContext();
        Assert.Equal(InvoiceStatus.MarketplaceFailed, (await check.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId)).Status);
        Assert.False(await check.PanelNotifications.AsNoTracking().AnyAsync(x => x.TenantId == run.Tenant.Id));
        var warning = Assert.Single(logs.Warnings);
        Assert.Contains($"step {InvoiceProblemNotices.WriteStep} failed", warning.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(warning.Exception);
    }

    // A delivered order's issued sale invoice.
    private static void SeedInvoice(AppDbContext db, GoldenRun run, Guid invoiceId)
    {
        var at = JobGolden.Start;
        var provider = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = run.Tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL_EFATURAM", Environment = "PRODUCTION", DisplayName = "E-Faturam", ExternalStoreId = $"efaturam-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "1.0.0", SettingsJson = "{}" };
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = run.Tenant.Id, Title = "profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = at, UpdatedAt = at };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = run.Tenant.Id, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = at, UpdatedAt = at };
        var order = GoldenSeeds.NewOrder(run, "HOOK-1", at.AddDays(-3));
        var package = GoldenSeeds.NewPackage(run, order, "HOOK-PKG", at.AddDays(-1));
        db.PlatformConnections.Add(provider);
        db.LegalEntityProfiles.Add(profile);
        db.InvoicePolicies.Add(policy);
        db.Orders.Add(order);
        db.ShipmentPackages.Add(package);
        db.Invoices.Add(new Invoice
        {
            Id = invoiceId,
            TenantId = run.Tenant.Id,
            OrderId = order.Id,
            PackageId = package.Id,
            OrderFiscalGuarded = true,
            ProviderConnectionId = provider.Id,
            LegalEntityProfileId = profile.Id,
            InvoicePolicyId = policy.Id,
            InvoiceType = "EARSIVFATURA",
            SequencePurpose = "SALE",
            Status = InvoiceStatus.Accepted,
            Currency = "TRY",
            TaxExclusiveTotal = 100m,
            TaxTotal = 20m,
            PayableTotal = 120m,
            Note = InvoiceAmounts.TurkishInvoiceNote(120m),
            IdempotencyKey = $"hook:{invoiceId:N}",
            ExternalReference = $"remote-{invoiceId:N}",
            InvoiceNumber = $"GIB2026{Random.Shared.Next(100000000, 999999999)}",
            IssuedAt = at.AddDays(-1),
            CreatedAt = at.AddDays(-1),
            UpdatedAt = at.AddDays(-1),
            Version = 1
        });
    }
}
