using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model, phase F1: how far the model's confirmed values (inventory.offer_write_states) and the pipeline's own
// record (LastSent* on inventory.channel_offers) agree, held against each other across every ACTIVE offer. The mirror
// (OfferWriteModel.InTransaction.cs) measures the results it folds; this measures all that is left: the other writers of LastSent*
// (import, panel price, decision B's baseline, the reset of a readdressed offer) that the model only learns of by the next
// build, and anything the mirror's own measurement cannot see. A lane counts as parted when nothing is in flight on it, the
// pipeline holds a value for the offer's present address and the model confirms another value (or none).
// The same text is what the owner's read-only check runs on live (the F1 -> F2 gate: both counts stay 0, or each remaining
// offer is explained); an offer's row that does not exist yet (the seeding pass is still on) is not counted.
// A third number (plan of 11 Dec 2026), outside the gate's two: the lanes stuck uncertain, AMBIGUOUS or UNKNOWN with nothing in
// flight for over two hours. The model keeps no time of entering a state, so the age is that of the latest of the confirmation,
// the row and the lane's last send or answer in the send log (an answer turning a lane UNKNOWN or AMBIGUOUS is such a row; a
// send given up after its window counts from its submit, hours before). Their value may well equal LastSent*, so the first two counts cannot see
// them, yet the model holds them due (NeedsSend): what F2 would send once more. The deep nightly read clears an AMBIGUOUS one it
// saw at its value (OfferWriteStateMachine.VerifiedByRead); an UNKNOWN one waits for its next send.
internal static class OfferWriteMirrorAudit
{
    public sealed record Row(string Platform, long Offers, long StockParted, long PriceParted, long StuckUncertain, long WithoutCode = 0);

