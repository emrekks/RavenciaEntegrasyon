using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The stock difference control's comparison rule (StockCheckPolicy.Compare) and what the panel would send
// (StockCheckExpectation): no false "difference" while the two numbers are not of the same moment, a difference counts only
// after two reads in a row, and the expected quantity is the composer's (safety stock, whole units, platform cap).
public sealed class StockCheckPolicyTests
{
    private static readonly DateTimeOffset Read1 = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Read2 = Read1.AddHours(4);

    // A read whose order read caught up: an order read started after it and finished.
    private static StockCheckInput Input(decimal marketplace, decimal panel, DateTimeOffset observed) =>
        new(marketplace, observed, panel, ReadsOrders: true, OrderReadAttemptAt: observed.AddMinutes(1), OrderReadSuccessAt: observed.AddMinutes(2));

    private static StockCheckPrevious After(StockCheckOutcome outcome, DateTimeOffset observed) =>
        new(outcome.State, outcome.Direction, outcome.ConsecutiveDifferentReads, outcome.DifferentSince, outcome.State == StockCheckStates.Held ? null : observed);

    [Fact]
    public void A_difference_seen_once_is_only_pending_and_the_second_read_in_the_same_direction_confirms_it()
    {
        var first = StockCheckPolicy.Compare(Input(2, 0, Read1), null);
        Assert.Equal((StockCheckStates.Pending, StockCheckDirections.MarketplaceHigher, 2m, 1), (first.State, first.Direction, first.Difference, first.ConsecutiveDifferentReads));
        Assert.Equal(Read1, first.DifferentSince);

        var second = StockCheckPolicy.Compare(Input(2, 0, Read2), After(first, Read1));
        Assert.Equal((StockCheckStates.Different, 2), (second.State, second.ConsecutiveDifferentReads));
        Assert.Equal(Read1, second.DifferentSince);
    }

    [Fact]
    public void Comparing_the_same_read_again_is_still_one_read()
    {
        var first = StockCheckPolicy.Compare(Input(2, 0, Read1), null);
        var again = StockCheckPolicy.Compare(Input(2, 0, Read1), After(first, Read1));
        Assert.Equal((StockCheckStates.Pending, 1), (again.State, again.ConsecutiveDifferentReads));
    }

    [Fact]
    public void A_direction_change_or_a_match_starts_the_run_of_reads_again()
    {
        var higher = StockCheckPolicy.Compare(Input(5, 3, Read1), null);
        var lower = StockCheckPolicy.Compare(Input(1, 3, Read2), After(higher, Read1));
        Assert.Equal((StockCheckStates.Pending, StockCheckDirections.MarketplaceLower, 1), (lower.State, lower.Direction, lower.ConsecutiveDifferentReads));
        Assert.Equal(Read2, lower.DifferentSince);

        var match = StockCheckPolicy.Compare(Input(3, 3, Read2), After(higher, Read1));
        Assert.Equal((StockCheckStates.Match, (string?)null, 0, (DateTimeOffset?)null), (match.State, match.Direction, match.ConsecutiveDifferentReads, match.DifferentSince));
    }

    [Fact]
    public void A_send_in_flight_holds_the_row_and_neither_breaks_nor_advances_its_run_of_reads()
    {
        var first = StockCheckPolicy.Compare(Input(2, 0, Read1), null);
        var held = StockCheckPolicy.Compare(Input(2, 0, Read2) with { SendInFlight = true }, After(first, Read1));
        Assert.Equal((StockCheckStates.Held, StockCheckReasons.SendInFlight, 1), (held.State, held.Reason, held.ConsecutiveDifferentReads));
        // The held read is not the read the run works from: the next read is the second, not the third.
        var next = StockCheckPolicy.Compare(Input(2, 0, Read2.AddHours(4)), new(held.State, held.Direction, held.ConsecutiveDifferentReads, held.DifferentSince, Read1));
        Assert.Equal((StockCheckStates.Different, 2), (next.State, next.ConsecutiveDifferentReads));
    }

