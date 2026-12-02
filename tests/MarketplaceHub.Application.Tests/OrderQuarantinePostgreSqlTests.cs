using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Sipariş karantinası (3 Dec 2026), against PostgreSQL: on every marketplace an order the intake refuses gets one row the
// owner sees, its bell notice is raised once, "Yeniden Oku" reads it by its number and the import resolves the row; the row
// and its notice hold no customer data.
[Collection("postgres-integration")]
public sealed class OrderQuarantinePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Made-up customer values of the refused record: none of them may reach the row, its notice or the issues.
    private const string CustomerName = "Quarantine Testkişi";
    private const string CustomerPhone = "05009998877";
    private const string CustomerStreet = "Deneme Sokak 42";

    public static TheoryData<string> Platforms => ["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"];

    [PostgreSqlTheory]
    [MemberData(nameof(Platforms))]
    public async Task ARefusedOrderIsQuarantinedOnceAndTheOwnersRereadImportsAndResolvesIt(string platform)
    {
        var (tenant, connection) = await SeedAsync(platform);
        var number = $"QRN-{platform}-{Guid.NewGuid():N}"[..40];
        var port = new AnswerPort(_ => Broken(number));

        // Read twice while the marketplace record has neither lines nor packages: refused, one row, one bell notice.
        for (var read = 0; read < 2; read++)
        {
            await using var db = fixture.CreateContext();
            await Processor(db, port).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ForPlatform(platform, MarketplaceJobTypes.OrderSync),
                JsonSerializer.Serialize(new { connectionId = connection.Id, externalOrderId = number }), $"quarantine-{platform}-{read}", CancellationToken.None);
        }
        OrderQuarantineEntry entry;
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.Orders.AnyAsync(x => x.TenantId == tenant.Id));
            entry = await db.OrderQuarantine.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal((connection.Id, platform, number, "ORDER_CONTRACT_INVALID", OrderQuarantinePolicy.Waiting), (entry.ConnectionId, entry.PlatformCode, entry.ExternalOrderId, entry.ReasonCode, entry.Status));
            var notice = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ClientKey.StartsWith(OrderQuarantinePolicy.KeyPrefix));
            Assert.Equal(OrderQuarantinePolicy.NoticeKey(entry.Id), notice.ClientKey);
            Assert.Contains(number, notice.Message, StringComparison.Ordinal);
            var list = await OrderQuarantineActions.ListAsync(db, tenant.Id, DateTimeOffset.UtcNow, includeResolved: false, CancellationToken.None);
            Assert.Equal((1, 1), (list.OpenCount, list.UnseenCount));
            Assert.Equal(OrderQuarantinePolicy.Reason("ORDER_CONTRACT_INVALID"), Assert.Single(list.Items).Reason);
            await AssertNoCustomerDataAsync(db, tenant.Id);
        }

        // The marketplace has completed the record: "Yeniden Oku" reads it by its number and the import resolves the row.
        port.Answer = _ => Complete(number);
        await using (var db = fixture.CreateContext())
        {
            var result = await OrderQuarantineActions.RereadAsync(db, Processor(db, port), tenant.Id, Guid.CreateVersion7(), entry.Id, DateTimeOffset.UtcNow, $"quarantine-{platform}-reread", CancellationToken.None);
            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.Equal(OrderQuarantinePolicy.Resolved, result.Value!.Outcome);
            Assert.Equal(OrderQuarantinePolicy.Resolved, result.Value.Entry.Status);
            Assert.NotNull(result.Value.Entry.OrderId);
        }
        await using var verification = fixture.CreateContext();
        Assert.True(await verification.Orders.AnyAsync(x => x.TenantId == tenant.Id && x.ExternalOrderId == number));
        var resolved = await verification.OrderQuarantine.AsNoTracking().SingleAsync(x => x.Id == entry.Id);
        Assert.Equal(OrderQuarantinePolicy.Resolved, resolved.Status);
        Assert.NotNull(resolved.ResolvedAt);
        Assert.Equal((0, 0), ((await OrderQuarantineActions.CountAsync(verification, tenant.Id, CancellationToken.None)).OpenCount, (await OrderQuarantineActions.CountAsync(verification, tenant.Id, CancellationToken.None)).UnseenCount));
        Assert.Equal(1, await verification.PanelNotifications.CountAsync(x => x.TenantId == tenant.Id && x.ClientKey.StartsWith(OrderQuarantinePolicy.KeyPrefix)));
    }

    // An order a mapper refused in a window read (AdapterPageIssue naming its number) is quarantined; the owner's "Görüldü"
    // takes it off the problem count; "Yeniden Oku" that cannot read now leaves it for the next order read, which reads it
    // first and resolves it.
    [PostgreSqlFact]
    public async Task AMapperRefusalIsQuarantinedSeenAndReadFirstByTheNextOrderRead()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        var number = $"PTT-QRN{Guid.NewGuid():N}"[..20];
        var page = new AdapterPageResult<RemoteOrder>([], null, false, Issues: [new AdapterPageIssue("ORDER_PACKAGE_INVALID", number, $"Sipariş {number} içeri alınmadı.", number)]);
        var port = new AnswerPort(_ => Broken(number), () => page);
        await using (var db = fixture.CreateContext())
        {
            var result = await Processor(db, port).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderSync,
                JsonSerializer.Serialize(new { connectionId = connection.Id }), "quarantine-mapper", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        Guid id;
        await using (var db = fixture.CreateContext())
        {
            var entry = await db.OrderQuarantine.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            (id, var code) = (entry.Id, entry.ReasonCode);
            Assert.Equal("ORDER_PACKAGE_INVALID", code);
            var seen = await OrderQuarantineActions.MarkSeenAsync(db, tenant.Id, Guid.CreateVersion7(), new OrderQuarantineSeenCommand([id]), DateTimeOffset.UtcNow, "quarantine-seen", CancellationToken.None);
            Assert.Equal(1, seen.Value!.Marked);
            var count = await OrderQuarantineActions.CountAsync(db, tenant.Id, CancellationToken.None);
            Assert.Equal((1, 0), (count.OpenCount, count.UnseenCount));
            Assert.NotNull((await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ClientKey == OrderQuarantinePolicy.NoticeKey(id))).ReadAt);
        }
        // The owner asks for a read while the store's order read is busy: the row waits as REREAD_REQUESTED.
        await using (var db = fixture.CreateContext())
        {
            var busy = new BusyProcessor();
            var result = await OrderQuarantineActions.RereadAsync(db, busy, tenant.Id, Guid.CreateVersion7(), id, DateTimeOffset.UtcNow, "quarantine-busy", CancellationToken.None);
            Assert.Equal(OrderQuarantinePolicy.RereadRequested, result.Value!.Outcome);
            Assert.Equal(OrderQuarantinePolicy.RereadRequested, (await db.OrderQuarantine.AsNoTracking().SingleAsync(x => x.Id == id)).Status);
        }
        // The next order read reads it first by its number (not waiting for the re-read list's 30 minutes) and imports it.
        port.Answer = _ => Complete(number);
        page = new AdapterPageResult<RemoteOrder>([], null, false);
        await using (var db = fixture.CreateContext())
        {
            var result = await Processor(db, port).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderSync,
                JsonSerializer.Serialize(new { connectionId = connection.Id }), "quarantine-next-read", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        Assert.Contains(number, port.Read);
        await using var verification = fixture.CreateContext();
        Assert.True(await verification.Orders.AnyAsync(x => x.TenantId == tenant.Id && x.ExternalOrderId == number));
        Assert.Equal(OrderQuarantinePolicy.Resolved, (await verification.OrderQuarantine.AsNoTracking().SingleAsync(x => x.Id == id)).Status);
    }

    // A row whose order another path stored counts as resolved at once, and the next order read writes it so.
    [PostgreSqlFact]
    public async Task ARowWhoseOrderIsStoredByAnotherPathIsResolved()
    {
        var (tenant, connection) = await SeedAsync("N11");
        var number = $"N11-QRN-{Guid.NewGuid():N}"[..24];
        await using (var db = fixture.CreateContext())
        {
            await OrderQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", number, "ORDER_PACKAGE_INVALID", CancellationToken.None);
            Assert.Equal(1, (await OrderQuarantineActions.CountAsync(db, tenant.Id, CancellationToken.None)).UnseenCount);
            db.Orders.Add(new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = number, OrderNumber = number, Currency = "TRY", OrderedAt = fixture.Now, LastRemoteModifiedAt = fixture.Now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
            await db.SaveChangesAsync();
            Assert.Equal(0, (await OrderQuarantineActions.CountAsync(db, tenant.Id, CancellationToken.None)).OpenCount);
            Assert.Equal(OrderQuarantinePolicy.Resolved, Assert.Single((await OrderQuarantineActions.ListAsync(db, tenant.Id, DateTimeOffset.UtcNow, true, CancellationToken.None)).Items).Status);
            Assert.Equal(1, await OrderQuarantine.ResolveStoredAsync(db, tenant.Id, connection.Id, CancellationToken.None));
        }
    }

    private async Task AssertNoCustomerDataAsync(AppDbContext db, Guid tenantId)
    {
        var texts = new List<string?>();
        texts.AddRange(await db.OrderQuarantine.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.ExternalOrderId + "|" + x.ReasonCode + "|" + x.PlatformCode).ToListAsync());
        texts.AddRange(await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Title + "|" + x.Message + "|" + x.Payload + "|" + x.StoreName).ToListAsync());
        texts.AddRange(await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.DedupeKey + "|" + x.Summary).ToListAsync());
        var list = await OrderQuarantineActions.ListAsync(db, tenantId, DateTimeOffset.UtcNow, true, CancellationToken.None);
        texts.Add(JsonSerializer.Serialize(list));
        Assert.NotEmpty(texts);
        foreach (var text in texts)
            foreach (var secret in new[] { CustomerName, CustomerPhone, CustomerStreet })
                Assert.DoesNotContain(secret, text ?? "", StringComparison.OrdinalIgnoreCase);
    }

    private static string Customer => JsonSerializer.Serialize(new { name = CustomerName, phone = CustomerPhone, address = CustomerStreet });

    // Neither lines nor packages: refused by every marketplace's intake (ORDER_CONTRACT_INVALID).
    private RemoteOrder Broken(string number) =>
        new(number, number, fixture.Now.AddHours(-2), fixture.Now.AddHours(-1), "TRY", 100, 0, 100, Customer, Customer, Customer, [], [], "{}");

    private RemoteOrder Complete(string number) =>
        new(number, number, fixture.Now.AddHours(-2), fixture.Now.AddMinutes(-5), "TRY", 100, 0, 100, Customer, Customer, Customer,
            [new RemoteOrderLine($"{number}-L1", "QRN-SKU", "8690000000001", "Ürün", 1, 100, 20, "Created")],
            [new RemotePackage($"{number}-P1", null, "Created", fixture.Now.AddMinutes(-5), null, null, [new RemotePackageAllocation($"{number}-L1", 1, 0, 0, 0, 0)], 100, 0, 100)],
            "{}");

    private MarketplaceJobProcessor Processor(AppDbContext db, IOrderPort orders) =>
        new(db, null!, null!, null!, null!, orders, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);

    private async Task<(Tenant Tenant, PlatformConnection Connection)> SeedAsync(string platformCode)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"quarantine-{Guid.NewGuid():N}", DisplayName = "quarantine", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platformCode, Environment = "PRODUCTION", DisplayName = $"{platformCode} Mağaza", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return (tenant, connection);
    }

    private sealed class BusyProcessor : IMarketplaceJobProcessor
    {
        public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null) =>
            Task.FromResult(JobExecutionResult.Deferred("CONNECTION_OPERATION_BUSY", "Test: meşgul."));
    }

    // Answers an order read by number with the order the test gives (and records it); a window read with the page given.
    private sealed class AnswerPort(Func<string, RemoteOrder> answer, Func<AdapterPageResult<RemoteOrder>>? windowPage = null) : IOrderPort
    {
        public Func<string, RemoteOrder> Answer { get; set; } = answer;
        public List<string> Read { get; } = [];

        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Success(windowPage?.Invoke() ?? new AdapterPageResult<RemoteOrder>([], null, false), null));
        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken)
        {
            Read.Add(externalOrderId);
            return Task.FromResult(AdapterResult<RemoteOrder>.Success(Answer(externalOrderId), null));
        }
        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
