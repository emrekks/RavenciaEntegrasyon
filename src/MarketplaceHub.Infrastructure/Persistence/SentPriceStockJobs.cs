using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// 94-1: switching a connection's external writes off takes back what has not gone yet. A price/stock batch the marketplace
// already took only waits for its answer: reading it writes nothing there, and cancelled, its refused lines were never told
// (the emergency stop leaves it the same way, PriceStockEmergencyStopPolicy). A payload that cannot be read names no such batch.
internal static class SentPriceStockJobs
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    internal static bool AwaitsAnswer(IntegrationJob job)
    {
        if (job.JobType != MarketplaceJobTypes.PriceInventorySync) return false;
        try
        {
            return JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson, JsonOptions) is { ExternalOperationId.Length: > 0, SubmittedAt: not null } payload
                && string.Equals(payload.Phase?.Trim(), "POLL", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }
}