    [Fact]
    public void A_send_applied_after_the_read_holds_the_row()
    {
        var outcome = StockCheckPolicy.Compare(Input(2, 0, Read1) with { LastSentAt = Read1.AddSeconds(1) }, null);
        Assert.Equal((StockCheckStates.Held, StockCheckReasons.SentAfterRead), (outcome.State, outcome.Reason));
        // A send before the read is what the read shows: compared.
        Assert.Equal(StockCheckStates.Pending, StockCheckPolicy.Compare(Input(2, 0, Read1) with { LastSentAt = Read1.AddMinutes(-30) }, null).State);
    }

    [Fact]
    public void A_panel_stock_change_waiting_for_its_send_holds_the_row()
    {
        var outcome = StockCheckPolicy.Compare(Input(2, 0, Read1) with { SendPending = true }, null);
        Assert.Equal((StockCheckStates.Held, StockCheckReasons.SendPending), (outcome.State, outcome.Reason));
    }

    // The marketplace takes a sale off its own stock before the panel reads the order: an order after the read would show
    // the marketplace "higher" though both are right, so it is held.
    [Fact]
    public void An_order_or_cancellation_after_the_read_holds_the_row()
    {
        var order = StockCheckPolicy.Compare(Input(2, 1, Read1) with { LastOrderActivityAt = Read1.AddMinutes(1) }, null);
        Assert.Equal((StockCheckStates.Held, StockCheckReasons.OrderAfterRead), (order.State, order.Reason));
        // Just before the read is within the clock margin: still held.
        Assert.Equal(StockCheckStates.Held, StockCheckPolicy.Compare(Input(2, 1, Read1) with { LastOrderActivityAt = Read1.AddSeconds(-90) }, null).State);
        // Long before the read: both sides have it; compared.
        Assert.Equal(StockCheckStates.Pending, StockCheckPolicy.Compare(Input(2, 1, Read1) with { LastOrderActivityAt = Read1.AddMinutes(-10) }, null).State);
    }

    [Fact]
    public void Without_an_order_read_that_started_after_the_read_the_row_is_held()
    {
        // The last order read started before the read: an order placed meanwhile may be off the marketplace only.
        var pending = StockCheckPolicy.Compare(Input(1, 2, Read1) with { OrderReadAttemptAt = Read1.AddMinutes(-1), OrderReadSuccessAt = Read1.AddSeconds(-10) }, null);
        Assert.Equal((StockCheckStates.Held, StockCheckReasons.OrderReadPending), (pending.State, pending.Reason));
        // Started after the read but not finished yet: still held.
        Assert.Equal(StockCheckStates.Held, StockCheckPolicy.Compare(Input(1, 2, Read1) with { OrderReadAttemptAt = Read1.AddMinutes(1), OrderReadSuccessAt = Read1.AddMinutes(-2) }, null).State);
        // A connection that reads no orders has nothing to wait for.
        Assert.Equal(StockCheckStates.Pending, StockCheckPolicy.Compare(new StockCheckInput(1, Read1, 2), null).State);
    }

    [Fact]
    public void What_cannot_be_compared_is_named_and_never_counted_as_a_difference()
    {
        var noStock = StockCheckPolicy.Compare(new StockCheckInput(null, Read1, 3), null);
        Assert.Equal((StockCheckStates.NotComparable, StockCheckReasons.NoStockInAnswer, (decimal?)null), (noStock.State, noStock.Reason, noStock.Difference));
        Assert.Equal(StockCheckReasons.NoInventory, StockCheckPolicy.Compare(new StockCheckInput(4, Read1, null), null).Reason);
        var fulfilled = StockCheckPolicy.Compare(new StockCheckInput(4, Read1, 0, StockCheckReasons.MarketplaceFulfilled), null);
        Assert.Equal((StockCheckStates.NotComparable, StockCheckReasons.MarketplaceFulfilled), (fulfilled.State, fulfilled.Reason));
    }

    [Fact]
    public void A_listing_closed_for_another_reason_than_its_stock_is_a_passive_difference()
    {
        var outcome = StockCheckPolicy.Compare(Input(4, 0, Read1) with { PassiveListing = true }, null);
        Assert.Equal((StockCheckStates.Pending, StockCheckDirections.Passive), (outcome.State, outcome.Direction));
    }

