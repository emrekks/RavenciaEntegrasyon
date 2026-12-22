using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Imports;

public sealed class ShopifyOrderCsvImportService(AppDbContext db, TimeProvider timeProvider) : IShopifyOrderCsvImportService
{
    private const int MaximumBytes = 10 * 1024 * 1024;

    public async Task<ServiceResult<ShopifyOrderCsvImportResult>> ImportAsync(
        Guid tenantId,
        Guid actorUserId,
        Guid? connectionId,
        Stream csv,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var read = await ReadCsvAsync(csv, cancellationToken);
        if (read.Stops) return read.Answer;
        var parsed = read.Value;

        if (parsed.Orders.Count == 0)
            return ServiceResult<ShopifyOrderCsvImportResult>.Fail("SHOPIFY_CSV_NO_ORDERS", "CSV dosyasında sipariş numarası olan bir sipariş satırı bulunamadı.", 422);
        var now = timeProvider.GetUtcNow();

        var connections = await ShopifyConnectionIdsAsync(tenantId, connectionId, cancellationToken);
        if (connections.Stops) return connections.Answer;
        var connectionIds = connections.Value;

        // The order jobs write the same orders: the import takes their per-connection "orders"
        // lock (a short wait, then optimistically), and a write that still collides with a sync
        // is read again and applied once more instead of failing (audit 2026-10-20 S24).
        var locks = new List<MarketplaceSyncExecutionLock>();
        try
        {
            foreach (var lockedConnectionId in connectionIds)
                if (await MarketplaceSyncExecutionLock.AcquireGroupAsync(db, lockedConnectionId, MarketplaceSyncExecutionLock.OrdersGroup, ImportLockWait, timeProvider, cancellationToken) is { } acquired)
                    locks.Add(acquired);

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var tally = await ApplyImportAsync(tenantId, actorUserId, connectionIds, parsed, correlationId, now, cancellationToken);
                    return tally.EveryOrderRefused ? tally.Refusal() : tally.Result(now);
                }
                catch (DbUpdateConcurrencyException) when (attempt < MaximumImportAttempts)
                {
                    db.ChangeTracker.Clear();
                }
            }
        }
        finally
        {
            foreach (var held in locks) await held.DisposeAsync();
        }
    }

    private async Task<ShopifyOrderCsvImportTally> ApplyImportAsync(Guid tenantId, Guid actorUserId, List<Guid> connectionIds, ShopifyOrderCsvParseResult parsed, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tally = new ShopifyOrderCsvImportTally(parsed);
        var orderMatches = await MatchOrdersAsync(tenantId, connectionIds, parsed, tally, cancellationToken);
        var orderIds = orderMatches.Select(match => match.Existing.Id).ToArray();
        var linesByOrder = (await db.OrderLines
                .Where(line => line.TenantId == tenantId && orderIds.Contains(line.OrderId))
                .ToListAsync(cancellationToken))
            .GroupBy(line => line.OrderId)
            .ToDictionary(group => group.Key, group => group.ToList());
        // An order already invoiced keeps the amounts its invoice was cut with and its lines as they are (SKU and name
        // are what a line is matched by); the file only brings its buyer and address details. One whose amounts were
        // never read (all 0) has none to keep: it takes the file's amounts and prices (FileWritesAmounts).
        var invoicedOrderIds = await InvoicedOrderIdsAsync(tenantId, orderIds, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        foreach (var (imported, order) in orderMatches)
        {
            var hasInvoice = invoicedOrderIds.Contains(order.Id);
            var writesAmounts = FileWritesAmounts(order, hasInvoice);
            // Only the cells that would be written for this order can refuse it.
            if (imported.Refusal(money: writesAmounts, identity: !hasInvoice) is { } refusal)
            {
                tally.Refused.Add((imported.OrderNumber, refusal));
                continue;
            }
            tally.Matched++;
            var amounts = writesAmounts ? AmountsOf(imported) : null;
            if (hasInvoice && !writesAmounts) tally.KeptInvoiced++;
            else if (hasInvoice && amounts is { Gross: > 0m }) tally.FilledInvoiced++;
            if (writesAmounts && amounts is null && GivesMoney(imported)) tally.MissingAmounts.Add(imported.OrderNumber);
            var changed = ApplyOrder(order, imported, now, writesAmounts);
            var (linesUpdated, linesUnmatched) = ApplyLines(linesByOrder.GetValueOrDefault(order.Id, []).ToHashSet(), imported.Lines, identity: !hasInvoice, prices: amounts is not null, now);
            tally.UpdatedLines += linesUpdated;
            tally.UnmatchedLines += linesUnmatched;
            if (!changed) continue;
            order.UpdatedAt = now;
            order.BumpVersion();
            tally.Updated++;
        }

        if (tally.Updated == 0 && tally.UpdatedLines == 0 && tally.Refused.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return tally;
        }
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = "SHOPIFY_ORDER_CSV_IMPORT",
            TargetType = "ShopifyOrderCsvImport",
            Reason = tally.AuditReason(),
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return tally;
    }

    // The file's orders found in the panel by their number; one the panel does not have, or has twice, is counted instead.
    private async Task<List<(ShopifyOrderCsvOrder Import, Order Existing)>> MatchOrdersAsync(Guid tenantId, List<Guid> connectionIds, ShopifyOrderCsvParseResult parsed, ShopifyOrderCsvImportTally tally, CancellationToken cancellationToken)
    {
        var orders = await db.Orders
            .Where(order => order.TenantId == tenantId && connectionIds.Contains(order.ConnectionId))
            .ToListAsync(cancellationToken);
        var ordersByNumber = orders
            .GroupBy(order => ShopifyOrderCsvParser.NormalizeOrderNumber(order.OrderNumber), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var orderMatches = new List<(ShopifyOrderCsvOrder Import, Order Existing)>();
        foreach (var imported in parsed.Orders)
        {
            if (!ordersByNumber.TryGetValue(ShopifyOrderCsvParser.NormalizeOrderNumber(imported.OrderNumber), out var matches)) tally.Unmatched.Add(imported);
            else if (matches.Length != 1) tally.Ambiguous.Add(imported.OrderNumber);
            else orderMatches.Add((imported, matches[0]));
        }
        return orderMatches;
    }

    // A stage of the import (StageOutcome): Stop(refusal) ends it with that refusal, StageOutcome.Continue(value) goes on with its value.
    // Only a refusal stops the import: a succeeded result here would end it silently with that answer, so it throws.
    private static StageStop<ServiceResult<ShopifyOrderCsvImportResult>> Stop(ServiceResult<ShopifyOrderCsvImportResult> refusal) => StageOutcome.Stop(refusal.Succeeded
        ? throw new InvalidOperationException("A Shopify CSV import stage stops only with a refusal; it was given a succeeded result. Return StageOutcome.Continue(value) to go on.")
        : refusal);

    // The file read as UTF-8 within 10 MiB and parsed; a file too large, not UTF-8 or refused by the parser stops the import.
    private static async Task<StageOutcome<ServiceResult<ShopifyOrderCsvImportResult>, ShopifyOrderCsvParseResult>> ReadCsvAsync(Stream csv, CancellationToken cancellationToken)
    {
        string contents;
        try
        {
            using var reader = new StreamReader(csv, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
            var buffer = new char[8192];
            var text = new StringBuilder();
            var charLimit = MaximumBytes;
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (count == 0) break;
                if (text.Length + count > charLimit)
                    return Stop(ServiceResult<ShopifyOrderCsvImportResult>.Fail("SHOPIFY_CSV_TOO_LARGE", "Shopify CSV dosyası en fazla 10 MiB olabilir.", 413));
                text.Append(buffer, 0, count);
            }
            contents = text.ToString();
        }
        catch (DecoderFallbackException)
        {
            return Stop(ServiceResult<ShopifyOrderCsvImportResult>.Fail("SHOPIFY_CSV_ENCODING_INVALID", "Dosya UTF-8 CSV biçiminde okunamadı.", 422));
        }

        ShopifyOrderCsvParseResult parsed;
        try { parsed = ShopifyOrderCsvParser.Parse(new StringReader(contents)); }
        catch (FormatException exception)
        {
            return Stop(ServiceResult<ShopifyOrderCsvImportResult>.Fail("SHOPIFY_CSV_INVALID", exception.Message, 422));
        }
        return StageOutcome.Continue(parsed);
    }

    // The tenant's Shopify connections (the chosen one only); none stops the import.
    private async Task<StageOutcome<ServiceResult<ShopifyOrderCsvImportResult>, List<Guid>>> ShopifyConnectionIdsAsync(Guid tenantId, Guid? connectionId, CancellationToken cancellationToken)
    {
        var connectionQuery = db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && connection.PlatformCode == PlatformCodes.Shopify);
        if (connectionId is not null) connectionQuery = connectionQuery.Where(connection => connection.Id == connectionId.Value);
        var connectionIds = await connectionQuery.Select(connection => connection.Id).ToListAsync(cancellationToken);
        if (connectionIds.Count == 0)
            return Stop(ServiceResult<ShopifyOrderCsvImportResult>.Fail(
                connectionId is null ? "SHOPIFY_CONNECTION_NOT_FOUND" : "SHOPIFY_CONNECTION_INVALID",
                connectionId is null ? "Bu işletmeye ait Shopify bağlantısı bulunamadı." : "Seçilen bağlantı bu işletmeye ait bir Shopify bağlantısı değil.",
                connectionId is null ? 404 : 422));
        return StageOutcome.Continue(connectionIds);
    }

    private static readonly TimeSpan ImportLockWait = TimeSpan.FromSeconds(10);
    private const int MaximumImportAttempts = 3;

    // Whether the file writes this order's amounts, currency and unit prices: always while the order has no invoice, and on an
    // invoiced one only when its amounts were never read. To fill only what is empty, invoiced or not: "=> HasNoAmounts(order);".
    private static bool FileWritesAmounts(Order order, bool hasInvoice) => !hasInvoice || HasNoAmounts(order);

    private static bool HasNoAmounts(Order order) => order.GrossAmount == 0m && order.NetAmount == 0m;

    // The orders that already carry an invoice (a live original invoice or an uploaded manual one).
    private async Task<HashSet<Guid>> InvoicedOrderIdsAsync(Guid tenantId, Guid[] orderIds, CancellationToken cancellationToken) =>
        (await db.Invoices.AsNoTracking()
                .Where(invoice => invoice.TenantId == tenantId && orderIds.Contains(invoice.OrderId) && invoice.OriginalInvoiceId == null
                    && invoice.Status != InvoiceStatus.Cancelled && invoice.Status != InvoiceStatus.CancelledLocal)
                .Select(invoice => invoice.OrderId)
                .Concat(db.ShipmentPackages.AsNoTracking()
                    .Where(package => package.TenantId == tenantId && orderIds.Contains(package.OrderId) && package.ManualInvoiceStatus == "UPLOADED")
                    .Select(package => package.OrderId))
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();

    // The order's money in the file is one set, gross = net + discount: without the total or the discount it is unknown, and
    // a missing discount is never 0 (an empty cell does not say that there was none).
    private static (decimal Gross, decimal Discount, decimal Net)? AmountsOf(ShopifyOrderCsvOrder imported) =>
        imported is { Total: { } net, DiscountAmount: { } discount } ? (net + discount, discount, net) : null;

    private static bool GivesMoney(ShopifyOrderCsvOrder imported) =>
        imported.Total is not null || imported.DiscountAmount is not null || imported.Lines.Any(line => line.UnitPrice is not null);

    internal static bool ApplyOrder(Order order, ShopifyOrderCsvOrder imported, DateTimeOffset now, bool writeAmounts = true)
    {
        var changed = false;
        var customerName = imported.BillingAddress.Name ?? imported.ShippingAddress.Name;
        var customerPhone = imported.Phone ?? imported.BillingAddress.Phone ?? imported.ShippingAddress.Phone;
        var amounts = writeAmounts ? AmountsOf(imported) : null;
        var customerJson = ShopifyOrderCsvSnapshotPolicy.ImportCustomer(
            order.CustomerSnapshotJson, customerName, imported.Email, customerPhone,
            imported.FinancialStatus, imported.FulfillmentStatus, imported.PaymentMethod, now);
        // The import marker carries the import time: a file that changes nothing else leaves the
        // order (and its version) as it was.
        if (!ShopifyOrderCsvSnapshotPolicy.SameIgnoringImportTime(customerJson, order.CustomerSnapshotJson)) { OrderSnapshots.Write(order, customer: customerJson, exactText: true); changed = true; }

        var shippingJson = ShopifyOrderCsvSnapshotPolicy.ImportAddress(order.ShipmentAddressSnapshotJson, imported.ShippingAddress);
        if (shippingJson != order.ShipmentAddressSnapshotJson) { OrderSnapshots.Write(order, shipmentAddress: shippingJson, exactText: true); changed = true; }
        var billingJson = ShopifyOrderCsvSnapshotPolicy.ImportAddress(order.InvoiceAddressSnapshotJson, imported.BillingAddress);
        if (billingJson != order.InvoiceAddressSnapshotJson) { OrderSnapshots.Write(order, invoiceAddress: billingJson, exactText: true); changed = true; }

        if (amounts is not { } money) return changed;
        if (!string.IsNullOrWhiteSpace(imported.Currency) && order.Currency != imported.Currency) { order.Currency = imported.Currency; changed = true; }
        if ((order.GrossAmount, order.DiscountAmount, order.NetAmount) != money) { (order.GrossAmount, order.DiscountAmount, order.NetAmount) = money; changed = true; }
        return changed;
    }

    // The file's lines of one matched order onto its order lines; returns how many lines changed and how many found no line.
    // identity: the SKU and name may change (never on an order with an invoice); prices: the unit prices go with the order's
    // amounts, all or none.
    private static (int Updated, int Unmatched) ApplyLines(HashSet<OrderLine> unusedLines, IEnumerable<ShopifyOrderCsvLine> importedLines, bool identity, bool prices, DateTimeOffset now)
    {
        if (!identity && !prices) return (0, 0);
        int updatedLineCount = 0, unmatchedLineCount = 0;
        foreach (var fileLine in importedLines)
        {
            var line = FindLine(unusedLines, fileLine);
            if (line is null) { unmatchedLineCount++; continue; }
            unusedLines.Remove(line);
            var importedLine = new ShopifyOrderCsvLine(identity ? fileLine.Sku : null, identity ? fileLine.Title : line.TitleSnapshot, prices ? fileLine.UnitPrice : null);
            var lineChanged = false;
            if (!string.IsNullOrWhiteSpace(importedLine.Sku) && line.Sku != importedLine.Sku) { line.Sku = importedLine.Sku; lineChanged = true; }
            if (line.TitleSnapshot != importedLine.Title) { line.TitleSnapshot = importedLine.Title; lineChanged = true; }
            if (importedLine.UnitPrice is { } price && line.UnitPrice != price) { line.UnitPrice = price; lineChanged = true; }
            var snapshot = ShopifyOrderCsvSnapshotPolicy.ImportLine(line.SourceSnapshotJson, importedLine, now);
            if (lineChanged || !ShopifyOrderCsvSnapshotPolicy.SameIgnoringImportTime(snapshot, line.SourceSnapshotJson))
            {
                line.SourceSnapshotJson = snapshot;
                line.BumpVersion();
                lineChanged = true;
            }
            if (lineChanged) updatedLineCount++;
        }
        return (updatedLineCount, unmatchedLineCount);
    }

    private static OrderLine? FindLine(HashSet<OrderLine> candidates, ShopifyOrderCsvLine imported)
    {
        var skuMatches = !string.IsNullOrWhiteSpace(imported.Sku)
            ? candidates.Where(line => string.Equals(Normalize(line.Sku), Normalize(imported.Sku), StringComparison.OrdinalIgnoreCase)).ToArray()
            : [];
        if (skuMatches.Length == 1) return skuMatches[0];
        if (skuMatches.Length > 1)
        {
            var exactTitle = skuMatches.Where(line => string.Equals(Normalize(line.TitleSnapshot), Normalize(imported.Title), StringComparison.OrdinalIgnoreCase)).ToArray();
            if (exactTitle.Length > 0) return exactTitle[0];
            return skuMatches.OrderBy(line => Math.Abs(line.UnitPrice - (imported.UnitPrice ?? line.UnitPrice))).First();
        }
        var titleMatches = candidates.Where(line => string.Equals(Normalize(line.TitleSnapshot), Normalize(imported.Title), StringComparison.OrdinalIgnoreCase)).ToArray();
        return titleMatches.Length == 1 ? titleMatches[0] : titleMatches.Length > 1
            ? titleMatches.OrderBy(line => Math.Abs(line.UnitPrice - (imported.UnitPrice ?? line.UnitPrice))).First()
            : null;
    }

    private static string Normalize(string? value) => string.Join(' ', (value ?? "").Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
