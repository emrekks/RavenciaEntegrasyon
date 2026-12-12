using System.Linq.Expressions;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.InvoiceLabelPolicy;
using static MarketplaceHub.Infrastructure.Persistence.OrderSnapshotReader;
using static MarketplaceHub.Infrastructure.Persistence.SalesResults;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class OrderQueryService
{
    internal IQueryable<Order> CurrentManualShopifyOrderStatuses(Guid tenantId) => db.Orders.AsNoTracking().Where(HasCurrentManualShopifyStatus(tenantId));

    // A Shopify order of the tenant whose current status was set in the panel (O13). The tenant's Shopify stores are one
    // uncorrelated list, which PostgreSQL reads once per query (a hashed subplan); the store lookup per order it replaced
    // ran once for every order of every tab (live 12 Nov 2026: ~4,500 store-table scans per order summary count).
    private Expression<Func<Order, bool>> HasCurrentManualShopifyStatus(Guid tenantId)
    {
        var shopifyConnectionIds = db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && connection.PlatformCode == PlatformCodes.Shopify)
            .Select(connection => connection.Id);
        return order => order.TenantId == tenantId
            && shopifyConnectionIds.Contains(order.ConnectionId)
            && db.OrderStatusHistory.Any(history => history.TenantId == order.TenantId
                && history.OrderId == order.Id
                && history.RawStatus.StartsWith("MANUAL_SHOPIFY_STATUS:")
                && history.CanonicalStatus == order.DerivedStatus
                && history.OccurredAt >= order.LastRemoteModifiedAt);
    }

    // "Unpackaged" means no live package: a package the panel unpacked (UNPACKED_BY_PANEL, history
    // only) or a cancelled one leaves the order unpackaged again, so it is back in Yeni (O14).
    private IQueryable<Order> HepsiburadaUnpackagedNewOrders(Guid tenantId)
    {
        var verificationCutoff = OpenOrderLifecyclePolicy.HepsiburadaUnpackagedOrderVerificationCutoff(timeProvider.GetUtcNow());
        return db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId
                && order.DerivedStatus == "NEW"
                && order.OrderedAt >= verificationCutoff
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId
                    && connection.Id == order.ConnectionId
                    && connection.PlatformCode == PlatformCodes.Hepsiburada
                    && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))
                && !CurrentShipmentPackages().Any(package => package.TenantId == tenantId && package.OrderId == order.Id && package.Status != ShipmentPackageStatus.Cancelled));
    }

    internal IQueryable<Order> HepsiburadaUnpackagedOnHoldOrders(Guid tenantId)
    {
        var verificationCutoff = OpenOrderLifecyclePolicy.HepsiburadaUnpackagedOrderVerificationCutoff(timeProvider.GetUtcNow());
        return db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId
                && order.DerivedStatus == "ON_HOLD"
                && order.OrderedAt >= verificationCutoff
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId
                    && connection.Id == order.ConnectionId
                    && connection.PlatformCode == PlatformCodes.Hepsiburada
                    && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))
                && !CurrentShipmentPackages().Any(package => package.TenantId == tenantId && package.OrderId == order.Id && package.Status != ShipmentPackageStatus.Cancelled));
    }

    internal IQueryable<Order> HepsiburadaUnpackagedDeliveredOrders(Guid tenantId)
    {
        var verificationCutoff = OpenOrderLifecyclePolicy.HepsiburadaUnpackagedOrderVerificationCutoff(timeProvider.GetUtcNow());
        return db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId
                && order.DerivedStatus == "DELIVERED"
                && order.OrderedAt >= verificationCutoff
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId
                    && connection.Id == order.ConnectionId
                    && connection.PlatformCode == PlatformCodes.Hepsiburada
                    && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))
                && !CurrentShipmentPackages().Any(package => package.TenantId == tenantId && package.OrderId == order.Id && package.Status != ShipmentPackageStatus.Cancelled));
    }

    internal IQueryable<Order> ExcludeStaleUnpackagedHepsiburadaOrders(IQueryable<Order> query, Guid tenantId, bool keepManualResends = false)
    {
        return query.ExcludeStaleUnpackaged(db, tenantId, timeProvider.GetUtcNow(), keepManualResends);
    }

    internal static bool SearchesCustomerSnapshot(string term) => TurkishSearchText.Bounded(term).Any(char.IsLetter);

    internal const string LikeEscape = "\\";

    // "%term%" for ILIKE as typed, and Turkish-folded for a TurkishSearchText.Folded column, with the LIKE
    // wildcards of the term escaped (a "%" in the term is a percent sign).
    internal static (string AsTyped, string Folded) SearchPatterns(string term) =>
        ("%" + TurkishSearchText.EscapeLike(TurkishSearchText.Bounded(term)) + "%", TurkishSearchText.LikePattern(term));

    // A PostgreSQL (and .NET) regular expression, matched case-sensitively (~), that finds the term in a
    // customer snapshot value whose key is not an e-mail field ("email", "customerEmail", ...): a list
    // search matches names and places, never e-mail addresses. The term is folded the panel's way
    // (TurkishSearchText.Key) and each of its letters matches every letter that folds to it, written
    // as itself or as the JSON \uXXXX escape the stored snapshots use for every non-ASCII letter
    // (ReturnSearchText.JsonSearchPattern): "çağlayan" finds "ÇAĞLAYAN" stored escaped ("\u00C7A\u011ELAYAN"),
    // "istanbul" finds "İSTANBUL", "ışık" finds "IŞIK". Null when the term cannot match a snapshot.
    internal static string? CustomerSnapshotSearchPattern(string term) =>
        CustomerSnapshotSearchNeedle(term) is { } needle
            ? "\"(?![A-Za-z0-9_]*[Mm][Aa][Ii][Ll]\")[A-Za-z0-9_]*\"\\s*:\\s*\"" + ReturnSearchText.JsonValuePrefix + needle
            : null;

    // The term alone, anywhere in the snapshot: a looser match the database checks first, so the keyed pattern (its
    // look-ahead is what costs) runs only on the few snapshots that hold the term at all (live, 7 Dec 2026: 79 ms
    // instead of 520 ms over 2 536 orders; the old pattern took 202 ms and found nothing escaped).
    internal static string? CustomerSnapshotSearchNeedle(string term) => ReturnSearchText.JsonSearchPattern(ReturnSearchText.Needle(term));
}
