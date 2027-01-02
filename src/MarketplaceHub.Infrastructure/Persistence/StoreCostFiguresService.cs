using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MarketplaceHub.Infrastructure.Persistence;

// Mağaza Masrafları of a marketplace connection: the workspace's own commission, cargo and service fee for that store, for a shop with a
// deal of its own (OwnStoreCosts says how they are used). An empty figure is the panel's estimate, which the view names beside it.
public sealed class StoreCostFiguresService(AppDbContext db, ConnectionAuditTrail audit, TimeProvider timeProvider, ReportCache? reports = null)
{
    public const string Changed = "CONNECTION_COST_FIGURES_CHANGED";
    private const decimal MaximumAmount = 100_000m;
    // The latest orders the store's average commission is read from, and how far back they may lie.
    private const int RateOrders = 100;
    private const int RateDays = 60;
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    // The stores of the workspace with something saved, for the price calculator.
    public async Task<StoreCostFiguresListView> ListAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var rows = await (from figures in db.StoreCostFigures.AsNoTracking()
                          join connection in db.PlatformConnections.AsNoTracking() on new { figures.TenantId, Id = figures.ConnectionId } equals new { connection.TenantId, connection.Id }
                          where figures.TenantId == tenantId && connection.Status != ConnectionStatus.Deleted
                              && (figures.CommissionRate != null || figures.Cargo != null || figures.ServiceFee != null || figures.ServiceFeeRate != null || figures.PaysReturnCargo != null)
                          orderby connection.PlatformCode, connection.DisplayName, connection.Id
                          select new StoreCostFiguresItemView(connection.Id, connection.PlatformCode, figures.CommissionRate, figures.Cargo, figures.ServiceFee, figures.ServiceFeeRate,
                              !db.PlatformConnections.Any(other => other.TenantId == tenantId && other.PlatformCode == connection.PlatformCode && other.Id != connection.Id && other.Status != ConnectionStatus.Deleted)))
            .ToListAsync(cancellationToken);
        return new(rows);
    }

    public async Task<ServiceResult<StoreCostFiguresView>> GetAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (await StoreAsync(tenantId, connectionId, cancellationToken) is not { } platformCode) return MarketplaceConnectionService.NotFound<StoreCostFiguresView>();
        var saved = await db.StoreCostFigures.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken);
        return ServiceResult<StoreCostFiguresView>.Ok(await ViewAsync(tenantId, connectionId, platformCode, saved, cancellationToken));
    }

    // expectedVersion: the version the page read; null when it saw nothing saved yet, which is refused once something is.
    public async Task<ServiceResult<StoreCostFiguresView>> SaveAsync(Guid tenantId, Guid userId, Guid connectionId, long? expectedVersion, StoreCostFiguresCommand command, string correlationId,
        CancellationToken cancellationToken)
    {
        if (await StoreAsync(tenantId, connectionId, cancellationToken) is not { } platformCode) return MarketplaceConnectionService.NotFound<StoreCostFiguresView>();
        if (Refusal(platformCode, command) is { } refused) return MarketplaceConnectionService.Invalid<StoreCostFiguresView>(refused.Field, refused.Message);
        var saved = await db.StoreCostFigures.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken);
        if (saved is not null && expectedVersion is null)
            return ServiceResult<StoreCostFiguresView>.Fail("PRECONDITION_REQUIRED", "Kayıt, sürümü belirtilmeden değiştirilemez; sayfayı yenileyip yeniden deneyin.", 428);
        if (expectedVersion is { } expected && expected != (saved?.Version ?? 0)) return MarketplaceConnectionService.Precondition<StoreCostFiguresView>(saved?.Version ?? 0);
        var before = saved is null ? OwnStoreCosts.None : OwnStoreCosts.Of(saved);
        var after = new OwnStoreCosts(command.CommissionRate, command.Cargo, command.ServiceFee, command.ServiceFeeRate, command.PaysReturnCargo);
        if (before == after) return ServiceResult<StoreCostFiguresView>.Ok(await ViewAsync(tenantId, connectionId, platformCode, saved, cancellationToken));
        if (saved is null) db.StoreCostFigures.Add(saved = new StoreCostFigures { TenantId = tenantId, ConnectionId = connectionId });
        else saved.BumpVersion();
        (saved.CommissionRate, saved.Cargo, saved.ServiceFee, saved.ServiceFeeRate, saved.PaysReturnCargo) = (after.CommissionRate, after.Cargo, after.ServiceFee, after.ServiceFeeRate, after.PaysReturnCargo);
        saved.UpdatedAt = timeProvider.GetUtcNow().ToUniversalTime();
        try
        {
            await audit.RecordAsync(tenantId, userId, Changed, connectionId, $"{platformCode}: mağaza masrafları {Changes(before, after)}.", correlationId, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException || TenantSettingStore.IsUniqueViolation(exception))
        {
            // Two first saves at once both insert, and two saves of one version both pass the check above: the loser is told so. Its rows
            // must not be saved again by whatever saves on this context next (the idempotency record), its change event neither.
            foreach (var entry in db.ChangeTracker.Entries().Where(entry => entry.Entity is StoreCostFigures or AuditLog or IntegrationOutboxEvent).ToList()) entry.State = EntityState.Detached;
            return MarketplaceConnectionService.Precondition<StoreCostFiguresView>(expectedVersion ?? 0);
        }
        reports?.Forget(tenantId);
        return ServiceResult<StoreCostFiguresView>.Ok(await ViewAsync(tenantId, connectionId, platformCode, saved, cancellationToken));
    }

    // The platform of a live marketplace store of the workspace; null for any other connection (an own shop and an invoice provider too).
    private async Task<string?> StoreAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId && x.Status != ConnectionStatus.Deleted)
            .Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        return OwnStoreCosts.Takes(platformCode) ? platformCode : null;
    }

    private async Task<StoreCostFiguresView> ViewAsync(Guid tenantId, Guid connectionId, string platformCode, StoreCostFigures? saved, CancellationToken cancellationToken) =>
        new(saved?.CommissionRate, saved?.Cargo, saved?.ServiceFee, saved?.ServiceFeeRate, saved?.PaysReturnCargo,
            await EstimatesAsync(tenantId, connectionId, platformCode, cancellationToken), saved?.Version ?? 0);

    // What the panel uses for an empty figure.
    private async Task<StoreCostEstimatesView> EstimatesAsync(Guid tenantId, Guid connectionId, string platformCode, CancellationToken cancellationToken)
    {
        var rate = await AverageCommissionAsync(tenantId, connectionId, platformCode, cancellationToken);
        if (OwnStoreCosts.LearnsCargo(platformCode))
        {
            var learned = (await ReportsService.CargoTariffAsync(db, tenantId, connectionId, timeProvider.GetUtcNow(), cancellationToken))?.PerOrder;
            var cargo = OwnStoreCosts.None.TrendyolCargo(learned, learned is null && await OwnStoreCosts.NeverBilledCargoAsync(db, tenantId, connectionId, cancellationToken));
            return new(rate, cargo is { } amount ? MoneyRounding.Round(amount) : null, learned is not null, ReportCosts.PlatformServiceFeePerOrder, null);
        }
        var (perOrder, ofSale) = ReportPlatformCosts.ServiceFee(platformCode);
        // Hepsiburada: the mean of what the store's own records charged, as its orders are estimated (ReportLearnedFees).
        if (PlatformProfile.TryOf(platformCode) is { LearnsServiceFeeShare: true }
            && (await ReportLearnedFees.ReadAsync(db, tenantId, [connectionId], timeProvider.GetUtcNow(), cancellationToken)).GetValueOrDefault(connectionId) is { } learnedFee)
            perOrder = learnedFee.PerOrder;
        return new(rate, null, false, ofSale > 0m ? null : MoneyRounding.Round(perOrder), ofSale > 0m ? PercentRounding.Percent(ofSale * 100m) : null);
    }

    // The store's average commission over its latest orders' lines that carry one, VAT included as it is taken; null when none does.
    private async Task<decimal?> AverageCommissionAsync(Guid tenantId, Guid connectionId, string platformCode, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH recent AS MATERIALIZED (
                SELECT o."Id" FROM sales.orders o
                WHERE o."TenantId" = @tenant AND o."ConnectionId" = @connection AND o."OrderedAt" >= @since AND o."Currency" = 'TRY'
                ORDER BY o."OrderedAt" DESC LIMIT @orders),
            src AS MATERIALIZED (
                SELECT (l."UnitPrice" + coalesce(l."PlatformDiscount", 0)) AS price, l."OrderedQuantity" - l."CancelledQuantity" AS units,
                       CASE WHEN l."SourceSnapshotJson" IS NOT NULL AND pg_input_is_valid(l."SourceSnapshotJson", 'jsonb') THEN l."SourceSnapshotJson"::jsonb END AS j
                FROM sales.order_lines l
                WHERE l."TenantId" = @tenant AND l."OrderId" IN (SELECT "Id" FROM recent))
            SELECT price AS "Price", units AS "Units",
                   jsonb_typeof(j->'commission') AS "CommissionType",
                   CASE WHEN jsonb_typeof(j->'commission') = 'object' THEN j->'commission'->>'amount' ELSE j->>'commission' END AS "Commission",
                   j->>'commissionRate' AS "CommissionRate",
                   j->>'Komisyon' AS "Komisyon"
            FROM src
            WHERE price > 0 AND units > 0
            """;
        var lines = await db.Database.SqlQueryRaw<RateLine>(sql, new NpgsqlParameter("tenant", tenantId), new NpgsqlParameter("connection", connectionId),
                new NpgsqlParameter("since", NpgsqlDbType.TimestampTz) { Value = timeProvider.GetUtcNow().AddDays(-RateDays).ToUniversalTime() }, new NpgsqlParameter("orders", RateOrders))
            .ToListAsync(cancellationToken);
        var known = lines.Select(line => (Sale: line.Price * line.Units,
                Commission: ReportBuckets.EstimatedCommission(platformCode, line.CommissionType, line.Commission, line.CommissionRate, line.Komisyon, line.Price * line.Units, line.Units)))
            .Where(line => line.Commission is not null).ToList();
        return known.Count == 0 ? null : PercentRounding.Percent(known.Sum(line => line.Commission!.Value) / known.Sum(line => line.Sale) * 100m);
    }

    private sealed class RateLine
    {
        public decimal Price { get; init; }
        public decimal Units { get; init; }
        public string? CommissionType { get; init; }
        public string? Commission { get; init; }
        public string? CommissionRate { get; init; }
        public string? Komisyon { get; init; }
    }

    private static (string Field, string Message)? Refusal(string platformCode, StoreCostFiguresCommand command)
    {
        static bool Amount(decimal? value) => value is null || value is >= 0m and <= MaximumAmount && decimal.Round(value.Value, 2) == value;
        static bool Percent(decimal? value) => value is null || value is >= 0m and < 100m && decimal.Round(value.Value, 2) == value;
        if (!Percent(command.CommissionRate)) return ("commissionRate", "Komisyon yüzdesini 0 ile 100 arasında girin; panelin tahmini için boş bırakın.");
        if (!Amount(command.Cargo)) return ("cargo", "Sipariş başına kargoyu ₺ olarak girin; panelin tahmini için boş bırakın.");
        if (!Amount(command.ServiceFee)) return ("serviceFee", "Sipariş başına hizmet bedelini ₺ olarak girin; panelin tahmini için boş bırakın.");
        if (!Percent(command.ServiceFeeRate)) return ("serviceFeeRate", "Hizmet bedeli yüzdesini 0 ile 100 arasında girin; panelin tahmini için boş bırakın.");
        var share = OwnStoreCosts.FeeIsShare(platformCode);
        if (share && command.ServiceFee is not null) return ("serviceFee", "Bu pazaryerinin hizmet bedeli satışın yüzdesidir; tutar yerine yüzde girin.");
        return !share && command.ServiceFeeRate is not null ? ("serviceFeeRate", "Bu pazaryerinin hizmet bedeli sipariş başına tutardır; yüzde yerine ₺ girin.") : null;
    }

    // Each figure the save changed, old → new.
    private static string Changes(OwnStoreCosts before, OwnStoreCosts after)
    {
        var changes = new List<string>();
        void Add(string name, string? old, string? now) { if (old != now) changes.Add($"{name} {old ?? "tahmin"} → {now ?? "tahmin"}"); }
        static string? Percent(decimal? value) => value is { } percent ? string.Create(Turkish, $"%{percent:0.##}") : null;
        static string? Amount(decimal? value) => value is { } amount ? string.Create(Turkish, $"{amount:0.##} ₺") : null;
        static string? Payer(bool? pays) => pays switch { true => "mağazada", false => "mağazada değil", _ => null };
        Add("komisyon", Percent(before.CommissionRate), Percent(after.CommissionRate));
        Add("kargo", Amount(before.Cargo), Amount(after.Cargo));
        Add("hizmet bedeli", Amount(before.ServiceFee), Amount(after.ServiceFee));
        Add("hizmet bedeli yüzdesi", Percent(before.ServiceFeeRate), Percent(after.ServiceFeeRate));
        Add("iade kargosu", Payer(before.PaysReturnCargo), Payer(after.PaysReturnCargo));
        return string.Join("; ", changes);
    }
}
