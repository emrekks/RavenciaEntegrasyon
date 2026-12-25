using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Jobs.Handlers;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a marketplace's own finance records charged one order, net and VAT included, as a cost to the seller. Null: the
// records do not say it (missing, incomplete or not provable), so the tariff's estimate stays, labelled as one.
// ReturnCargo: the cargo covers the way back too.
internal sealed record ReportOrderCharges(decimal? Cargo, decimal? ServiceFee, decimal? Stoppage, bool ReturnCargo)
{
    public static readonly ReportOrderCharges None = new(null, null, null, false);

    // A fully returned order pays its cargo both ways: with only the way out billed the record is short of it.
    public decimal? CargoOf(bool fullyReturned) => fullyReturned && !ReturnCargo ? null : Cargo;
}

// The real cargo, service fee and withholding tax of the Hepsiburada, n11 and Pazarama orders, from the same finance
// records as their real commission (ReportMarketplaceCommissions).
internal static class ReportMarketplaceCharges
{
    private const string HepsiburadaPaymentFee = "PaymentServiceCostReflection";
    private const string HepsiburadaStoppage = "Stoppage";
    private static readonly HashSet<string> HepsiburadaCargoCharges = new(StringComparer.OrdinalIgnoreCase) { "ShipmentCostSharingExpense", "DropShipmentCostSharingExpense" };
    // The service fee types the finance read files under OTHER.
    private static readonly HashSet<string> HepsiburadaOtherFees = new(StringComparer.OrdinalIgnoreCase) { HepsiburadaPaymentFee, "PaymentServiceCostReflectionRefund", "ReturnProcessingFeeExpense" };

    public static string SourceLabel(string platformCode) => $"{PlatformProfile.TryOf(platformCode)?.DisplayName ?? "Pazaryeri"} finans kaydından";

    public static Dictionary<Guid, ReportOrderCharges> ByOrder(IReadOnlyList<ReportMarketplaceCommissions.Order> orders, IReadOnlyList<ReportMarketplaceCommissions.Record> records)
    {
        var result = new Dictionary<Guid, ReportOrderCharges>();
        foreach (var (order, own) in ReportMarketplaceCommissions.OwnRecords(orders, records))
        {
            // Each reads its own marketplace's records only; an order's records are all of one.
            ReportOrderCharges[] charges = [Hepsiburada(own, order.Packages), N11(own, order.ActiveLines), Pazarama(own)];
            if (charges.FirstOrDefault(charge => charge != ReportOrderCharges.None) is { } charged) result[order.Id] = charged;
        }
        return result;
    }

    // Hepsiburada: each kind net of its refunds (an expense is debt, an income credit), once every current package has the
    // kind's own charge. A return's cargo is billed as a second shipment charge or under a type of its own.
    private static ReportOrderCharges Hepsiburada(IReadOnlyList<ReportMarketplaceCommissions.Record> own, IReadOnlyCollection<string> packages)
    {
        var records = own.Where(record => record.Source == HepsiburadaFinanceSyncJobHandler.Source && record.TransactionType is not null).DistinctBy(record => record.ExternalId).ToList();
        decimal? Net(Func<ReportMarketplaceCommissions.Record, bool> kind, Func<string, bool> charge)
        {
            var of = records.Where(kind).ToList();
            var charges = of.Where(record => charge(record.TransactionType!)).ToList();
            // Another currency's amount cannot be added up in lira.
            if (charges.Count == 0 || of.Any(record => record.Currency is { } currency && !string.Equals(currency.Trim(), PayoutBuilder.Lira, StringComparison.OrdinalIgnoreCase))) return null;
            var billed = charges.Select(record => record.PackageNumber).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (billed.Count > 0 && packages.Any(package => !billed.Contains(package))) return null;
            return MoneyRounding.Round(of.Sum(record => record.Debt - record.Credit));
        }
        bool Is(ReportMarketplaceCommissions.Record record, string category) => HepsiburadaFinanceSyncJobHandler.Category(record.TransactionType) == category;
        var shipments = records.Count(record => HepsiburadaCargoCharges.Contains(record.TransactionType!));
        return new(
            Net(record => Is(record, MarketplaceFinanceCategories.Cargo), HepsiburadaCargoCharges.Contains),
            Net(record => Is(record, MarketplaceFinanceCategories.ServiceFee) || HepsiburadaOtherFees.Contains(record.TransactionType!), type => Same(type, HepsiburadaPaymentFee)),
            Net(record => Is(record, MarketplaceFinanceCategories.Stoppage) || Same(record.TransactionType!, "StoppageRefund"), type => Same(type, HepsiburadaStoppage)),
            shipments > Math.Max(1, packages.Count) || records.Any(record => Same(record.TransactionType!, "ReturnShipmentCostSharingExpense")));
    }

