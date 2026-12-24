using System.Text.Json;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The outbox event of an order whose shipping label was printed (moved from ShipmentService, 23 Dec 2026).
internal static class LabelPrintedEvents
{
    internal static IntegrationOutboxEvent LabelPrintedOutboxEvent(Guid tenantId, Guid orderId, long version, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ResourceType = "orders",
        OperationType = "updated",
        AggregateType = "Order",
        AggregateId = orderId,
        AggregateVersion = version,
        PayloadJson = JsonSerializer.Serialize(new { aggregateType = "Order", aggregateId = orderId, version, labelPrinted = true }),
        CreatedAt = now,
        NextAttemptAt = now
    };
}
