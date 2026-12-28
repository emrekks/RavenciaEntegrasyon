using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-9 stage 5 step 1 (16 Nov 2026): the connection test of every marketplace (*_CONNECTION_TEST), moved out of the
// job processor as it was. It asks the marketplace who the credentials belong to and what they may do, and records the
// answer on the connection and its capabilities; nothing is sent. The processor still records a refused credential of
// any other job on the connection (RecordConnectionAuthenticationFailureAsync); this test records its own outcome.
internal sealed class ConnectionTestService(AppDbContext db, IConnectionPort connections, TimeProvider timeProvider, StoreClaims? storeClaims, JobRunContext run)
{
    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotency) => new(tenantId, connectionId, correlationId, idempotency, timeProvider.GetUtcNow().AddMinutes(2));

    private void TrackRequest() => run.TrackRequest();

    private void TrackReceived() => run.TrackReceived();

    private void TrackResultFailure(AdapterError? error) => run.TrackResultFailure(error);

    internal async Task<bool> TestConnection(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var marketplaceCodes = PlatformProfile.MarketplaceCodes;
        var connection = await db.PlatformConnections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId
            && marketplaceCodes.Contains(x.PlatformCode), cancellationToken);
        // KUYRUK-9 (16 Nov 2026): named instead of the generic F3_JOB_REJECTED; still blocked, a missing connection stays missing.
        if (connection is null) throw new JobProcessingException(JobExecutionResult.Blocked("CONNECTION_TEST_TARGET_NOT_FOUND", "Test edilecek mağaza bağlantısı panelde bulunamadı ya da desteklenen bir pazaryerine ait değil; test yapılmadı."));
        var now = timeProvider.GetUtcNow(); connection.LastTestedAt = now;
        IConnectionPort port = connections;
        var context = Context(tenantId, connectionId, correlationId, "connection-test"); TrackRequest();
        var result = await port.TestAsync(context, cancellationToken);
        if (!result.IsSuccess)
        {
            TrackResultFailure(result.Error); connection.LastErrorCode = result.Error!.Code;
            connection.LastErrorClass = result.Error.Class.ToString(); connection.BumpVersion(); await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(result.Error!);
        }
        TrackRequest(); var discovery = await port.DiscoverCapabilitiesAsync(context, cancellationToken);
        if (!discovery.IsSuccess)
        {
            TrackResultFailure(discovery.Error); connection.LastErrorCode = discovery.Error!.Code;
            connection.LastErrorClass = discovery.Error.Class.ToString(); connection.BumpVersion(); await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(discovery.Error!);
        }
        if (connection.PlatformCode == PlatformCodes.Shopify)
        {
            connection.ApiVersion = result.Value!.ApiVersion;
            connection.Environment = result.Value.Environment;
            connection.ExternalStoreId = result.Value.ExternalStoreId;
        }
        // PTT AVM: the store the API user belongs to (a store name typed as the Mağaza ID gives way to it).
        if (connection.PlatformCode == PlatformCodes.PttAvm) connection.ExternalStoreId = result.Value!.ExternalStoreId;
        foreach (var _ in discovery.Value!) TrackReceived();
        // The support each capability holds after this test: a probe that could not tell leaves a recent SUPPORTED in place
        // (CapabilityEvidencePolicy.KeepsEarlierSupport), so a transient failure neither downgrades it nor fails the test.
        var supportedAfter = new HashSet<string>(StringComparer.Ordinal);
        foreach (var evidence in discovery.Value!)
        {
            var capability = await db.PlatformCapabilities.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Code == evidence.Code, cancellationToken);
            if (capability is null)
            {
                capability = new PlatformCapability
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    ConnectionId = connectionId,
                    Code = evidence.Code,
                    ApiVersion = connection.ApiVersion,
                    Environment = connection.Environment,
                    StoreScope = connection.ExternalStoreId,
                    Version = 0
                };
                db.PlatformCapabilities.Add(capability);
            }
            if (!CapabilityEvidencePolicy.KeepsEarlierSupport(capability, evidence, now)) CapabilityEvidencePolicy.ApplyEvidence(capability, evidence);
            if (capability.SupportLevel == CapabilitySupportLevel.Supported) supportedAfter.Add(evidence.Code);
        }
        if (connection.PlatformCode is PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm && discovery.Value is not null
            && !new[] { MarketplaceCapabilities.ProductRead, MarketplaceCapabilities.OrderRead }.All(supportedAfter.Contains))
        {
            connection.LastErrorCode = $"{connection.PlatformCode}_REQUIRED_READ_CAPABILITY";
            connection.LastErrorClass = nameof(AdapterErrorClass.NotSupported);
            connection.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(new AdapterError(AdapterErrorClass.NotSupported, connection.LastErrorCode,
                $"{MarketplaceDisplayNames.Of(connection.PlatformCode)} bağlantısı etkinleştirilemez: ürün ve sipariş okuma yeteneklerinin ikisi de doğrulanmalıdır.", null, null, null));
        }
        if (connection.PlatformCode == PlatformCodes.Shopify && discovery.Value is not null
            && !new[] { MarketplaceCapabilities.ProductRead, MarketplaceCapabilities.OrderRead }.All(code => discovery.Value.Any(item => item.Code == code && item.SupportLevel == "SUPPORTED")))
        {
            var failed = discovery.Value
                .Where(item => item.Code is MarketplaceCapabilities.ProductRead or MarketplaceCapabilities.OrderRead)
                .Where(item => !string.Equals(item.SupportLevel, "SUPPORTED", StringComparison.Ordinal))
                .ToArray();
            // A read that failed for another reason (quota, timeout, server fault) is not a missing permission: it gets its own
            // code and words. The class stays Authentication for both, so the test's outcome, the wait and the retest of a
            // DRAFT connection are the same.
            var readFailed = failed.Length > 0 && failed.All(item => string.Equals(item.SupportLevel, "UNKNOWN", StringComparison.Ordinal) && !ShopifyPermissionText.IsIn(item.EvidenceNote));
            connection.LastErrorCode = readFailed ? "SHOPIFY_REQUIRED_READ_CAPABILITY" : "SHOPIFY_REQUIRED_READ_SCOPE";
            connection.LastErrorClass = nameof(AdapterErrorClass.Authentication);
            connection.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            var failedCapabilities = failed
                .Select(item => item.EvidenceNote)
                .Where(note => !string.IsNullOrWhiteSpace(note))
                .ToArray();
            if (readFailed)
                throw JobProcessingException.FromAdapter(new AdapterError(AdapterErrorClass.Authentication, connection.LastErrorCode,
                    $"{(failedCapabilities.Length == 0 ? "Ürün ve sipariş okuması doğrulanamadı." : string.Join(" ", failedCapabilities))} Shopify izin eksikliği bildirmedi; biraz sonra Bağlantıyı Test Et'e basın.", null, null, null));
            var detail = failedCapabilities.Length == 0
                ? "Ürün ve sipariş okuma izinleri doğrulanamadı."
                : string.Join(" ", failedCapabilities);
            throw JobProcessingException.FromAdapter(new AdapterError(AdapterErrorClass.Authentication, "SHOPIFY_REQUIRED_READ_SCOPE", $"{detail} Gerekli izinler: read_products, read_inventory, read_orders ve read_locations.", 403, null, null));
        }
        // The keys are this store's: it is entered in the installation's directory, or refused when another workspace holds it.
        if (storeClaims is not null && await storeClaims.AfterTestAsync(connection, result.Value!.SellerNumber, cancellationToken) is { } usedElsewhere)
        {
            storeClaims.Refuse(connection, usedElsewhere);
            connection.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(usedElsewhere);
        }
        connection.LastSuccessAt = now; connection.LastErrorCode = null; connection.LastErrorClass = null;
        if (connection.Status == "DRAFT") connection.Status = "VERIFIED"; connection.BumpVersion(); await db.SaveChangesAsync(cancellationToken);
        return true;
    }
}
