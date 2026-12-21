using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-012: the invoice link line of the write diagnosis against the real path. An accepted invoice's document fetch decides
// whether the link is queued (InvoiceMarketplaceAutoDeliveryPolicy), the delivery job runs through the invoicing processor to
// a recording marketplace, and the adapter's automatic delivery gate is asked with the context the job gave it. The row is
// "sent" when the link passed every gate; WritePermission.Evaluate must say so exactly then. The marketplace is a fake.
public sealed partial class PostgreSqlInvoicingAuditTests
{
    private static IEnumerable<GateState> InvoiceStates(string platform)
    {
        var on = new GateState(platform);
        yield return on;
        yield return on with { Global = false };
        yield return on with { InvoiceWrites = false };
        yield return on with { Switch = false };
        yield return on with { Status = "VERIFIED" };
        yield return on with { Status = "DISABLED" };
        if (platform == "SHOPIFY") yield return on with { Capabilities = false };
        if (platform == "HEPSIBURADA") yield return on with { HepsiburadaBasic = false };
        yield return on with { Credential = false };
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task InvoiceLinkDelivery_TheRealPathAndWritePermissionAgree(string platform)
    {
        var rows = new List<string>();
        foreach (var state in InvoiceStates(platform))
        {
            var seed = NewSeed($"wp-invoice-{platform.ToLowerInvariant()}");
            seed.Marketplace.PlatformCode = platform;
            seed.Marketplace.Status = state.Status;
            seed.Marketplace.Environment = state.Environment;
            seed.Marketplace.ExternalStoreId = GateState.StoreId;
            seed.Marketplace.ApiVersion = state.ApiVersion;
            seed.Marketplace.SettingsJson = state.SettingsJson;
            var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Accepted);
            invoice.PackageId = null;
            var (asset, document) = NewStoredPdf(seed, invoice);
            var settings = new Dictionary<string, string?>
            {
                ["FeatureFlags:ExternalWrites"] = state.Global ? "true" : "false",
                ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = state.InvoiceWrites ? "true" : "false",
                ["Hepsiburada:AuthenticationMode"] = state.HepsiburadaBasic ? "BASIC" : null,
                ["Marketplace:PublicBaseUrl"] = "https://panel.example.test"
            };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            await SeedAsync(seed, db =>
            {
                db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document);
                db.PlatformCapabilities.AddRange(state.CapabilityRows(seed.Tenant.Id, seed.Marketplace.Id));
                if (state.Credential)
                    db.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Marketplace.Id, CredentialType = "API_KEY", ProtectedPayload = "write-permission-test", MaskedHint = "****", CreatedAt = fixture.Now });
            });
            try
            {
                WritePermissionResult evaluated;
                await using (var db = fixture.CreateContext())
                    evaluated = WritePermission.Evaluate((await WriteGateSnapshot.LoadAsync(db, configuration, seed.Tenant.Id, seed.Marketplace.Id, CancellationToken.None))!, WriteResource.InvoiceLink, WriteTrigger.InvoiceLinkDelivery);

                // ARC-012 F4: the queue decides by its own policy AND WritePermission's InvoiceQueue stage (bound by default); the two agree.
                var decisions = new WriteGateLog(logger: null);
                using var services = new ServiceCollection().AddSingleton(decisions).BuildServiceProvider();
                using var flow = PostgreSqlTenantIsolationFixture.UseServices(services);
                await using (var db = fixture.CreateContext())
                    Assert.True((await NewProcessor(db, new DocumentProvider(), settings).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceDocumentFetch,
                        $$"""{"invoiceId":"{{invoice.Id}}"}""", "wp-invoice", CancellationToken.None)).Succeeded);
                IntegrationJob? job;
                await using (var db = fixture.CreateContext())
                    job = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == InvoicingJobTypes.MarketplaceDelivery);
                (bool Sent, string Trace) path;
                if (job is null) path = (false, "not queued");
                else
                {
                    var marketplace = new RecordingInvoiceMarketplace();
                    JobExecutionResult result;
                    await using (var db = fixture.CreateContext())
                        result = await NewProcessor(db, null, settings, marketplace).ProcessAsync(seed.Tenant.Id, job.ConnectionId, job.JobType, job.PayloadJson, "wp-invoice-job", CancellationToken.None);
                    path = marketplace.Context is not { } context ? (false, $"job {result.Kind} {result.ErrorCode}")
                        : (AdapterAllowsDelivery(seed.Marketplace, context, configuration, state), $"adapter {context.Operation}");
                }
                var line = $"{state} invoice: path {(path.Sent ? "sent" : "held")} ({path.Trace}), evaluate {evaluated.State} [{string.Join(",", evaluated.Reasons.Select(x => x.Code))}]";
                rows.Add(line);
                Assert.True(path.Sent == evaluated.Allowed, line);
                Assert.True(decisions.Paths.GetValueOrDefault("InvoicingJobProcessor.QueueMarketplaceDeliveryAfterDocument [bound]").Compared == 1 && decisions.Mismatched == 0 && decisions.Failures == 0,
                    $"{line}: decided {decisions.Compared}, different {decisions.Mismatched} {string.Join(";", decisions.Recent.Select(x => x.Reasons))}, failed {decisions.Failures}");
            }
            finally
            {
                await DeleteTenantAsync(seed.Tenant.Id);
            }
        }
        Assert.Contains(rows, row => row.Contains(": path sent", StringComparison.Ordinal));
        Assert.Contains(rows, row => row.Contains(": path held", StringComparison.Ordinal));
    }

    // The adapters' automatic delivery gate as each adapter calls it: a credential, then Trendyol CanWrite and
    // AllowsAutomaticInvoiceMarketplaceDelivery, Hepsiburada its BASIC mode, AllowsRuntimeWrite and the same, Shopify the same
    // with both switches and its verified INVOICE_DELIVER, n11, Pazarama and PTT AVM WriteBlocked (AllowsProductionWrite).
    private static bool AdapterAllowsDelivery(PlatformConnection connection, AdapterContext context, IConfiguration configuration, GateState state)
    {
        if (!state.Credential) return false;
        var global = ExternalWriteGate.GlobalWritesEnabled(configuration);
        var connectionSwitch = ExternalWriteGate.ConnectionWritesEnabled(connection.SettingsJson);
        var automatic = IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery(connection, context, configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"));
        var verified = state.CapabilityRows(connection.TenantId, connection.Id).Any(x => x.Code == InvoicingCapabilities.InvoiceDeliver && CapabilityEvidencePolicy.IsVerifiedWriteCapability(x, connection, x.Code));
        return connection.PlatformCode switch
        {
            "TRENDYOL" => IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, global, connectionSwitch) && automatic,
            "HEPSIBURADA" => state.HepsiburadaBasic && ExternalWriteGate.AllowsRuntimeWrite(connection, context, global) && automatic,
            "SHOPIFY" => automatic && global && connectionSwitch && IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, true, true) && verified,
            "N11" or "PAZARAMA" or "PTTAVM" => ExternalWriteGate.AllowsProductionWrite(connection, global),
            _ => false
        };
    }

    // Records the context of the delivery and accepts it; a read says nothing is there yet.
    private sealed class RecordingInvoiceMarketplace : IInvoiceMarketplacePort
    {
        public AdapterContext? Context { get; private set; }

        public Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken)
        {
            Context = context;
            return Task.FromResult(AdapterResult<InvoiceDeliveryResult>.Success(new(command.ExternalPackageId, "Accepted"), null));
        }

        public Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<InvoiceDeliveryStatus>.Success(new(reference.ExternalReference, "NotInvoiced", true)));
    }
}
