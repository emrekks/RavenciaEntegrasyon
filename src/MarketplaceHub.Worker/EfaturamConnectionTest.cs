using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Worker;

// The worker's diagnostic command `efaturam-connection-test <publicId>`: tests one Trendyol E-Faturam connection and prints the answer
// as one JSON line. It is a process of its own, with no job and no signed-in request, so the connection's public id is all it is given:
// the connection is found by it before any tenant is known (a named read, as a webhook address finds its connection; ARC-011), and the
// rest of the run is the connection's tenant's (its scope serves that tenant, so the tenant filter, when on, lets nothing else through).
internal static class EfaturamConnectionTest
{
    internal const string Command = "efaturam-connection-test";

    internal static Task<PlatformConnection?> FindAsync(AppDbContext db, Guid publicId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AcrossTenants("PlatformConnection@EfaturamConnectionTest.FindAsync").AsNoTracking()
            .SingleOrDefaultAsync(value => value.PublicId == publicId && value.PlatformCode == PlatformCodes.TrendyolEFaturam, cancellationToken);

    internal static async Task RunAsync(IServiceProvider services, Guid publicId, TextWriter output, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connection = await FindAsync(db, publicId, cancellationToken);
        if (connection is null)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new { success = false, code = "CONNECTION_NOT_FOUND" }));
            return;
        }
        scope.ServiceProvider.GetService<TenantQueryScope>()?.Use(connection.TenantId);

        var provider = scope.ServiceProvider.GetRequiredService<IInvoiceProviderPort>();
        var result = await provider.TestConnectionAsync(new(
            connection.TenantId,
            connection.Id,
            Guid.NewGuid().ToString("N"),
            $"diagnostic-{Guid.NewGuid():N}",
            DateTimeOffset.UtcNow.AddMinutes(1),
            Operation: IntegrationOperation.Manual), cancellationToken);
        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            success = result.IsSuccess,
            code = result.Error?.Code,
            status = result.Error?.HttpStatus,
            remoteReference = result.Error?.RemoteRequestId
        }));
    }
}