    internal const string Sql = """
        SELECT s."PlatformCode", count(*),
               count(*) FILTER (WHERE s."StockInFlightJobId" IS NULL AND s."StockMode" = 'SEND' AND o."LastSentCode" = s."Code" AND o."LastSentQuantity" IS NOT NULL
                                 AND s."StockConfirmed" IS DISTINCT FROM o."LastSentQuantity"),
               count(*) FILTER (WHERE s."PriceInFlightJobId" IS NULL AND s."StockMode" <> 'BLOCKED' AND o."LastSentCode" = s."Code" AND o."LastSentSalePrice" IS NOT NULL
                                 AND (s."PriceConfirmedSale" IS DISTINCT FROM o."LastSentSalePrice" OR s."PriceConfirmedList" IS DISTINCT FROM coalesce(o."LastSentListPrice", o."LastSentSalePrice"))),
               count(*) FILTER (WHERE s."StockInFlightJobId" IS NULL AND s."StockMode" = 'SEND' AND s."StockConfirmedState" IN ('AMBIGUOUS', 'UNKNOWN')
                                 AND greatest(s."StockConfirmedAt", s."CreatedAt",
                                              (SELECT max(coalesce(l."CompletedAt", l."CreatedAt")) FROM integration.price_stock_send_log l
                                               WHERE l."TenantId" = s."TenantId" AND l."ConnectionId" = s."ConnectionId" AND l."OfferId" = s."OfferId" AND l."NewQuantity" IS NOT NULL))
                                     < now() - interval '2 hours')
             + count(*) FILTER (WHERE s."PriceInFlightJobId" IS NULL AND s."StockMode" <> 'BLOCKED' AND s."PriceConfirmedState" IN ('AMBIGUOUS', 'UNKNOWN')
                                 AND greatest(s."PriceConfirmedAt", s."CreatedAt",
                                              (SELECT max(coalesce(l."CompletedAt", l."CreatedAt")) FROM integration.price_stock_send_log l
                                               WHERE l."TenantId" = s."TenantId" AND l."ConnectionId" = s."ConnectionId" AND l."OfferId" = s."OfferId" AND l."NewSalePrice" IS NOT NULL))
                                     < now() - interval '2 hours'),
               count(*) FILTER (WHERE s."Code" IS NULL OR btrim(s."Code") = '')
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
            rows.Add(new(reader.IsDBNull(0) ? "" : reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5)));
        return rows;
    }
}

// Runs the scan once an hour in the worker and writes one line with the counts per platform: a warning when a lane is parted
// while the mirror is switched on (then it must be 0), a plain information line otherwise (with the mirror off the background
// fold alone writes the model, so a gap is expected and only measured). A pass that fails or runs past its limit is logged once
// and tried again the next hour. Every worker host runs it (it is not a leader task): a read-only scan, so two hosts only read twice.
public sealed class OfferWriteMirrorAuditor(IServiceScopeFactory scopes, TimeProvider timeProvider, ILogger<OfferWriteMirrorAuditor> logger) : BackgroundService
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
                if (OfferWriteModel.Current.Enabled) await RunOnceAsync(stoppingToken);
                await Task.Delay(Every, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            limit.CancelAfter(Limit);
            await using var scope = scopes.CreateAsyncScope();
            var rows = await OfferWriteMirrorAudit.ScanAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), limit.Token);
            Report(logger, rows, watch.ElapsedMilliseconds, OfferWriteModel.Current.MirrorEnabled);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Offer write shadow mirror scan failed; it runs again next hour");
        }
    }

    // The scan's one line. Up to "ms" (and the mirror note) it is the line of 10 Dec 2026, byte for byte, as the owner's checks
    // read it; the third number (plan of 11 Dec 2026) only follows at its very end: ", M lanes stuck uncertain (PLATFORM n, …)".
    // Only a scan with the mirror off carries the "measured only" note: with the mirror on a parted lane is a warning and none is
    // a plain line. The stuck uncertain lanes never raise the line to a warning (they are not the F1 -> F2 gate).
    internal static void Report(ILogger logger, IReadOnlyList<OfferWriteMirrorAudit.Row> rows, long elapsedMs, bool mirrorOn)
    {
        var parted = rows.Sum(row => row.StockParted + row.PriceParted);
        var text = string.Join(", ", rows.Select(row => $"{row.Platform} {row.Offers} offers: {row.StockParted} stock / {row.PriceParted} price parted"));
        var stuck = rows.Sum(row => row.StuckUncertain);
        var stuckText = string.Join(", ", rows.Select(row => $"{row.Platform} {row.StuckUncertain}"));
        // F2 slice 3: the ACTIVE offers without a marketplace code ("Kod Yok"): never sent by the model (NeedsSend), so listed, not retried.
        var noCode = rows.Sum(row => row.WithoutCode);
        var noCodeText = string.Join(", ", rows.Select(row => $"{row.Platform} {row.WithoutCode}"));
        if (parted > 0 && mirrorOn)
            logger.LogWarning("Offer write shadow mirror scan: {Parted} lanes parted from LastSent* ({Detail}) in {ElapsedMs} ms, {Stuck} lanes stuck uncertain ({StuckDetail})"
                + ", {NoCode} offers without a code ({NoCodeDetail})",
                parted, text, elapsedMs, stuck, stuckText, noCode, noCodeText);
        else if (mirrorOn)
            logger.LogInformation("Offer write shadow mirror scan: {Parted} lanes parted from LastSent* ({Detail}) in {ElapsedMs} ms (the mirror is on), {Stuck} lanes stuck uncertain ({StuckDetail})"
                + ", {NoCode} offers without a code ({NoCodeDetail})",
                parted, text, elapsedMs, stuck, stuckText, noCode, noCodeText);
        else
            logger.LogInformation("Offer write shadow mirror scan: {Parted} lanes parted from LastSent* ({Detail}) in {ElapsedMs} ms (the mirror is off: measured only), {Stuck} lanes stuck uncertain ({StuckDetail})"
                + ", {NoCode} offers without a code ({NoCodeDetail})",
                parted, text, elapsedMs, stuck, stuckText, noCode, noCodeText);
    }
}
