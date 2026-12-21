using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The ACTIVE offers whose model row has no marketplace code ("Kod Yok"), per platform. The model never sends such an offer
// (OfferWriteStateMachine.NeedsSend, F2 slice 3), so they are listed for a person to fix, never retried. Until 20 Dec 2026 this
// count closed the hourly mirror scan's line (OfferWriteMirrorAudit, measurement, gone with the ARC-001 exit); it is an
// operational number and stays.
internal static class OfferWriteCodeScan
{
    public sealed record Row(string Platform, long Offers, long WithoutCode);

    internal const string Sql = """
        SELECT s."PlatformCode", count(*), count(*) FILTER (WHERE s."Code" IS NULL OR btrim(s."Code") = '')
        FROM inventory.offer_write_states s
        JOIN inventory.channel_offers o ON o."TenantId" = s."TenantId" AND o."Id" = s."OfferId"
        WHERE o."Status" = 'ACTIVE' AND (@tenant::uuid IS NULL OR o."TenantId" = @tenant::uuid)
        GROUP BY s."PlatformCode"
        ORDER BY s."PlatformCode"
        """;

    // onlyTenantId: one tenant (a test); null: every tenant.
    public static async Task<IReadOnlyList<Row>> ScanAsync(AppDbContext db, CancellationToken cancellationToken, Guid? onlyTenantId = null)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = Sql;
        var tenant = command.CreateParameter();
        tenant.ParameterName = "tenant";
        tenant.Value = (object?)onlyTenantId ?? DBNull.Value;
        command.Parameters.Add(tenant);
        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<Row>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new(reader.IsDBNull(0) ? "" : reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        return rows;
    }
}

// Runs the scan once an hour in the worker (first 10 minutes after the start) and writes one information line, never a warning:
// "Offer write model hourly scan: N offers without a code (PLATFORM n, …) in M ms". A pass that fails or runs past its limit is
// logged once and tried again the next hour. One worker copy at a time runs it (SingleCopyWork, second worker A1). Off with
// the model's switch (MarketplaceSync:OfferWriteModel:Shadow).
public sealed class OfferWriteCodeScanner(IServiceScopeFactory scopes, TimeProvider timeProvider, ILogger<OfferWriteCodeScanner> logger) : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Every = TimeSpan.FromHours(1);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, timeProvider, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (ModelEnabled()) await RunOnceAsync(stoppingToken);
                await Task.Delay(Every, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    // The container's offer write model (its switch read as it is now).
    private bool ModelEnabled()
    {
        using var scope = scopes.CreateScope();
        return OfferWriteModel.From(scope.ServiceProvider).Enabled;
    }

    internal async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            limit.CancelAfter(Limit);
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await SingleCopyWork.TryRunAsync(db, SingleCopyWork.OfferWriteCodeScan, async token =>
            {
                var rows = await OfferWriteCodeScan.ScanAsync(db, token);
                Report(logger, rows, watch.ElapsedMilliseconds);
            }, limit.Token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Offer write model hourly scan failed; it runs again next hour");
        }
    }

    internal static void Report(ILogger logger, IReadOnlyList<OfferWriteCodeScan.Row> rows, long elapsedMs) =>
        logger.LogInformation("Offer write model hourly scan: {NoCode} offers without a code ({NoCodeDetail}) in {ElapsedMs} ms",
            rows.Sum(row => row.WithoutCode), string.Join(", ", rows.Select(row => $"{row.Platform} {row.WithoutCode}")), elapsedMs);
}
