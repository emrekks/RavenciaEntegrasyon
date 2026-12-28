using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static MarketplaceHub.Infrastructure.Persistence.TenantIsolationChecks;

namespace MarketplaceHub.Application.Tests;

// ARC-011 F5: the tenant write guard and the scope requirement (TenantIsolationChecks) against PostgreSQL. Counting only, a save and a
// query do exactly what they did and the path is named; enforced, the save or the query is refused before it reaches the database.
[Collection("postgres-integration")]
public sealed class TenantIsolationChecksPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Self = nameof(TenantIsolationChecksPostgreSqlTests);

    private static AppDbContext Context(TenantIsolationChecks checks, Guid? tenant)
    {
        var scope = new TenantQueryScope(enforced: true, checks: checks);
        if (tenant is { } id) scope.Use(id);
        return TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options, TimeProvider.System, scope);
    }

    private static Tenant NewTenant() => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"checks-{Guid.NewGuid():N}",
        DisplayName = "checks",
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Version = 1
    };

    private static OperationalIssue Issue(Guid? tenant) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        DedupeKey = $"checks-{Guid.NewGuid():N}",
        Code = "TENANT_CHECKS_TEST",
        Summary = "x",
        Status = IssueStatus.Open,
        FirstSeenAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow,
        OccurrenceCount = 1
    };

    private async Task<(Guid A, Guid B)> TwoTenantsAsync()
    {
        var (a, b) = (NewTenant(), NewTenant());
        await using var db = fixture.CreateContext();
        db.Tenants.AddRange(a, b);
        await db.SaveChangesAsync();
        return (a.Id, b.Id);
    }

    [PostgreSqlFact]
    public async Task Counting_only_every_save_goes_through_and_the_foreign_and_moved_rows_are_named()
    {
        var (a, b) = await TwoTenantsAsync();
        var checks = new TenantIsolationChecks(enforceWrites: false, enforceScope: false);
        await using var db = Context(checks, a);
        var (own, foreign, installation) = (Issue(a), Issue(b), Issue(null));
        db.OperationalIssues.AddRange(own, installation);
        await db.SaveChangesAsync();
        Assert.Empty(checks.Entries);

        db.OperationalIssues.Add(foreign);
        await db.SaveChangesAsync();
        own.TenantId = b;
        await db.SaveChangesAsync();

        var path = $"OperationalIssue@{Self}.{nameof(Counting_only_every_save_goes_through_and_the_foreign_and_moved_rows_are_named)}";
        Assert.Equal([new Entry(Finding.ForeignRow, path, 1), new Entry(Finding.MovedRow, path, 1)], checks.Entries.OrderBy(x => x.Finding));
        Assert.Equal(4, checks.RowsChecked);
        await using var read = fixture.CreateContext();
        Assert.Equal(2, await read.OperationalIssues.CountAsync(x => x.TenantId == b && (x.Id == own.Id || x.Id == foreign.Id)));
    }

    [PostgreSqlFact]
    public async Task Enforced_a_save_of_another_tenants_row_or_a_moved_row_is_refused_before_anything_is_written()
    {
        var (a, b) = await TwoTenantsAsync();
        var checks = new TenantIsolationChecks(enforceWrites: true, enforceScope: false);
        var own = Issue(a);
        await using (var db = Context(checks, a))
        {
            db.OperationalIssues.Add(own);
            await db.SaveChangesAsync();
            var foreign = Issue(b);
            db.OperationalIssues.AddRange(Issue(a), foreign);
            var refused = await Assert.ThrowsAsync<TenantWriteRefusedException>(() => db.SaveChangesAsync());
            Assert.StartsWith("TENANT_WRITE_REFUSED", refused.Message);
        }
        await using (var db = Context(checks, a))
        {
            (await db.OperationalIssues.SingleAsync(x => x.Id == own.Id)).TenantId = b;
            await Assert.ThrowsAsync<TenantWriteRefusedException>(() => db.SaveChangesAsync());
        }
        // A scope that serves every tenant writes any tenant's row, but moves none.
        await using (var db = Context(checks, null))
        {
            db.OperationalIssues.Add(Issue(b));
            await db.SaveChangesAsync();
            (await db.OperationalIssues.SingleAsync(x => x.Id == own.Id)).TenantId = b;
            await Assert.ThrowsAsync<TenantWriteRefusedException>(() => db.SaveChangesAsync());
        }
        await using var read = fixture.CreateContext();
        Assert.Equal((1, 1), (await read.OperationalIssues.CountAsync(x => x.TenantId == a), await read.OperationalIssues.CountAsync(x => x.TenantId == b)));
    }

    [PostgreSqlFact]
    public async Task Counting_only_a_query_without_a_tenant_runs_and_is_named_each_time_it_runs()
    {
        var (a, _) = await TwoTenantsAsync();
        var checks = new TenantIsolationChecks(enforceWrites: false, enforceScope: false);
        await using (var scoped = Context(checks, a)) await scoped.Products.CountAsync();
        Assert.Empty(checks.Entries);
        Assert.True(checks.ScopedReads >= 1);

        await using var db = Context(checks, null);
        // The same shape three times: compiled once, counted three times.
        await db.Products.Where(x => x.Id == a).ToListAsync();
        var once = Assert.Single(checks.Entries).Count;
        for (var i = 0; i < 2; i++) await db.Products.Where(x => x.Id == a).ToListAsync();
        await db.Products.Where(x => x.Id == a).ExecuteUpdateAsync(x => x.SetProperty(p => p.Title, "none"));
        // Not tenant rows, and a registered read of every tenant: neither is an unscoped query.
        await db.Tenants.CountAsync(x => x.Id == a);
        await db.IntegrationJobs.AcrossTenants("IntegrationJob@JobLeaseService.TryLeaseAsync").AnyAsync(x => x.TenantId == a);

        Assert.Equal([new Entry(Finding.UnscopedQuery, $"{Self}.{nameof(Counting_only_a_query_without_a_tenant_runs_and_is_named_each_time_it_runs)}", 4 * once)], checks.Entries);
        Assert.Equal(0, checks.Failures);
    }

    [PostgreSqlFact]
    public async Task Enforced_a_query_without_a_tenant_or_a_registered_path_is_refused()
    {
        var (a, _) = await TwoTenantsAsync();
        var checks = new TenantIsolationChecks(enforceWrites: false, enforceScope: true);
        await using var db = Context(checks, null);
        var refused = await Record.ExceptionAsync(() => db.Products.CountAsync());
        Assert.Contains("TENANT_SCOPE_MISSING", (refused?.InnerException ?? refused)?.Message);
        await db.IntegrationJobs.AcrossTenants("IntegrationJob@JobLeaseService.TryLeaseAsync").AnyAsync(x => x.TenantId == a);
        await using var scoped = Context(checks, a);
        await scoped.Products.CountAsync();
    }

    // The save's own steps (SaveHooks) read rows too: a save outside every scope that holds rows of two tenants (a loop's, a start-up pass's)
    // is not refused by them, and each tenant's rows come out as in a save of its own.
    [PostgreSqlFact]
    public async Task Enforced_the_steps_of_a_save_outside_every_scope_read_each_tenant_in_its_own_part()
    {
        var (a, b) = await TwoTenantsAsync();
        var (claims, links, stamp) = (new List<ReturnClaim>(), new List<MarketplaceVariantLink>(), DateTimeOffset.UtcNow);
        foreach (var tenant in new[] { a, b })
        {
            await using var seed = fixture.CreateContext();
            var (card, variant) = Card(tenant, "ESKI");
            var store = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "x", ExternalStoreId = $"checks-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
            var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, ExternalOrderId = "CHECKS-1", OrderNumber = "CHECKS-1", Currency = "TRY", GrossAmount = 100m, NetAmount = 100m, OrderedAt = stamp, LastRemoteModifiedAt = stamp, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = stamp, UpdatedAt = stamp, Version = 1 }.Derived();
            var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant, OrderId = order.Id, ExternalLineId = "1", Sku = "1", TitleSnapshot = "x", OrderedQuantity = 1, DeliveredQuantity = 1, ShippedQuantity = 1, UnitPrice = 100m, VatRate = 20m, RawStatus = "Delivered" };
            var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, OrderId = order.Id, ExternalClaimId = "checks", Status = ReturnClaimStatus.ActionRequired, RawStatus = "WaitingInAction", LastRemoteModifiedAt = stamp, CreatedAt = stamp, UpdatedAt = stamp, Version = 1 };
            var link = new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, VariantId = variant.Id, ExternalId = "eski" };
            seed.AddRange(card, variant, store, order, line, claim, link);
            seed.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant, ClaimId = claim.Id, OrderLineId = line.Id, ExternalLineId = "1", Quantity = 1m, RawStatus = "WaitingInAction" });
            seed.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", LastPriceHash = "SENT", LastStockProjectionVersion = 4 });
            await seed.SaveChangesAsync();
            claims.Add(claim);
            links.Add(link);
        }

        var checks = new TenantIsolationChecks(enforceWrites: true, enforceScope: true);
        await using (var db = Context(checks, null))
        {
            db.AttachRange(claims);
            db.AttachRange(links);
            foreach (var claim in claims) claim.Status = ReturnClaimStatus.Approved;
            foreach (var link in links) link.ExternalId = "yeni";
            foreach (var tenant in new[] { a, b })
            {
                var (card, variant) = Card(tenant, "YENI");
                db.AddRange(card, variant);
            }
            await db.SaveChangesAsync();
            Assert.Equal(1, db.ReaddressedOfferMarksFallbacks);
        }
        Assert.Empty(checks.Entries);
        await using var read = fixture.CreateContext();
        foreach (var tenant in new[] { a, b })
        {
            var claim = await read.ReturnClaims.SingleAsync(x => x.TenantId == tenant);
            Assert.Equal(ReturnCardColumns.Values(ReturnClaimStatus.Approved, claim.LastRemoteModifiedAt, ["WaitingInAction"], null), (claim.TabGroup, claim.CardSplit, claim.ApprovedAt));
            Assert.Null((await read.ChannelOffers.SingleAsync(x => x.TenantId == tenant)).LastPriceHash);
            var models = await read.Products.Where(x => x.TenantId == tenant).Select(x => x.FamilyId).ToListAsync();
            Assert.Equal(2, models.OfType<Guid>().Distinct().Count());
        }

        (Product Card, ProductVariant Variant) Card(Guid tenant, string code)
        {
            var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenant, Title = code, Description = "x", Status = ProductStatus.Active, CreatedAt = stamp, UpdatedAt = stamp };
            return (card, new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant, ProductId = card.Id, Sku = code, SkuNormalized = code, Barcode = code, BarcodeNormalized = code, ModelCode = code, OptionSignature = "S", CreatedAt = stamp, UpdatedAt = stamp });
        }
    }

    // Counting only: a check that fails (here its log) is counted, and the query and the save it looked at go on.
    [PostgreSqlFact]
    public async Task Counting_only_a_check_that_fails_stops_neither_the_query_nor_the_save()
    {
        var (a, b) = await TwoTenantsAsync();
        var checks = new TenantIsolationChecks(enforceWrites: false, enforceScope: false, new FailingLogger());
        await using (var db = Context(checks, null)) Assert.Equal(0, await db.Products.CountAsync(x => x.TenantId == a));
        var failed = checks.Failures;
        Assert.True(failed > 0);
        await using (var db = Context(checks, a))
        {
            db.OperationalIssues.Add(Issue(b));
            await db.SaveChangesAsync();
        }
        Assert.True(checks.Failures > failed);
        await using var read = fixture.CreateContext();
        Assert.Equal(1, await read.OperationalIssues.CountAsync(x => x.TenantId == b));
    }

    // A refusal is not taken for a database fault: a handler that goes on from one would hide it.
    [Fact]
    public void A_refusal_is_not_a_database_fault()
    {
        Assert.False(DatabaseFaults.IsStoreFault(new TenantWriteRefusedException("ForeignRow Product", "X.Y")));
        Assert.False(DatabaseFaults.IsStoreFault(new TenantScopeMissingException("X.Y")));
    }

    private sealed class FailingLogger : Microsoft.Extensions.Logging.ILogger<TenantIsolationChecks>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => throw new NotSupportedException("the log is down");
    }

    // Every API test host refuses such a save, so a new endpoint that makes one fails its own test.
    [PostgreSqlFact]
    public void The_api_test_hosts_enforce_the_write_guard()
    {
        using var host = new ApiTestHost(PostgreSqlTenantIsolationFixture.ConnectionString());
        var checks = host.Services.GetRequiredService<TenantIsolationChecks>();
        Assert.Equal((true, false), (checks.EnforcesWrites, checks.EnforcesScope));
        Assert.Same(checks, host.Services.CreateScope().ServiceProvider.GetRequiredService<TenantQueryScope>().Checks);
    }

    [Theory]
    [InlineData("enforce", true)]
    [InlineData(" ENFORCE ", true)]
    [InlineData("shadow", false)]
    [InlineData("true", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_the_word_enforce_refuses(string? value, bool enforces) => Assert.Equal(enforces, Enforces(value));

    [Fact]
    public void A_registered_write_path_says_why()
    {
        Assert.All(RegisteredWritePaths, path =>
        {
            var parts = path.Key.Split('@', '.');
            Assert.NotNull(typeof(AppDbContext).Assembly.GetReferencedAssemblies().Append(typeof(Tenant).Assembly.GetName()).Select(System.Reflection.Assembly.Load).SelectMany(x => x.GetTypes()).FirstOrDefault(x => x.Name == parts[0]));
            var type = Assert.Single(typeof(MarketplaceHub.Api.Security.AuthEndpoints).Assembly.GetTypes(), x => x.Name == parts[1]);
            Assert.Contains(type.GetMethods((System.Reflection.BindingFlags)60), x => x.Name == parts[2]);
            Assert.True(path.Value.Length > 30, path.Key);
        });
        // The report line is written without a finding too.
        _ = new TenantIsolationChecksReport(new TenantIsolationChecks(false, false), NullLogger<TenantIsolationChecksReport>.Instance, TimeProvider.System);
    }
}
