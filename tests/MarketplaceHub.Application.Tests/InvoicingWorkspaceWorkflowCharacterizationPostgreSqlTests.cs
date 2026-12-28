using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Characterization of the owner-approved invoice issue: preview and confirm (InvoiceWorkspaceWorkflow) and the owner's
// statements "Pazaryerinde Gördüm", "Portalda İptal Ettim", "Sağlayıcıda Fatura Yok" (InvoiceOwnerStatements), written
// before they left the InvoicingBillingService facade (B8) and kept unchanged through the move. Each
// test pins one branch as the code and docs/ISLEYIS-KILAVUZU.md §4.4 describe it today; the expected codes and texts are
// read from the code and the guide, not copied from a run. A test tagged Finding pins today's behaviour where it may
// differ from the guide.
[Collection("postgres-integration")]
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Both write switches open: what a live server with invoicing enabled runs with.
    private static readonly Dictionary<string, string?> OpenWrites = new()
    {
        ["FeatureFlags:ExternalWrites"] = "true",
        ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true"
    };

    private const string IndividualCustomer = "{\"customerFirstName\":\"Test\",\"customerLastName\":\"Müşteri\",\"micro\":false}";

    private sealed class World
    {
        public required Tenant Tenant { get; init; }
        public required PlatformConnection Marketplace { get; init; }
        public required PlatformConnection Provider { get; init; }
        public required Order Order { get; init; }
        public required ShipmentPackage Package { get; init; }
        public required LegalEntityProfile Profile { get; init; }
        public required InvoicePolicy Policy { get; init; }
        public List<OrderLine> Lines { get; } = [];
        public PlatformCredential? Credential { get; set; }
        // One protector for every service of the test, so a receiver snapshot one service froze is readable by the next.
        public IDataProtectionProvider Protection { get; } = new EphemeralDataProtectionProvider();
    }

    // An individual Trendyol buyer, one delivered package of 120 TRY (one line, 1 x 120, VAT 20 reported by the
    // marketplace), an active E-Faturam provider with a credential: the case every rule lets through.
    private World NewWorld(string code, string platformCode = "TRENDYOL", decimal gross = 120m)
    {
        var tenant = new Tenant
        {
            Id = Guid.CreateVersion7(),
            Code = $"{code}-{Guid.NewGuid():N}",
            DisplayName = code,
            Status = RecordStatus.Active,
            Timezone = "Europe/Istanbul",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var marketplace = NewConnection(tenant.Id, platformCode, $"{code}-seller");
        var provider = NewConnection(tenant.Id, "TRENDYOL_EFATURAM", $"{code}-efaturam");
        var order = NewOrder(tenant.Id, marketplace.Id, $"{code}-order", gross);
        var world = new World
        {
            Tenant = tenant,
            Marketplace = marketplace,
            Provider = provider,
            Order = order,
            Package = NewPackage(tenant.Id, marketplace.Id, order.Id, $"{code}-package", gross),
            Profile = new LegalEntityProfile
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                Title = $"EFATURAM_PROVIDER:{provider.Id:N}",
                ProtectedTaxId = "protected",
                MaskedTaxId = "E-Faturam",
                AddressSnapshotJson = "{}",
                ContactSnapshotJson = "{}",
                Status = "ACTIVE",
                CreatedAt = fixture.Now,
                UpdatedAt = fixture.Now
            },
            Policy = new InvoicePolicy
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ProviderConnectionId = provider.Id,
                TriggerState = "MANUAL_CONFIRMED",
                PackageScope = "SHIPMENT_PACKAGE",
                DueRule = "IMMEDIATE",
                RoundingRule = "LINE_HALF_AWAY_FROM_ZERO",
                AdjustmentRule = "REJECT_OVER_ONE_KURUS",
                CreatedAt = fixture.Now,
                UpdatedAt = fixture.Now
            }
        };
        world.Lines.Add(NewLine(world, "Karakterizasyon ürünü", 1m, gross));
        world.Credential = new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = provider.Id,
            CredentialType = "EMAIL_PASSWORD",
            ProtectedPayload = "test-only",
            MaskedHint = "f***@example.test",
            CreatedAt = fixture.Now
        };
        return world;
    }

    private static PlatformConnection NewConnection(Guid tenantId, string platformCode, string storeId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} karakterizasyon",
        ExternalStoreId = storeId,
        Status = "ACTIVE",
        ApiVersion = platformCode == "TRENDYOL_EFATURAM" ? "1.0.0" : "V1",
        // The connection's own external write switch is on (a connection without it never writes, ConnectionSettings).
        SettingsJson = WritesOn
    };

    // PanelInvoices: these worlds' Trendyol seller issues in the panel (off by default, TrendyolPanelInvoicesPostgreSqlTests).
    private const string WritesOn = """{"ExternalWritesEnabled":true,"PanelInvoices":true}""";

    private Order NewOrder(Guid tenantId, Guid connectionId, string number, decimal gross) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalOrderId = number,
        OrderNumber = number,
        Currency = "TRY",
        GrossAmount = gross,
        NetAmount = gross,
        OrderedAt = fixture.Now.AddDays(-3),
        LastRemoteModifiedAt = fixture.Now.AddDays(-3),
        CustomerSnapshotJson = IndividualCustomer,
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = "DELIVERED",
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    }.Derived();

    private ShipmentPackage NewPackage(Guid tenantId, Guid connectionId, Guid orderId, string externalId, decimal amount, ShipmentPackageStatus status = ShipmentPackageStatus.Delivered) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        OrderId = orderId,
        ExternalPackageId = externalId,
        GrossAmount = amount,
        NetAmount = amount,
        CargoProviderExternalId = "YKMP",
        Status = status,
        RawStatus = status.ToString(),
        StatusOccurredAt = fixture.Now.AddDays(-1),
        MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced,
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    private static OrderLine NewLine(World world, string title, decimal quantity, decimal unitPrice, Guid? orderId = null) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = world.Tenant.Id,
        OrderId = orderId ?? world.Order.Id,
        ExternalLineId = $"line-{Guid.NewGuid():N}",
        Sku = $"SKU-{Guid.NewGuid():N}"[..12],
        TitleSnapshot = title,
        OrderedQuantity = quantity,
        UnitPrice = unitPrice,
        VatRate = 20m,
        // The marketplace reported the rate (owner rule 7, 5 Nov 2026: a line without a reported rate is unknown).
        SourceSnapshotJson = GrossPrice(unitPrice, ",\"vatRate\":20"),
        RawStatus = "Delivered"
    };

    private static PackageLineAllocation NewAllocation(World world, ShipmentPackage package, OrderLine line, decimal quantity) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = world.Tenant.Id,
        PackageId = package.Id,
        OrderLineId = line.Id,
        AllocatedQuantity = quantity,
        SourceEventId = $"characterization:{package.Id:N}:1"
    };

    // Each issued invoice gets its own number: one issuer's numbers are unique.
    private static long invoiceNumberSeed = 300_000_000;

    private static string NextInvoiceNumber() => $"GIB2026{Interlocked.Increment(ref invoiceNumberSeed):D9}";

    private Invoice NewInvoice(World world, InvoiceStatus status, string? lastErrorCode = null, bool issued = true, string invoiceType = "EARSIVFATURA") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = world.Tenant.Id,
        OrderId = world.Order.Id,
        OrderFiscalGuarded = true,
        ProviderConnectionId = world.Provider.Id,
        LegalEntityProfileId = world.Profile.Id,
        InvoicePolicyId = world.Policy.Id,
        InvoiceType = invoiceType,
        SequencePurpose = "SALE",
        Status = status,
        LastErrorCode = lastErrorCode,
        Currency = "TRY",
        TaxExclusiveTotal = 100m,
        TaxTotal = 20m,
        PayableTotal = 120m,
        Note = InvoiceAmounts.TurkishInvoiceNote(120m),
        IdempotencyKey = $"characterization-invoice:{Guid.NewGuid():N}",
        ExternalReference = issued ? $"remote-{Guid.NewGuid():N}" : null,
        InvoiceNumber = issued ? NextInvoiceNumber() : null,
        IssuedAt = fixture.Now.AddDays(-1),
        CreatedAt = fixture.Now.AddDays(-1),
        UpdatedAt = fixture.Now.AddDays(-1)
    };

    // A job of the invoice in the given state, built as every enqueue builds one (IntegrationJobFactory).
    private IntegrationJob NewJob(World world, string jobType, Guid invoiceId, JobStatus status, string? dedupKey = null)
    {
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(world.Tenant.Id, world.Provider.Id, jobType, $"{{\"invoiceId\":\"{invoiceId}\"}}",
            dedupKey ?? $"{jobType}:{invoiceId}:characterization-{Guid.NewGuid():N}", "characterization", fixture.Now)
        { CreatedAt = fixture.Now });
        job.Status = status;
        return job;
    }

    private InvoicingBillingService Service(AppDbContext db, World world, IInvoiceProviderPort? provider = null, IDictionary<string, string?>? configuration = null, TimeProvider? clock = null) =>
        InvoicingBillingServiceGraph.Create(db, new CursorCodec(world.Protection, clock ?? fixture.TimeProvider), world.Protection, null!,
            new ConfigurationBuilder().AddInMemoryCollection(configuration ?? OpenWrites).Build(), clock ?? fixture.TimeProvider, provider!);

    private async Task SeedAsync(World world, Action<AppDbContext>? extra = null)
    {
        await using var db = fixture.CreateContext();
        db.Tenants.Add(world.Tenant);
        db.PlatformConnections.AddRange(world.Marketplace, world.Provider);
        db.Orders.Add(world.Order);
        db.ShipmentPackages.Add(world.Package);
        db.OrderLines.AddRange(world.Lines);
        db.LegalEntityProfiles.Add(world.Profile);
        db.InvoicePolicies.Add(world.Policy);
        if (world.Credential is not null) db.PlatformCredentials.Add(world.Credential);
        extra?.Invoke(db);
        await db.SaveChangesAsync();
    }

    // Runs the test's body against the seeded world and always removes the tenant.
    private async Task WithWorldAsync(World world, Func<Task> body, Action<AppDbContext>? extra = null)
    {
        await SeedAsync(world, extra);
        try { await body(); }
        finally { await DeleteTenantAsync(world.Tenant.Id); }
    }

    private async Task<ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>> PreviewAsync(World world, IReadOnlyList<InvoiceWorkspacePreviewTarget> targets,
        IInvoiceProviderPort? provider = null, IDictionary<string, string?>? configuration = null, bool internetSales = true, TimeProvider? clock = null)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, world, provider, configuration, clock).PreviewWorkspaceInvoicesAsync(world.Tenant.Id, new InvoiceWorkspacePreviewRequest(targets, internetSales), CancellationToken.None);
    }

    private Task<ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>> PreviewAsync(World world, bool acknowledge = false, IInvoiceProviderPort? provider = null, IDictionary<string, string?>? configuration = null) =>
        PreviewAsync(world, [new(world.Order.Id, world.Package.Id, world.Provider.Id, acknowledge)], provider, configuration);

    // The single row of a preview of the world's package (the call itself must succeed).
    private async Task<InvoiceWorkspacePreviewItem> RowAsync(World world, bool acknowledge = false, IInvoiceProviderPort? provider = null, IDictionary<string, string?>? configuration = null)
    {
        var preview = await PreviewAsync(world, acknowledge, provider, configuration);
        Assert.True(preview.Succeeded, preview.Error?.Message);
        return Assert.Single(preview.Value!);
    }

    private async Task<ServiceResult<InvoiceWorkspaceConfirmResult>> ConfirmAsync(World world, IReadOnlyList<InvoiceWorkspacePreviewItem> rows, string key,
        IInvoiceProviderPort? provider = null, IDictionary<string, string?>? configuration = null, bool acknowledge = false)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, world, provider, configuration).ConfirmWorkspaceInvoicesAsync(world.Tenant.Id,
            new InvoiceWorkspacePreviewConfirmRequest(rows.Select(row => new InvoiceWorkspacePreviewConfirmation(row.OrderId, row.PackageId, row.ProviderConnectionId, row.PreviewDigest, acknowledge)).ToArray(), true),
            key, $"corr-{key}", CancellationToken.None);
    }

    // The confirmation's one item.
    private async Task<InvoiceWorkspaceConfirmItemResult> ConfirmOneAsync(World world, InvoiceWorkspacePreviewItem row, string key, IInvoiceProviderPort? provider = null,
        IDictionary<string, string?>? configuration = null, bool acknowledge = false)
    {
        var confirmed = await ConfirmAsync(world, [row], key, provider, configuration, acknowledge);
        Assert.True(confirmed.Succeeded, confirmed.Error?.Message);
        return Assert.Single(confirmed.Value!.Items);
    }

    private async Task<T> ReadAsync<T>(Func<AppDbContext, Task<T>> read)
    {
        await using var db = fixture.CreateContext();
        return await read(db);
    }

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveries.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveryStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceDocuments.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.FileAssets.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceSubmissionAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePartySnapshots.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Invoices.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.LegalEntityProfiles.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCredentials.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCapabilities.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ManualOrderInvoiceDocuments.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceInvoiceReferenceHistories.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderStatusHistory.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductVariants.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Products.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    // A provider port the tests steer: the taxpayer lookup answers what it is given, a status read answers the given
    // status (or a failure); everything else is never called by the workflow.
    private sealed class FakeProvider(EInvoiceTaxpayerLookup? lookup = null, AdapterResult<InvoiceRemoteStatus>? status = null) : IInvoiceProviderPort
    {
        public int Lookups { get; private set; }
        public int Reads { get; private set; }

        public static FakeProvider Status(string canonicalStatus, string? rawStatus = null, string? gibStatus = null) =>
            new(status: AdapterResult<InvoiceRemoteStatus>.Success(new("remote", rawStatus ?? canonicalStatus, canonicalStatus, null, null, true, gibStatus)));

        public static FakeProvider UnreadableStatus() =>
            new(status: AdapterResult<InvoiceRemoteStatus>.Failure(new(AdapterErrorClass.Remote5xx, "EFATURAM_SERVER_ERROR", "E-Faturam geçici sunucu hatası verdi.", 503, null, null)));

        public Task<EInvoiceTaxpayerLookup> LookupTaxpayerAsync(AdapterContext context, string taxId, bool fresh, CancellationToken cancellationToken)
        {
            Lookups++;
            return Task.FromResult(lookup ?? EInvoiceTaxpayerLookup.Unknown("EINVOICE_TAXPAYER_LOOKUP_FAILED"));
        }

        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(status ?? throw new InvalidOperationException("No status read was expected."));
        }

        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