    // n11: the settlement lines' own fields, once n11 settled every item of the order. The cargo is taken only when each
    // line proves it (settlementAmount = paymentAmount - deductionAmount - cargoPrice): 0 is n11 not saying it, never a
    // free parcel. The fees (serviceFee and adFee, the pazaryeri and pazarlama fees, with their VAT) are taken only
    // without a return line, whose signs are not known. n11 names no withholding amount: it stays estimated.
    private static ReportOrderCharges N11(IReadOnlyList<ReportMarketplaceCommissions.Record> own, int activeLines)
    {
        var lines = own.Where(record => record.Source == N11SettlementSyncJobHandler.Source).ToList();
        if (lines.Count == 0 || !ReportMarketplaceCommissions.N11Settled(lines, activeLines)) return ReportOrderCharges.None;
        decimal cargo = 0m, fees = 0m;
        bool cargoKnown = true, feesKnown = true, returnCargo = false;
        foreach (var line in lines)
        {
            var fields = Fields(line.RawJson);
            var back = line.Category == MarketplaceFinanceCategories.Return;
            if (Read(fields, "cargoPrice") is { } price && Read(fields, "settlementAmount") is { } settled && Read(fields, "paymentAmount") is { } paid
                && Read(fields, "deductionAmount") is { } deducted && Math.Abs(paid - deducted - price - settled) <= 0.02m)
            {
                cargo += price;
                returnCargo |= back && price > 0m;
            }
            else cargoKnown = false;
            if (!back && Read(fields, "serviceFee") is { } service && Read(fields, "serviceFeeVat") is { } serviceVat)
                fees += service + serviceVat + (Read(fields, "adFee") ?? 0m) + (Read(fields, "adFeeVat") ?? 0m);
            else feesKnown = false;
        }
        return new(cargoKnown && cargo > 0m ? MoneyRounding.Round(cargo) : null, feesKnown && fees > 0m ? MoneyRounding.Round(fees) : null, null, returnCargo);
    }

    // Pazarama: the sale movements' own amounts, taken only when each adds up to its allowance (799 - 115.05 - 8.28 - 7.26
    // - 112.33 = 556.08); an amount of 0 is one Pazarama left out. A refund names its cargo debt without saying which ways
    // it covers, so an order with one keeps the cargo estimate; its withholding tax comes back.
    private static ReportOrderCharges Pazarama(IReadOnlyList<ReportMarketplaceCommissions.Record> own)
    {
        var records = own.Where(record => record.Source == PazaramaFinanceSyncJobHandler.Source).ToList();
        if (records.Count == 0 || records.Any(record => record.CommissionAmount is null)) return ReportOrderCharges.None;
        decimal cargo = 0m, fee = 0m, stoppage = 0m;
        bool refunded = false, sold = false;
        foreach (var record in records)
        {
            if (Movement(record.RawJson) is not { } movement) return ReportOrderCharges.None;
            if (movement.Amount < 0m)
            {
                if (movement.IntegrationAmount != 0m) return ReportOrderCharges.None;
                refunded = true;
                stoppage -= Math.Abs(movement.Stoppage);
                continue;
            }
            var taken = Math.Abs(movement.Commission ?? 0m) + Math.Abs(movement.IntegrationAmount) + Math.Abs(movement.Stoppage) + Math.Abs(movement.CargoDebt);
            if (Math.Abs(movement.Amount - taken - movement.Allowance) > 0.02m || movement.CargoDebt == 0m || movement.IntegrationAmount == 0m || movement.Stoppage == 0m) return ReportOrderCharges.None;
            sold = true;
            cargo += Math.Abs(movement.CargoDebt);
            fee += Math.Abs(movement.IntegrationAmount);
            stoppage += Math.Abs(movement.Stoppage);
        }
        return sold ? new(refunded ? null : MoneyRounding.Round(cargo), MoneyRounding.Round(fee), MoneyRounding.Round(stoppage), false) : ReportOrderCharges.None;
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string?> Fields(string? rawJson)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(rawJson) ? "{}" : rawJson);
            return document.RootElement.ValueKind != JsonValueKind.Object ? []
                : document.RootElement.EnumerateObject().ToDictionary(field => field.Name, field => (string?)field.Value.ToString(), StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static decimal? Read(Dictionary<string, string?> fields, string name) => fields.TryGetValue(name, out var value) ? RemoteJson.ParseDecimal(value) : null;

    private static RemoteFinanceTransaction? Movement(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;
        try
        {
            return JsonSerializer.Deserialize<RemoteFinanceTransaction>(rawJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
