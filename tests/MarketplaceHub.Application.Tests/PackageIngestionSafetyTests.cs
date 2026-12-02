using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class PackageIngestionSafetyTests
{
    // Audit S4: a status without a marketplace time is stored at the time it was seen, never earlier than the one held.
    [Fact]
    public void AStatusWithoutAMarketplaceTimeIsStoredAtTheTimeItWasSeen()
    {
        var now = new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);
        var madeUp = now.AddDays(-3).AddSeconds(5);
        var ptt = new MarketplaceHub.Application.RemotePackage("order:PTT-1", null, "Delivered", madeUp, null, null, [], StatusTimeUnknown: true);
        var real = ptt with { StatusTimeUnknown = false };

        Assert.Equal(madeUp, PackageIngestionSafety.StatusTime(real, now.AddDays(-1), now));
        Assert.Equal(now, PackageIngestionSafety.StatusTime(ptt, null, now));
        Assert.Equal(now, PackageIngestionSafety.StatusTime(ptt, madeUp.AddSeconds(-3), now));
        // A clock that steps back does not move the stored time backwards.
        Assert.Equal(now.AddMinutes(1), PackageIngestionSafety.StatusTime(ptt, now.AddMinutes(1), now));
    }

    // Audit 29 Oct S-1: the seen time a PTT AVM package stores names no event; the read that reports the status the
    // package holds names the one its allocations were written under, so a cancellation and a delivery reach the line.
    [Theory]
    [InlineData("Cancelled", 6, 1, 0, 0)]
    [InlineData("Delivered", 5, 0, 1, 1)]
    public void APackageWithoutAStatusTimeProjectsTheEventOfTheReadThatReportsItsStatus(string rawStatus, int step, int cancelled, int shipped, int delivered)
    {
        var lineId = Guid.NewGuid();
        var orderedAt = DateTimeOffset.Parse("2026-10-26T09:00:00Z");
        var package = Package("order:PTT-1", DateTimeOffset.Parse("2026-10-28T14:00:00Z"));
        package.RawStatus = rawStatus;
        var read = new MarketplaceHub.Application.RemotePackage(package.ExternalPackageId, null, rawStatus, orderedAt.AddSeconds(step), null, null, [], StatusTimeUnknown: true);

        var result = PackageLineProjectionPolicy.Recalculate(
            [package],
            [
                Allocation(package, lineId, orderedAt.AddSeconds(2)),
                Allocation(package, lineId, orderedAt.AddSeconds(step), cancelled, shipped, delivered)
            ],
            [read]);

        Assert.Equal(cancelled, result[lineId].CancelledQuantity);
        Assert.Equal(shipped, result[lineId].ShippedQuantity);
        Assert.Equal(delivered, result[lineId].DeliveredQuantity);
    }

    // A read whose status the package refused names an event that was not applied: the lines keep what they hold.
    [Fact]
    public void APackageWithoutAStatusTimeIgnoresAReadOfAStatusItDoesNotHold()
    {
        var lineId = Guid.NewGuid();
        var orderedAt = DateTimeOffset.Parse("2026-10-26T09:00:00Z");
        var package = Package("order:PTT-1", DateTimeOffset.Parse("2026-10-28T14:00:00Z"));
        var read = new MarketplaceHub.Application.RemotePackage(package.ExternalPackageId, null, "Cancelled", orderedAt.AddSeconds(6), null, null, [], StatusTimeUnknown: true);

        var result = PackageLineProjectionPolicy.Recalculate(
            [package],
            [Allocation(package, lineId, orderedAt.AddSeconds(5), shipped: 1, delivered: 1)],
            [read]);

        Assert.Empty(result);
    }

    // Marketplaces that send a status time (Trendyol, Hepsiburada, Shopify, n11, Pazarama) keep the event their
    // stored status time names, whatever the read in hand carries.
    [Fact]
    public void APackageWithAStatusTimeKeepsTheEventItsStatusTimeNames()
    {
        var lineId = Guid.NewGuid();
        var oldAt = DateTimeOffset.Parse("2026-09-09T10:00:00Z");
        var currentAt = DateTimeOffset.Parse("2026-09-09T10:01:00Z");
        var package = Package("package-1", currentAt);
        var olderRead = new MarketplaceHub.Application.RemotePackage(package.ExternalPackageId, null, "Delivered", oldAt, null, null, []);
        IReadOnlyList<PackageLineAllocation> allocations =
        [
            Allocation(package, lineId, oldAt, shipped: 1),
            Allocation(package, lineId, currentAt, shipped: 1, delivered: 1)
        ];

        var withRead = PackageLineProjectionPolicy.Recalculate([package], allocations, [olderRead]);
        var withoutRead = PackageLineProjectionPolicy.Recalculate([package], allocations);

        Assert.Equal(withoutRead[lineId], withRead[lineId]);
        Assert.Equal(1m, withRead[lineId].DeliveredQuantity);
    }

    [Fact]
    public void MissingAllocationsAreRejectedWhenOrderHasLines()
    {
        var accepted = PackageIngestionSafety.TryNormalizeAll(
            new Dictionary<string, decimal> { ["line-1"] = 1m },
            [],
            MarketplaceHub.Domain.ShipmentPackageStatus.Delivered,
            out _);

        Assert.False(accepted);
    }

    [Fact]
    public void ValidAllocationsAreNormalized()
    {
        var accepted = PackageIngestionSafety.TryNormalizeAll(
            new Dictionary<string, decimal> { ["line-1"] = 1m },
            [new("line-1", 1m, 0m, 1m, 1m, 0m)],
            MarketplaceHub.Domain.ShipmentPackageStatus.Delivered,
            out var normalized);

        Assert.True(accepted);
        Assert.Equal(1m, normalized["line-1"].DeliveredQuantity);
    }

    [Fact]
    public void UndeliveredStatusClearsPreviouslyDeliveredQuantity()
    {
        var accepted = PackageIngestionSafety.TryNormalizeAll(
            new Dictionary<string, decimal> { ["line-1"] = 1m },
            [new("line-1", 1m, 0m, 1m, 1m, 0m)],
            ShipmentPackageStatus.Undelivered,
            out var normalized);

        Assert.True(accepted);
        Assert.Equal(1m, normalized["line-1"].ShippedQuantity);
        Assert.Equal(0m, normalized["line-1"].DeliveredQuantity);
    }

    [Fact]
    public void APackageFragmentCanBeValidatedBeforeSiblingPackagesAreLoaded()
    {
        var accepted = PackageIngestionSafety.TryNormalizeAll(
            new Dictionary<string, decimal> { ["line-1"] = 2m },
            [new("line-1", 1m, 0m, 1m, 0m, 0m)],
            MarketplaceHub.Domain.ShipmentPackageStatus.Shipped,
            out var normalized);

        Assert.True(accepted);
        Assert.Equal(1m, normalized["line-1"].ActiveAllocatedQuantity);
        Assert.Equal(1m, normalized["line-1"].ShippedQuantity);
    }

    [Fact]
    public void SplitPackages_SumTheLatestAllocationOfEachCurrentPackage()
    {
        var lineId = Guid.NewGuid();
        var firstAt = DateTimeOffset.Parse("2026-09-09T10:00:00Z");
        var secondAt = DateTimeOffset.Parse("2026-09-09T10:01:00Z");
        var first = Package("package-1", firstAt);
        var second = Package("package-2", secondAt);

        var result = PackageLineProjectionPolicy.Recalculate(
            [first, second],
            [
                Allocation(first, lineId, firstAt, cancelled: 1),
                Allocation(second, lineId, secondAt, cancelled: 1)
            ]);

        Assert.Equal(2m, result[lineId].CancelledQuantity);
    }

    [Fact]
    public void ReplayedAndOutOfOrderAllocations_DoNotChangeTheLatestProjection()
    {
        var lineId = Guid.NewGuid();
        var oldAt = DateTimeOffset.Parse("2026-09-09T10:00:00Z");
        var currentAt = DateTimeOffset.Parse("2026-09-09T10:01:00Z");
        var package = Package("package-1", currentAt);

        var result = PackageLineProjectionPolicy.Recalculate(
            [package],
            [
                Allocation(package, lineId, oldAt, shipped: 1),
                Allocation(package, lineId, currentAt, delivered: 1)
            ]);

        Assert.Equal(0m, result[lineId].ShippedQuantity);
        Assert.Equal(1m, result[lineId].DeliveredQuantity);
    }

    [Fact]
    public void ReplacementPackage_DoesNotDoubleCountTheParentAllocation()
    {
        var lineId = Guid.NewGuid();
        var parentAt = DateTimeOffset.Parse("2026-09-09T10:00:00Z");
        var replacementAt = DateTimeOffset.Parse("2026-09-09T10:01:00Z");
        var parent = Package("parent", parentAt);
        var replacement = Package("replacement", replacementAt, origin: "parent");

        var result = PackageLineProjectionPolicy.Recalculate(
            [parent, replacement],
            [
                Allocation(parent, lineId, parentAt, delivered: 1),
                Allocation(replacement, lineId, replacementAt, delivered: 1)
            ]);

        Assert.Equal(1m, result[lineId].DeliveredQuantity);
    }

    [Fact]
    public void SplitPackageOrder_MergesLineQuantityAcrossCurrentPackages()
    {
        var occurredAt = DateTimeOffset.Parse("2026-09-09T10:00:00Z");
        var line = new RemoteOrderLine("line-1", "SKU-1", "BAR-1", "Ürün", 1, 10, 20, "Delivered");
        var firstPackage = new RemotePackage(
            "package-1",
            null,
            "Delivered",
            occurredAt,
            null,
            null,
            [new RemotePackageAllocation("line-1", 1, 0, 1, 1, 0)]);
        var secondPackage = firstPackage with
        {
            ExternalPackageId = "package-2",
            OccurredAt = occurredAt.AddMinutes(1)
        };
        var first = new RemoteOrder("order-1", "order-1", occurredAt, occurredAt, "TRY", 10, 0, 10, "{}", "{}", "{}", [line], [firstPackage], "{}");
        var second = first with { LastModifiedAt = occurredAt.AddMinutes(1), Packages = [secondPackage] };

        var merged = TrendyolJsonMapper.MergeOrderPackages([first, second], "order-1");

        Assert.NotNull(merged);
        Assert.Equal(2m, Assert.Single(merged!.Lines).Quantity);
        Assert.True(PackageIngestionSafety.TryNormalizeOrder(
            new Dictionary<string, decimal> { ["line-1"] = 2m },
            merged.Packages,
            out var normalized));
        Assert.Equal(2m, normalized["line-1"].ActiveAllocatedQuantity);
    }

    // Scan 2 Dec 2026, SF-1: an order the adapter already merged (n11, Trendyol GetAsync) goes through the merge again
    // on ingestion; a line one package holds was counted again for every other package of that snapshot.
    [Fact]
    public void MergingAnAlreadyMergedMultiPackageOrderAgainKeepsEachLineQuantity()
    {
        var occurredAt = DateTimeOffset.Parse("2026-09-09T10:00:00Z");
        var firstLine = new RemoteOrderLine("line-1", "SKU-1", "BAR-1", "Ürün 1", 1, 10, 20, "Created");
        var secondLine = new RemoteOrderLine("line-2", "SKU-2", "BAR-2", "Ürün 2", 2, 10, 20, "Created");
        var firstPackage = new RemotePackage("package-1", null, "Created", occurredAt, null, null, [new RemotePackageAllocation("line-1", 1, 0, 0, 0, 0)]);
        var secondPackage = new RemotePackage("package-2", null, "Created", occurredAt.AddMinutes(1), null, null, [new RemotePackageAllocation("line-2", 2, 0, 0, 0, 0)]);
        var first = new RemoteOrder("order-1", "order-1", occurredAt, occurredAt, "TRY", 10, 0, 10, "{}", "{}", "{}", [firstLine], [firstPackage], "{}");
        var second = first with { LastModifiedAt = occurredAt.AddMinutes(1), Lines = [secondLine], Packages = [secondPackage] };

        var merged = TrendyolJsonMapper.MergeOrderPackages([first, second], "order-1")!;
        var mergedAgain = TrendyolJsonMapper.MergeOrderPackages([merged], "order-1")!;

        foreach (var order in new[] { merged, mergedAgain })
        {
            Assert.Equal(1m, order.Lines.Single(line => line.ExternalLineId == "line-1").Quantity);
            Assert.Equal(2m, order.Lines.Single(line => line.ExternalLineId == "line-2").Quantity);
        }
        // A fresh snapshot of one package next to the merged order replaces that package and still counts each line once.
        var refreshed = second with { LastModifiedAt = occurredAt.AddMinutes(2), Packages = [secondPackage with { OccurredAt = occurredAt.AddMinutes(2) }] };
        var withRefresh = TrendyolJsonMapper.MergeOrderPackages([merged, refreshed], "order-1")!;
        Assert.Equal(1m, withRefresh.Lines.Single(line => line.ExternalLineId == "line-1").Quantity);
        Assert.Equal(2m, withRefresh.Lines.Single(line => line.ExternalLineId == "line-2").Quantity);
        // A snapshot whose packages allocate nothing still takes the line's own quantity, once.
        var unallocated = first with { Packages = [firstPackage with { Allocations = [] }] };
        Assert.Equal(1m, Assert.Single(TrendyolJsonMapper.MergeOrderPackages([unallocated], "order-1")!.Lines).Quantity);
    }

    [Fact]
    public void SplitPackageOrder_CountsAReplacedPackageOnceInTheTotals()
    {
        var occurredAt = DateTimeOffset.Parse("2026-09-09T10:00:00Z");
        var line = new RemoteOrderLine("line-1", "SKU-1", "BAR-1", "Ürün", 1, 100, 20, "Created");
        var parent = new RemotePackage("parent", null, "UnSupplied", occurredAt, null, null, [new RemotePackageAllocation("line-1", 1, 0, 0, 0, 0)])
        {
            GrossAmount = 100m,
            DiscountAmount = 10m,
            NetAmount = 90m
        };
        var replacement = parent with { ExternalPackageId = "replacement", OriginExternalPackageId = "parent", RawStatus = "Created", OccurredAt = occurredAt.AddMinutes(1) };
        var first = new RemoteOrder("order-1", "order-1", occurredAt, occurredAt, "TRY", 100, 10, 90, "{}", "{}", "{}", [line], [parent], "{}");
        var second = first with { LastModifiedAt = occurredAt.AddMinutes(1), Packages = [replacement] };

        var merged = TrendyolJsonMapper.MergeOrderPackages([first, second], "order-1")!;

        Assert.Equal(2, merged.Packages.Count);
        Assert.Equal(100m, merged.GrossAmount);
        Assert.Equal(10m, merged.DiscountAmount);
        Assert.Equal(90m, merged.NetAmount);
    }

    [Fact]
    public void PackageIdentityGuardRejectsTheSamePackageAcrossDifferentOrders()
    {
        var occurredAt = DateTimeOffset.Parse("2026-09-09T10:00:00Z");
        var package = new RemotePackage("duplicate-package", null, "Delivered", occurredAt, null, null, []);
        var first = new RemoteOrder("order-1", "order-1", occurredAt, occurredAt, "TRY", 0, 0, 0, "{}", "{}", "{}", [], [package], "{}");
        var second = first with { ExternalOrderId = "order-2", OrderNumber = "order-2" };

        var conflict = Assert.Single(OrderPackageIdentityGuard.FindConflicts([first, second]));

        Assert.Equal("duplicate-package", conflict.ExternalPackageId);
        Assert.Equal("order-1", conflict.FirstOrderId);
        Assert.Equal("order-2", conflict.ConflictingOrderId);
    }

    [Fact]
    public void PackageIdentityGuardAllowsSplitPackagesWithinTheSameOrder()
    {
        var occurredAt = DateTimeOffset.Parse("2026-09-09T10:00:00Z");
        var package = new RemotePackage("same-package", null, "Delivered", occurredAt, null, null, []);
        var first = new RemoteOrder("order-1", "order-1", occurredAt, occurredAt, "TRY", 0, 0, 0, "{}", "{}", "{}", [], [package], "{}");
        var replay = first with { LastModifiedAt = occurredAt.AddMinutes(1) };

        Assert.Empty(OrderPackageIdentityGuard.FindConflicts([first, replay]));
    }

    [Fact]
    public void PackageIdentityGuardLetsEveryAwaitingPaymentOrderHoldTrendyolsZeroPlaceholder()
    {
        // Live 6 Nov: every new awaiting-payment order carries package "0" and was dropped as a conflict.
        var occurredAt = DateTimeOffset.Parse("2026-11-06T10:00:00Z");
        var placeholder = new RemotePackage("0", null, "Awaiting", occurredAt, null, null, []);
        var first = new RemoteOrder("11700000007", "11700000007", occurredAt, occurredAt, "TRY", 0, 0, 0, "{}", "{}", "{}", [], [placeholder], "{}");
        var second = first with { ExternalOrderId = "11780000001", OrderNumber = "11780000001" };

        Assert.Empty(OrderPackageIdentityGuard.FindConflicts([first, second]));
    }

    [Fact]
    public void ShipmentPackageNumberIsUniquePerStoreExceptTrendyolsZeroPlaceholder()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=package-model-only;Username=none;Password=none")
            .Options;
        using var db = new AppDbContext(options);
        var package = db.Model.FindEntityType(typeof(ShipmentPackage))!;
        var index = Assert.Single(package.GetIndexes(), candidate => candidate.IsUnique
            && candidate.Properties.Select(property => property.Name).SequenceEqual(new[] { nameof(ShipmentPackage.TenantId), nameof(ShipmentPackage.ConnectionId), nameof(ShipmentPackage.ExternalPackageId) }));

        Assert.Equal("\"ExternalPackageId\" <> '0'", index.GetFilter());
    }

    private static ShipmentPackage Package(string externalId, DateTimeOffset occurredAt, string? origin = null) => new()
    {
        Id = Guid.NewGuid(),
        ExternalPackageId = externalId,
        OriginExternalPackageId = origin,
        StatusOccurredAt = occurredAt,
        Status = ShipmentPackageStatus.Delivered,
        RawStatus = "Delivered"
    };

    private static PackageLineAllocation Allocation(ShipmentPackage package, Guid lineId, DateTimeOffset occurredAt, decimal cancelled = 0, decimal shipped = 0, decimal delivered = 0) => new()
    {
        Id = Guid.NewGuid(),
        PackageId = package.Id,
        OrderLineId = lineId,
        SourceEventId = PackageIngestionSafety.EventId(package.ExternalPackageId, occurredAt),
        CancelledQuantity = cancelled,
        ShippedQuantity = shipped,
        DeliveredQuantity = delivered
    };
}
