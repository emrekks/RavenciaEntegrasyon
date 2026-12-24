using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class WebhookIngestService
{
    internal async Task<bool> IngestWebhook(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        string raw; string externalMessageId; string resourceType;
        try
        {
            using var payload = JsonDocument.Parse(payloadJson); raw = payload.RootElement.GetProperty("rawJson").GetString() ?? "";
            externalMessageId = payload.RootElement.GetProperty("externalMessageId").GetString() ?? "";
            resourceType = payload.RootElement.TryGetProperty("resourceType", out var type) ? type.GetString() ?? "" : "";
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException) { throw WebhookUnreadable(); }

        var platform = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        var source = $"{platform}_WEBHOOK";
        if (platform == "HEPSIBURADA")
        {
            try
            {
                using var document = JsonDocument.Parse(raw);
                // Order and claim events end through the same inbox close as every other notice (audit 2026-10-24 Q4:
                // returning early left their inbox rows unprocessed after a successful run).
                if (string.Equals(resourceType, "ORDER_EVENT", StringComparison.Ordinal))
                {
                    if (!await ReadHepsiburadaOrderEvent(tenantId, connectionId, document.RootElement, externalMessageId, OrderEventPath(externalMessageId), correlationId, cancellationToken)) return false;
                }
                // A claim notice the mapper cannot read whole: the recent claims are read again.
                else if (string.Equals(resourceType, "CLAIM_EVENT", StringComparison.Ordinal))
                {
                    if (!await SyncReturns(tenantId, connectionId, JsonSerializer.Serialize(new { connectionId }), correlationId, cancellationToken)) return false;
                }
                else if (string.Equals(resourceType, "CLAIM_PACKAGE", StringComparison.Ordinal))
                {
                    var order = HepsiburadaJsonMapper.ClaimPackageOrder(document.RootElement);
                    TrackReceived();
                    // A claim names its order's line but not its date, VAT, title or discount: for an order the panel
                    // already has only the package is merged (an older modification time keeps the order and its lines).
                    var knownOrderModifiedAt = await db.Orders.AsNoTracking()
                        .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalOrderId == order.ExternalOrderId)
                        .Select(x => (DateTimeOffset?)x.LastRemoteModifiedAt).FirstOrDefaultAsync(cancellationToken);
                    if (knownOrderModifiedAt is { } knownModifiedAt && order.LastModifiedAt >= knownModifiedAt)
                        order = order with { LastModifiedAt = knownModifiedAt.AddTicks(-1) };
                    await UpsertOrder(tenantId, connectionId, order, cancellationToken);
                    foreach (var claimElement in HepsiburadaJsonMapper.ClaimPackageClaims(document.RootElement))
                    {
                        var claim = HepsiburadaJsonMapper.ReturnClaim(claimElement);
                        await UpsertReturn(tenantId, connectionId, claim, cancellationToken);
                    }
                }
                else
                {
                    var claim = HepsiburadaJsonMapper.ReturnClaim(document.RootElement);
                    TrackReceived();
                    await UpsertReturn(tenantId, connectionId, claim, cancellationToken);
                }
            }
            catch (JsonException) { throw WebhookUnreadable(); }
        }
        else if (platform == "SHOPIFY")
        {
            if (!configuration.GetValue("Marketplace:PersistOrderSnapshots", true)) return true;
            string? externalOrderId = null;
            try
            {
                using var document = JsonDocument.Parse(raw);
                var orderIdProperty = string.Equals(resourceType, "REFUNDS", StringComparison.Ordinal) ? "order_id" : "id";
                if (document.RootElement.TryGetProperty(orderIdProperty, out var id))
                    externalOrderId = id.ValueKind == JsonValueKind.Number ? id.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture) : id.GetString();
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException) { throw WebhookUnreadable(); }
            if (string.IsNullOrWhiteSpace(externalOrderId))
                throw new JobProcessingException(JobExecutionResult.Blocked("WEBHOOK_ORDER_NUMBER_MISSING", "Shopify bildiriminde sipariş numarası yok; sipariş okunmadı. Değişiklik planlı sipariş okumasıyla gelecek."));
            TrackRequest();
            var order = await orders.GetAsync(Context(tenantId, connectionId, $"webhook:{externalMessageId}", $"shopify-webhook:{connectionId}:{externalMessageId}"), externalOrderId, cancellationToken);
            if (!order.IsSuccess) { TrackResultFailure(order.Error); throw JobProcessingException.FromAdapter(order.Error!); }
            TrackReceived();
            await UpsertOrder(tenantId, connectionId, order.Value!, cancellationToken, persistFinancialObservations: true);
        }
        else
        {
            AdapterPageResult<RemoteOrder> page; try { page = TrendyolJsonMapper.Orders(raw); } catch (JsonException) { throw WebhookUnreadable(); }
            foreach (var issue in page.Issues ?? [])
                await RecordIssue(tenantId, $"{OrderIngestionService.WebhookContractIssuePrefix}:{connectionId}:{issue.Identity}:{issue.Code}", issue.Code, issue.Message, cancellationToken);
            // ISLEYICI-12: an order the notice could not map joins the re-read list as it does from an order page; without
            // it the order waited for the stream to bring it again.
            NoteRefusedOrders(page.Issues);
            // The webhook carries no storefront header; orderCountryCode names the customer's
            // storefront (TR, DE, AE…), which later targeted reads ask first.
            if (configuration.GetValue("Marketplace:PersistOrderSnapshots", true))
                await UpsertOrders(tenantId, connectionId, [.. page.Items.Select(order => order with { StoreFrontCode = TrendyolWebhookStorefront(order.RawJson) })], cancellationToken);
            await orderIngestion.ResolveWebhookContractIssuesAsync(tenantId, connectionId, page, cancellationToken);
            // B-10: saved after the upsert, so an order the upsert refused (a package kept without a line it could not
            // read, a package whose quantities do not add up) joins the re-read list too; before, it was saved first.
            await SaveRefusedOrdersForRereadAsync(tenantId, connectionId, cancellationToken);
            await QuarantineRefusedOrdersAsync(tenantId, connectionId, page.Issues, cancellationToken);
        }
        var inbox = await db.InboxMessages.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Source == source
            && x.ExternalMessageId == externalMessageId, cancellationToken);
        if (inbox is not null) inbox.ProcessedAt = timeProvider.GetUtcNow(); await db.SaveChangesAsync(cancellationToken); return true;
    }

    // J1 (15 Nov 2026): a notice whose stored body cannot be read is the same body on every run, so it stays blocked with
    // its own cause instead of the generic F3_JOB_REJECTED; the scheduled reads still bring the change it announced.
    private static JobProcessingException WebhookUnreadable() =>
        new(JobExecutionResult.Blocked("WEBHOOK_BODY_UNREADABLE", "Pazaryeri bildiriminin içeriği okunamadı; bildirim işlenmedi. Değişiklik planlı okumayla gelecek."));
}