    // The read itself: an answer without a stock (a marketplace that does not report it), stock kept by the marketplace,
    // Shopify with several locations.
    [Fact]
    public void The_read_names_what_makes_a_listing_incomparable()
    {
        var plain = new RemoteCatalogVariant("V1", "SKU", "869", null, new Dictionary<string, string>(), false, 10, 10, 20, 3, "TRY", "{}");
        Assert.Null(StockCheckService.ReadNote("TRENDYOL", plain, null, 3));
        Assert.Equal(StockCheckReasons.NoStockInAnswer, StockCheckService.ReadNote("TRENDYOL", plain with { StockQuantity = null }, null, null));
        Assert.Equal(StockCheckReasons.MarketplaceFulfilled, StockCheckService.ReadNote("HEPSIBURADA", plain with { FulfilledByMarketplace = true }, null, 3));
        Assert.Equal(StockCheckReasons.MarketplaceFulfilled, StockCheckService.ReadNote("N11", plain, new StockCheckService.LinkCodesView(true), 3));
        var twoLocations = plain with { InventoryLevels = [new("L1", null, 1, "{}"), new("L2", null, 2, "{}")] };
        Assert.Equal(StockCheckReasons.MultiLocation, StockCheckService.ReadNote("SHOPIFY", twoLocations, null, 3));
        Assert.Null(StockCheckService.ReadNote("SHOPIFY", plain with { InventoryLevels = [new("L1", null, 3, "{}")] }, null, 3));
    }

    [Theory]
    // Available less safety stock, whole units, never below 0.
    [InlineData("HEPSIBURADA", 10.7, 2, 8)]
    [InlineData("SHOPIFY", 3, 5, 0)]
    [InlineData("N11", 7, 1, 6)]
    [InlineData("PAZARAMA", 4.9, 0, 4)]
    // Trendyol caps a barcode's stock at 20,000.
    [InlineData("TRENDYOL", 25_000, 0, 20_000)]
    [InlineData("TRENDYOL", 12, 2, 10)]
    public void The_expected_quantity_is_what_the_stock_send_would_put_on_the_marketplace(string platform, double available, double safety, double expected) =>
        Assert.Equal((decimal)expected, StockCheckExpectation.Quantity(platform, (decimal)available, (decimal)safety));

    [Fact]
    public void The_expected_quantity_takes_the_ptt_avm_cap()
    {
        var cap = MarketplaceHub.Infrastructure.Adapters.PttAvm.PttAvmPriceInventoryRules.MaxQuantity;
        Assert.Equal(cap, StockCheckExpectation.Quantity("PTTAVM", cap + 500m, 0));
    }

    [Fact]
    public void The_stock_check_is_a_background_read_on_the_products_lock_and_is_scheduled_for_every_marketplace()
    {
        var priority = JobPriorityPolicy.For(MarketplaceJobTypes.StockCheck, userInitiated: false);
        Assert.Equal(JobPriorityPolicy.Recovery, priority);
        Assert.Equal("arka-plan", DispatcherLanes.LaneFor(MarketplaceJobTypes.StockCheck, priority));
        Assert.Equal("products", MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.StockCheck));
        Assert.Contains(MarketplaceJobTypes.StockCheck, MarketplaceJobTypes.ProcessorJobTypes);
        Assert.DoesNotContain(MarketplaceJobTypes.StockCheck, JobTypeRegistry.WritingJobTypes);
        Assert.True(ScheduledJobProducer.SupportsShopifyPolicy(StockCheckPolicy.ResourceType));
        Assert.True(ScheduledJobProducer.SupportsHepsiburadaScheduledPolicy(StockCheckPolicy.ResourceType));
        Assert.True(ScheduledJobProducer.SupportsN11ScheduledPolicy(StockCheckPolicy.ResourceType));
        Assert.True(ScheduledJobProducer.SupportsPazaramaScheduledPolicy(StockCheckPolicy.ResourceType));
        Assert.True(ScheduledJobProducer.SupportsPttAvmScheduledPolicy(StockCheckPolicy.ResourceType));
        var defaults = ScheduledJobProducer.DefaultPolicies(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()).Single(x => x.ResourceType == StockCheckPolicy.ResourceType);
        Assert.Equal((StockCheckPolicy.DefaultIntervalSeconds, StockCheckPolicy.DefaultJitterSeconds), (defaults.IntervalSeconds, defaults.JitterSeconds));
    }
}
