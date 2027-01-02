using Xunit;

namespace MarketplaceHub.Application.Tests;

// Hourly checking (plan of 5 Dec 2026, phase S1): the pure rules of a sub-daily schedule and of an hourly cycle (K2, K3, K5,
// K6, K7, PTT AVM's refusal). Made-up values.
public sealed class HourlyReconcilePolicyTests
{
    private static readonly TimeSpan Istanbul = TimeSpan.FromHours(3);
    private static DateTimeOffset Local(int day, int hour, int minute) => new(2030, 1, day, hour, minute, 0, Istanbul);

    private static NightlyDiffChoice Different(string fields = ",STOCK,") => new(Guid.NewGuid(), NightlyReadKinds.Different, fields, null);
    private static readonly HourlyFacts Confirmed = new(InFlight: false, NotReflectedStreak: 0, OrderSyncFresh: true, OrderActivity: false, SeenBefore: true);

    // ---- Frequency and slots ----

    [Fact]
    public void Frequencies_KeepTheOldOnes_AndAddTheSubDailyOnes()
    {
        Assert.Equal(["OFF", "DAILY", "WEEKLY", "HOURLY", "EVERY_2_HOURS", "EVERY_4_HOURS"], FullStockReconcilePolicy.Frequencies);
        Assert.Equal((1, 2, 4), (FullStockReconcilePolicy.IntervalHours("HOURLY"), FullStockReconcilePolicy.IntervalHours("EVERY_2_HOURS"), FullStockReconcilePolicy.IntervalHours("EVERY_4_HOURS")));
        Assert.Null(FullStockReconcilePolicy.IntervalHours(FullStockReconcilePolicy.Daily));
        Assert.False(FullStockReconcilePolicy.SubDaily(FullStockReconcilePolicy.Weekly));
    }

    // Hourly at :05: the slot is this hour's :05 once it has come, else the previous hour's (within half an hour).
    [Fact]
    public void Hourly_SlotIsEveryHourAtTheMinute_OnceEach()
    {
        var slot = FullStockReconcilePolicy.DueSlot("HOURLY", 0, 1, null, Local(5, 14, 7), 5);
        Assert.Equal(Local(5, 14, 5).ToUniversalTime(), slot);
        Assert.Null(FullStockReconcilePolicy.DueSlot("HOURLY", 0, 1, slot, Local(5, 14, 30), 5));
        Assert.Equal(Local(5, 15, 5).ToUniversalTime(), FullStockReconcilePolicy.DueSlot("HOURLY", 0, 1, slot, Local(5, 15, 6), 5));
        // Missed by more than half the interval: not started late.
        Assert.Null(FullStockReconcilePolicy.DueSlot("HOURLY", 0, 1, null, Local(5, 15, 4), 5));
        Assert.Null(FullStockReconcilePolicy.DueSlot("HOURLY", 0, 1, null, Local(5, 14, 36), 5));
    }

    // Every 4 hours anchored on the schedule's hour 1: 01, 05, 09, 13, 17, 21 (Istanbul); the one at 01 is the deep run.
    [Fact]
    public void EveryFourHours_AnchorsOnTheSchedulesHour_AndTheSlotAtThatHourIsTheDeepRun()
    {
        Assert.Equal(Local(5, 13, 45).ToUniversalTime(), FullStockReconcilePolicy.DueSlot("EVERY_4_HOURS", 1, 1, null, Local(5, 14, 0), 45));
        Assert.Null(FullStockReconcilePolicy.DueSlot("EVERY_4_HOURS", 1, 1, null, Local(5, 16, 0), 45));
        Assert.Equal(Local(5, 1, 45).ToUniversalTime(), FullStockReconcilePolicy.DueSlot("EVERY_4_HOURS", 1, 1, null, Local(5, 2, 30), 45));
        // The day's last slot, before midnight.
        Assert.Equal(Local(4, 21, 45).ToUniversalTime(), FullStockReconcilePolicy.DueSlot("EVERY_4_HOURS", 1, 1, null, Local(4, 23, 0), 45));
        // Past midnight: 23:45 of the day before (03, 07, 11, 15, 19, 23), once.
        Assert.Equal(Local(4, 23, 45).ToUniversalTime(), FullStockReconcilePolicy.DueSlot("EVERY_4_HOURS", 3, 1, null, Local(5, 0, 30), 45));
        Assert.Null(FullStockReconcilePolicy.DueSlot("EVERY_4_HOURS", 3, 1, Local(4, 23, 45), Local(5, 0, 30), 45));
        // The deep slot keeps the daily grace (it may wait for an open cycle); an hourly slot only half its interval.
        Assert.Equal(Local(5, 1, 45).ToUniversalTime(), FullStockReconcilePolicy.DueSlot("EVERY_4_HOURS", 1, 1, null, Local(5, 3, 30), 45));
        Assert.Null(FullStockReconcilePolicy.DueSlot("EVERY_4_HOURS", 1, 1, null, Local(5, 16, 0), 45));
        Assert.Null(FullStockReconcileCycles.ForSlot("EVERY_4_HOURS", 1, Local(5, 1, 45)));
        Assert.Equal(FullStockReconcileCycles.Hourly, FullStockReconcileCycles.ForSlot("EVERY_4_HOURS", 1, Local(5, 13, 45)));
        Assert.Equal(Local(5, 12, 15).ToUniversalTime(), FullStockReconcilePolicy.DueSlot("EVERY_2_HOURS", 0, 1, null, Local(5, 13, 0), 15));
    }

    // L31-6: the day's deep run of an hourly schedule keeps the daily two hours of grace although the next hour's slot has come: a
    // worker down at that hour still starts it, once, before the hourly slot. A schedule saved then starts neither of them.
    [Fact]
    public void Hourly_TheDeepRunMissedForAnHour_StillStartsWithinTheDailyGrace()
    {
        var (deep, hourly) = (Local(5, 2, 10).ToUniversalTime(), Local(5, 3, 10).ToUniversalTime());
        Assert.Equal(deep, FullStockReconcilePolicy.DueSlot("HOURLY", 2, 1, Local(5, 1, 10), Local(5, 3, 20), 10));
        Assert.Null(FullStockReconcileCycles.ForSlot("HOURLY", 2, deep));
        Assert.Equal(hourly, FullStockReconcilePolicy.DueSlot("HOURLY", 2, 1, deep, Local(5, 3, 20), 10));
        Assert.Null(FullStockReconcilePolicy.DueSlot("HOURLY", 2, 1, hourly, Local(5, 3, 20), 10));
        Assert.Equal(deep, FullStockReconcilePolicy.DueSlot("HOURLY", 2, 1, Local(5, 1, 10), Local(5, 4, 9), 10));
        Assert.Equal(Local(5, 4, 10).ToUniversalTime(), FullStockReconcilePolicy.DueSlot("HOURLY", 2, 1, Local(5, 1, 10), Local(5, 4, 11), 10));

        Assert.Equal(hourly, FullStockReconcilePolicy.NewestPassedSlot("HOURLY", 2, 1, Local(5, 3, 20), 10));
        Assert.Equal(deep, FullStockReconcilePolicy.NewestPassedSlot("HOURLY", 2, 1, Local(5, 3, 50), 10));
        Assert.Null(FullStockReconcilePolicy.NewestPassedSlot("HOURLY", 2, 1, Local(5, 5, 50), 10));
        Assert.Equal(deep, FullStockReconcilePolicy.NewestPassedSlot(FullStockReconcilePolicy.Daily, 2, 1, Local(5, 3, 20), 10));
    }

    // A DAILY or WEEKLY slot is always the deep run (its behaviour is unchanged).
    [Fact]
    public void DailyAndWeekly_AreAlwaysTheDeepRun()
    {
        Assert.Null(FullStockReconcileCycles.ForSlot(FullStockReconcilePolicy.Daily, 1, Local(5, 13, 10)));
        Assert.Null(FullStockReconcileCycles.ForSlot(FullStockReconcilePolicy.Weekly, 1, Local(5, 13, 10)));
        Assert.Equal(Local(5, 1, 10).ToUniversalTime(), FullStockReconcilePolicy.DueSlot(FullStockReconcilePolicy.Daily, 1, 1, null, Local(5, 2, 0), 10));
    }

    // The hourly cycles' own method: SHADOW or DIFF only (the deep run's FULL is not one of them).
    [Fact]
    public void CycleMode_IsShadowOrDiff_ShadowByDefault()
    {
        Assert.Equal(FullStockReconcileModes.Shadow, FullStockReconcileModes.DefaultCycle);
        Assert.Equal(FullStockReconcileModes.Diff, FullStockReconcileModes.ParseCycle(" diff "));
        Assert.Equal(FullStockReconcileModes.Shadow, FullStockReconcileModes.ParseCycle("SHADOW"));
        Assert.Null(FullStockReconcileModes.ParseCycle(FullStockReconcileModes.Full));
        Assert.Null(FullStockReconcileModes.ParseCycle(null));
        Assert.Null(FullStockReconcilePolicy.SubDailyRefusal("TRENDYOL", FullStockReconcilePolicy.Daily, null));
    }

    // PTT AVM cannot be read: no sub-daily frequency there; cycles cannot run FULL; DAILY stays free everywhere.
    [Fact]
    public void SubDaily_RefusedOnPttAvmAndWithFull_InPlainTurkish()
    {
        Assert.Equal(FullStockReconcilePolicy.SubDailyPttAvmRefused, FullStockReconcilePolicy.SubDailyRefusal("PTTAVM", "HOURLY", FullStockReconcileModes.Shadow));
        Assert.Equal(FullStockReconcilePolicy.SubDailyPttAvmRefused, FullStockReconcilePolicy.SubDailyRefusal("pttavm", "EVERY_4_HOURS", FullStockReconcileModes.Full));
        Assert.Contains("PttAVM stoğu okutmadığı", FullStockReconcilePolicy.SubDailyPttAvmRefused, StringComparison.Ordinal);
        Assert.Equal(FullStockReconcilePolicy.SubDailyFullRefused, FullStockReconcilePolicy.SubDailyRefusal("TRENDYOL", "HOURLY", FullStockReconcileModes.Full));
        Assert.Null(FullStockReconcilePolicy.SubDailyRefusal("TRENDYOL", "HOURLY", FullStockReconcileModes.Diff));
        Assert.Null(FullStockReconcilePolicy.SubDailyRefusal("HEPSIBURADA", "EVERY_4_HOURS", FullStockReconcileModes.Shadow));
        Assert.Null(FullStockReconcilePolicy.SubDailyRefusal("PTTAVM", FullStockReconcilePolicy.Daily, FullStockReconcileModes.Full));
    }

    // ---- K2: stock direction ----

    [Fact]
    public void K2_MarketAbovePanel_GoesNow_WhateverTheOrders()
    {
        var unsure = new HourlyFacts(false, 0, OrderSyncFresh: false, OrderActivity: true, SeenBefore: false);
        Assert.Equal(HourlyDecisions.Send, HourlyReconcilePolicy.Decide(Different(), panelStock: 3, marketStock: 5, unsure));
    }

    [Fact]
    public void K2_MarketBelowPanel_GoesOnlyWhenFresh_Quiet_AndSeenBefore()
    {
        Assert.Equal(HourlyDecisions.Send, HourlyReconcilePolicy.Decide(Different(), 5, 3, Confirmed));
        // Stale order sync.
        Assert.Equal(HourlyDecisions.WaitConfirmation, HourlyReconcilePolicy.Decide(Different(), 5, 3, Confirmed with { OrderSyncFresh = false }));
        // An order, cancellation or return inside the margin.
        Assert.Equal(HourlyDecisions.WaitConfirmation, HourlyReconcilePolicy.Decide(Different(), 5, 3, Confirmed with { OrderActivity = true }));
        // First sighting.
        Assert.Equal(HourlyDecisions.WaitConfirmation, HourlyReconcilePolicy.Decide(Different(), 5, 3, Confirmed with { SeenBefore = false }));
        // With a price difference too, the line still waits: never its price alone.
        Assert.Equal(HourlyDecisions.WaitConfirmation, HourlyReconcilePolicy.Decide(Different(",STOCK,SALE_PRICE,"), 5, 3, Confirmed with { SeenBefore = false }));
        // A stock difference whose marketplace side is unknown waits.
        Assert.Equal(HourlyDecisions.WaitConfirmation, HourlyReconcilePolicy.Decide(Different(), 5, null, Confirmed));
    }

    [Fact]
    public void K2_SeenBefore_NeedsTheSamePanelAndMarketStockInThePreviousCycle()
    {
        var previous = new HourlyHistoryLine(HourlyDecisions.WaitConfirmation, 5, 3, 500, 600);
        Assert.True(HourlyReconcilePolicy.SeenBefore(previous, 5, 3));
        Assert.False(HourlyReconcilePolicy.SeenBefore(previous, 5, 2));
        Assert.False(HourlyReconcilePolicy.SeenBefore(previous, 6, 3));
        Assert.False(HourlyReconcilePolicy.SeenBefore(null, 5, 3));
        Assert.False(HourlyReconcilePolicy.SeenBefore(previous with { MarketStock = null }, 5, 3));
    }

    [Fact]
    public void K2_OrderSyncFresh_ReadAfterTheReadEnded_OrHealthyNotifications()
    {
        var read = Local(5, 14, 5);
        var end = read.AddSeconds(10);
        var now = read.AddMinutes(4);
        Assert.True(HourlyReconcilePolicy.OrderSyncFresh(true, end, read.AddMinutes(1), read.AddMinutes(2), now, false, false));
        // The last order read began before this read: stale.
        Assert.False(HourlyReconcilePolicy.OrderSyncFresh(true, end, read.AddMinutes(-1), read.AddMinutes(1), now, false, false));
        // Begun after but not finished.
        Assert.False(HourlyReconcilePolicy.OrderSyncFresh(true, end, read.AddMinutes(2), read.AddMinutes(-5), now, false, false));
        // Healthy notifications cover it once their grace has passed and none waits.
        Assert.True(HourlyReconcilePolicy.OrderSyncFresh(true, end, null, null, now, true, false));
        Assert.False(HourlyReconcilePolicy.OrderSyncFresh(true, end, null, null, now, true, true));
        Assert.False(HourlyReconcilePolicy.OrderSyncFresh(true, end, null, null, read.AddMinutes(1), true, false));
        // The grace runs from the read's end, not its start: two minutes after the start of a read that took 10 s is not enough.
        Assert.False(HourlyReconcilePolicy.OrderSyncFresh(true, end, null, null, read.AddMinutes(2), true, false));
        Assert.True(HourlyReconcilePolicy.OrderSyncFresh(true, end, null, null, end.AddMinutes(2), true, false));
        // A connection that reads no orders is never fresh.
        Assert.False(HourlyReconcilePolicy.OrderSyncFresh(false, end, read.AddMinutes(1), read.AddMinutes(2), now, true, false));
    }

    // A long read (Hepsiburada, minutes): an order read that began and ended inside it may have missed an order placed later
    // in the read, so it does not count; one begun after the read ended and finished does.
    [Fact]
    public void K2_OrderSyncFresh_AnOrderReadInsideALongRead_DoesNotCount()
    {
        var start = Local(6, 17, 45);
        var end = start.AddMinutes(6);
        var now = end.AddMinutes(1);
        Assert.False(HourlyReconcilePolicy.OrderSyncFresh(true, end, start.AddMinutes(2), start.AddMinutes(2).AddSeconds(20), now, false, false));
        Assert.False(HourlyReconcilePolicy.OrderSyncFresh(true, end, start.AddMinutes(5), end.AddSeconds(20), now, false, false));
        Assert.True(HourlyReconcilePolicy.OrderSyncFresh(true, end, end.AddSeconds(5), end.AddSeconds(30), now, false, false));
    }

    // Only a connection whose order flow works waits for it: reads orders, succeeded recently, no failures since.
    [Fact]
    public void K2_OrderFlowAlive_RecentSuccessWithoutFailures()
    {
        var now = Local(6, 17, 0);
        Assert.True(HourlyReconcilePolicy.OrderFlowAlive(true, now.AddMinutes(-8), 0, now));
        Assert.False(HourlyReconcilePolicy.OrderFlowAlive(false, now.AddMinutes(-8), 0, now));
        Assert.False(HourlyReconcilePolicy.OrderFlowAlive(true, null, 0, now));
        Assert.False(HourlyReconcilePolicy.OrderFlowAlive(true, now.AddMinutes(-8), 1, now));
        Assert.False(HourlyReconcilePolicy.OrderFlowAlive(true, now - HourlyReconcilePolicy.OrderFlowAliveWindow - TimeSpan.FromSeconds(1), 0, now));
    }

    // 6 Dec 2026 (Trendyol QU5101010101): the decision ran two minutes after the read was opened, 0.06 s short of the
    // notification grace and before the next order poll, so a confirmed raise waited hour after hour. The cycle now waits
    // for the order sync, from the grace after the read's end, at the recheck pace, at most OrderSyncWait.
    [Fact]
    public void K2_OrderSyncRecheck_WaitsForTheGraceThenAtThePace_AtMostTheWait()
    {
        var end = Local(6, 17, 0).AddSeconds(15);
        Assert.Equal(end + OrderFreshnessGatePolicy.WebhookDeliveryGrace, HourlyReconcilePolicy.OrderSyncRecheckAt(end, end.AddMinutes(1).AddSeconds(50)));
        Assert.Equal(end.AddMinutes(3) + OrderFreshnessGatePolicy.RecheckDelay, HourlyReconcilePolicy.OrderSyncRecheckAt(end, end.AddMinutes(3)));
        Assert.Equal(end + HourlyReconcilePolicy.OrderSyncWait, HourlyReconcilePolicy.OrderSyncRecheckAt(end, end + HourlyReconcilePolicy.OrderSyncWait - TimeSpan.FromSeconds(10)));
        Assert.Null(HourlyReconcilePolicy.OrderSyncRecheckAt(end, end + HourlyReconcilePolicy.OrderSyncWait));
    }

    // Only a raise the stale order sync alone holds back is waited for; activity, a first sighting, a raise that goes anyway
    // or one the sync would not release are not.
    [Fact]
    public void K2_WaitsOnlyForOrderSync_WhenTheSyncIsTheOnlyMissingCondition()
    {
        var stale = Confirmed with { OrderSyncFresh = false };
        Assert.True(HourlyReconcilePolicy.WaitsOnlyForOrderSync(Different(), 2, 1, stale));
        Assert.False(HourlyReconcilePolicy.WaitsOnlyForOrderSync(Different(), 2, 1, Confirmed));
        Assert.False(HourlyReconcilePolicy.WaitsOnlyForOrderSync(Different(), 2, 1, stale with { OrderActivity = true }));
        Assert.False(HourlyReconcilePolicy.WaitsOnlyForOrderSync(Different(), 2, 1, stale with { SeenBefore = false }));
        Assert.False(HourlyReconcilePolicy.WaitsOnlyForOrderSync(Different(), 2, 3, stale));
        Assert.False(HourlyReconcilePolicy.WaitsOnlyForOrderSync(Different(), 2, null, stale));
        Assert.False(HourlyReconcilePolicy.WaitsOnlyForOrderSync(Different(), 2, 1, stale with { InFlight = true }));
    }

    [Fact]
    public void K2_WaitNote_SaysEveryConditionThatHeldTheRaise()
    {
        var first = HourlyReconcilePolicy.WaitNote(2, 1, Confirmed with { SeenBefore = false });
        Assert.Contains("ilk kez", first, StringComparison.Ordinal);
        Assert.DoesNotContain("sipariş okuması", first, StringComparison.Ordinal);
        var all = HourlyReconcilePolicy.WaitNote(2, 1, new HourlyFacts(false, 0, OrderSyncFresh: false, OrderActivity: true, SeenBefore: false));
        Assert.Contains("ilk kez", all, StringComparison.Ordinal);
        Assert.Contains("iptal ya da iade", all, StringComparison.Ordinal);
        Assert.Contains("sipariş okuması tamamlanmadı", all, StringComparison.Ordinal);
        Assert.Contains("bilinmiyor", HourlyReconcilePolicy.WaitNote(2, null, Confirmed), StringComparison.Ordinal);
    }

    // ---- K3 ----

    [Fact]
    public void K3_ASendInTheLast15Minutes_OrAnUnresolvedResult_IsNotADifference()
    {
        var now = Local(5, 14, 10);
        var start = HourlyReconcilePolicy.InFlightWindowStart(now, now.AddMinutes(-3));
        Assert.Equal(now.AddMinutes(-15), start);
        // A read that began earlier than 15 minutes ago widens the window to its start.
        Assert.Equal(now.AddMinutes(-20), HourlyReconcilePolicy.InFlightWindowStart(now, now.AddMinutes(-20)));
        Assert.True(HourlyReconcilePolicy.InFlight(now.AddMinutes(-14), PriceStockSendResults.Applied, null, start));
        Assert.False(HourlyReconcilePolicy.InFlight(now.AddMinutes(-16), PriceStockSendResults.Applied, null, start));
        Assert.True(HourlyReconcilePolicy.InFlight(now.AddHours(-3), PriceStockSendResults.Submitted, null, start));
        Assert.True(HourlyReconcilePolicy.InFlight(now.AddHours(-3), PriceStockSendResults.Unknown, null, start));
        Assert.False(HourlyReconcilePolicy.InFlight(now.AddHours(-3), PriceStockSendResults.Rejected, null, start));
        Assert.True(HourlyReconcilePolicy.InFlight(null, null, now.AddMinutes(-5), start));
        Assert.False(HourlyReconcilePolicy.InFlight(null, null, null, start));
        Assert.Equal(HourlyDecisions.InFlight, HourlyReconcilePolicy.Decide(Different(), 3, 5, Confirmed with { InFlight = true }));
        Assert.Equal(HourlyDecisions.InFlight, HourlyReconcilePolicy.Decide(Different(",SALE_PRICE,"), 3, 3, Confirmed with { InFlight = true }));
    }

    // ---- K5 ----

    [Fact]
    public void K5_ThreeProofsNotReflected_ForTheSamePanelValue_DampTheLine()
    {
        HourlyHistoryLine NotReflected(decimal panel = 5) => new(NightlyReconcileOutcomes.NotReflected, panel, 3, 500, 600);
        Assert.Equal(0, HourlyReconcilePolicy.NotReflectedStreak([], 5, 500, 600));
        Assert.Equal(2, HourlyReconcilePolicy.NotReflectedStreak([NotReflected(), NotReflected()], 5, 500, 600));
        Assert.Equal(4, HourlyReconcilePolicy.NotReflectedStreak([NotReflected(), NotReflected(), NotReflected(), NotReflected()], 5, 500, 600));
        // A cycle that read the variant the same (no line) ends the streak.
        Assert.Equal(1, HourlyReconcilePolicy.NotReflectedStreak([NotReflected(), null, NotReflected(), NotReflected()], 5, 500, 600));
        // Another panel value is another value: a new streak.
        Assert.Equal(1, HourlyReconcilePolicy.NotReflectedStreak([NotReflected(), NotReflected(6), NotReflected(6)], 5, 500, 600));
        Assert.Equal(0, HourlyReconcilePolicy.NotReflectedStreak([NotReflected(), NotReflected(), NotReflected()], 5, 450, 600));
        // A closed proof ends it; damped and stopped cycles in between continue it.
        Assert.Equal(0, HourlyReconcilePolicy.NotReflectedStreak([new(NightlyReconcileOutcomes.Closed, 5, 5, 500, 600), NotReflected(), NotReflected()], 5, 500, 600));
        Assert.Equal(3, HourlyReconcilePolicy.NotReflectedStreak([new(HourlyDecisions.Damped, 5, 3, 500, 600), new(HourlyDecisions.BreakerHeld, 5, 3, 500, 600), NotReflected(), NotReflected(), NotReflected()], 5, 500, 600));

        Assert.Equal(HourlyDecisions.Send, HourlyReconcilePolicy.Decide(Different(), 3, 5, Confirmed with { NotReflectedStreak = 2 }));
        Assert.Equal(HourlyDecisions.Damped, HourlyReconcilePolicy.Decide(Different(), 3, 5, Confirmed with { NotReflectedStreak = 3 }));
        Assert.Equal(HourlyDecisions.Damped, HourlyReconcilePolicy.Decide(Different(",SALE_PRICE,"), 3, 3, Confirmed with { NotReflectedStreak = 3 }));
    }

    // VD8-1: a refused value counts like one that did not show: three in a row, mixed or not, are not sent hourly again. An
    // unclear answer is no proof of either.
    [Fact]
    public void K5_ThreeRefusalsOfTheSamePanelValue_DampTheLineToo()
    {
        HourlyHistoryLine Line(string outcome, decimal panel = 5) => new(outcome, panel, 3, 500, 600);
        var refused = Line(NightlyReconcileOutcomes.Rejected);
        Assert.Equal(2, HourlyReconcilePolicy.NotReflectedStreak([refused, refused], 5, 500, 600));
        Assert.Equal(3, HourlyReconcilePolicy.NotReflectedStreak([refused, refused, refused], 5, 500, 600));
        Assert.Equal(3, HourlyReconcilePolicy.NotReflectedStreak([refused, Line(NightlyReconcileOutcomes.NotReflected), refused], 5, 500, 600));
        Assert.Equal(1, HourlyReconcilePolicy.NotReflectedStreak([refused, Line(NightlyReconcileOutcomes.Rejected, 6), refused], 5, 500, 600));
        Assert.Equal(1, HourlyReconcilePolicy.NotReflectedStreak([refused, Line(NightlyReconcileOutcomes.UnknownResult), refused], 5, 500, 600));
        Assert.Equal(0, HourlyReconcilePolicy.NotReflectedStreak([null, refused, refused, refused], 5, 500, 600));
    }

    // A send that broke down (cut off, a failed upload) got no refusal: it neither counts towards the three nor ends the row.
    [Fact]
    public void K5_ABrokenSend_NeitherCountsNorEndsTheStreak()
    {
        var refused = new HourlyHistoryLine(NightlyReconcileOutcomes.Rejected, 5, 3, 500, 600, "REJECTED");
        var broken = refused with { SendResult = "FAILED" };
        Assert.Equal(0, HourlyReconcilePolicy.NotReflectedStreak([broken, broken, broken], 5, 500, 600));
        Assert.Equal(3, HourlyReconcilePolicy.NotReflectedStreak([refused, broken, refused, broken, refused], 5, 500, 600));
        Assert.Equal(1, HourlyReconcilePolicy.NotReflectedStreak([refused, broken with { PanelStock = 6 }, refused], 5, 500, 600));
    }

    // Review finding 1: once damped, an offer stays damped for hourly cycles however many damped cycles followed the three
    // proofs (no sliding window), and the deep run's retry does not undo it; it ends when the value reflects (a trusted read
    // without a line), a proof closes it, or the panel's value changes.
    [Fact]
    public void K5_OnceDamped_StaysDamped_UntilReflectedClosedOrThePanelMoves()
    {
        HourlyHistoryLine Line(string outcome, decimal panel = 5) => new(outcome, panel, 3, 500, 600);
        var damped = Line(HourlyDecisions.Damped);
        var notReflected = Line(NightlyReconcileOutcomes.NotReflected);
        // c8 of the review's scenario: the last six trusted cycles are four damped ones and two of the three proofs.
        Assert.True(HourlyReconcilePolicy.NotReflectedStreak([damped, damped, damped, damped, notReflected, notReflected], 5, 500, 600) >= HourlyReconcilePolicy.DampAfter);
        Assert.True(HourlyReconcilePolicy.NotReflectedStreak([damped], 5, 500, 600) >= HourlyReconcilePolicy.DampAfter);
        // The deep run retried it and its proof found it not reflected again: still damped hourly.
        Assert.True(HourlyReconcilePolicy.NotReflectedStreak([notReflected, damped, damped], 5, 500, 600) >= HourlyReconcilePolicy.DampAfter);
        // A send on its way in between does not end it.
        Assert.True(HourlyReconcilePolicy.NotReflectedStreak([Line(HourlyDecisions.InFlight), damped], 5, 500, 600) >= HourlyReconcilePolicy.DampAfter);
        // Reflected (a trusted read without a difference), closed by a proof, or another panel value: not damped any more.
        Assert.Equal(0, HourlyReconcilePolicy.NotReflectedStreak([null, damped, damped], 5, 500, 600));
        Assert.Equal(0, HourlyReconcilePolicy.NotReflectedStreak([Line(NightlyReconcileOutcomes.Closed), damped], 5, 500, 600));
        Assert.Equal(0, HourlyReconcilePolicy.NotReflectedStreak([damped, damped], 6, 500, 600));
    }

    // ---- K6 and what no cycle sends ----

    [Fact]
    public void K6_UnknownsAreNeverSentHourly_AndNothingElseOutsideTheDifferencesGoes()
    {
        foreach (var kind in new[] { NightlyReadKinds.UnreadableSent, NightlyReadKinds.NoRow })
            Assert.Equal(HourlyDecisions.UnreadableHeld, HourlyReconcilePolicy.Decide(new(Guid.NewGuid(), kind, null, null), null, null, Confirmed));
        // The whole list did not show it: no listing, not an unread one (B13-3).
        Assert.Equal(HourlyDecisions.NotListed, HourlyReconcilePolicy.Decide(new(Guid.NewGuid(), NightlyReadKinds.Missing, null, null), null, null, Confirmed));
        Assert.Contains(HourlyDecisions.NotListed, HourlyDecisions.Held);
        foreach (var kind in new[] { NightlyReadKinds.Same, NightlyReadKinds.Skipped, NightlyReadKinds.UnreadableNotSendable, MarketplaceComparisonOutcomes.PassiveOffer, MarketplaceComparisonOutcomes.NotApproved })
            Assert.Equal(HourlyDecisions.NotSent, HourlyReconcilePolicy.Decide(new(Guid.NewGuid(), kind, ",STOCK,", null), 3, 5, Confirmed));
        // A price difference alone goes (the price rules of the send apply unchanged).
        Assert.Equal(HourlyDecisions.Send, HourlyReconcilePolicy.Decide(Different(",SALE_PRICE,"), 3, 3, Confirmed with { OrderSyncFresh = false, SeenBefore = false }));
    }

    // ---- K7 ----

    [Fact]
    public void K7_ReadDeadline_TenMinutes_Hepsiburada20()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), HourlyReconcilePolicy.ReadDeadline("TRENDYOL", 10, 20));
        Assert.Equal(TimeSpan.FromMinutes(20), HourlyReconcilePolicy.ReadDeadline("hepsiburada", 10, 20));
    }

    [Fact]
    public void K7_ListingsBelowNinetyPercentOfTheLastRead_Trip()
    {
        Assert.False(HourlyReconcilePolicy.ListingsDropped(900, 1000));
        Assert.True(HourlyReconcilePolicy.ListingsDropped(899, 1000));
        Assert.False(HourlyReconcilePolicy.ListingsDropped(10, null));
        Assert.False(HourlyReconcilePolicy.ListingsDropped(0, 0));
    }

    // Owner, 2 Jan 2027: a price already queued is neither sent again nor a difference; a stock difference is decided as before.
    [Fact]
    public void APriceAlreadyQueued_IsOnItsWay_AStockDifferenceIsNotHeldByIt()
    {
        var queued = new HourlyFacts(false, 0, OrderSyncFresh: true, OrderActivity: false, SeenBefore: false, PriceQueued: true);
        var price = new NightlyDiffChoice(Guid.NewGuid(), NightlyReadKinds.Different, $",{MarketplaceComparisonFields.SalePrice},", null);
        var both = new NightlyDiffChoice(Guid.NewGuid(), NightlyReadKinds.Different, $",{MarketplaceComparisonFields.Stock},{MarketplaceComparisonFields.SalePrice},", null);
        Assert.Equal(HourlyDecisions.InFlight, HourlyReconcilePolicy.Decide(price, 3, 3, queued));
        Assert.Equal(HourlyDecisions.Send, HourlyReconcilePolicy.Decide(price, 3, 3, queued with { PriceQueued = false }));
        Assert.Equal(HourlyDecisions.Send, HourlyReconcilePolicy.Decide(both, 3, 5, queued));
        Assert.Equal(HourlyDecisions.WaitConfirmation, HourlyReconcilePolicy.Decide(both, 3, 1, queued));
    }

    [Fact]
    public void K7_DifferencesAboveTheCap_Trip_AndAwaitApproval()
    {
        // 3,000 offers: 2 % is 60, under 100.
        Assert.Equal(60, HourlyReconcilePolicy.DiffCap(3000, 100, 0.02, 10));
        Assert.False(HourlyReconcilePolicy.OverCap(60, 3000, 100, 0.02, 10));
        Assert.True(HourlyReconcilePolicy.OverCap(61, 3000, 100, 0.02, 10));
        // 20,000 offers: 100 is the smaller.
        Assert.Equal(100, HourlyReconcilePolicy.DiffCap(20000, 100, 0.02, 10));
        // A small catalog never trips below the floor.
        Assert.Equal(10, HourlyReconcilePolicy.DiffCap(50, 100, 0.02, 10));
        Assert.True(HourlyBreakers.AwaitingApproval(HourlyBreakers.DiffCap));
        Assert.False(HourlyBreakers.AwaitingApproval(HourlyBreakers.ReadFailed));
        Assert.True(HourlyBreakers.ReadTrusted(HourlyBreakers.DiffCap));
        Assert.True(HourlyBreakers.ReadTrusted(null));
        foreach (var code in new[] { HourlyBreakers.ReadFailed, HourlyBreakers.ReadDeadline, HourlyBreakers.ListingsDrop, HourlyBreakers.LowMatch })
        {
            Assert.False(HourlyBreakers.ReadTrusted(code));
            Assert.Contains("hiçbir şey göndermedi", HourlyBreakers.Label(code), StringComparison.Ordinal);
        }
        Assert.Equal("Fark sayısı tavanın üstünde; tur hiçbir şey göndermedi", HourlyBreakers.Label(HourlyBreakers.DiffCap));
    }

    [Fact]
    public void Summary_SaysWhatTheCycleDid_AndShadowSaysWhatItWouldSend()
    {
        var view = new FullStockReconcileNightlyView(FullStockReconcilePhases.Done, null, null, 0, null, 3930, 3900, 2, 2, 0, null, 1, 2, null, null, null, null, null, [],
            Cycle: FullStockReconcileCycles.Hourly, WaitingConfirmation: 1, InFlight: 0, Damped: 0, UnreadableHeld: 3);
        Assert.Equal("3.930 okundu, 3.900 aynı, 2 fark (2 stok / 0 fiyat), 1 gönderildi, 1 doğrulama bekliyor, 3 okunamadı", HourlySummaryText.Line(FullStockReconcileModes.Diff, 1, view));
        Assert.EndsWith("1 doğrulama bekliyor, 4 ilanı yok, 3 okunamadı", HourlySummaryText.Line(FullStockReconcileModes.Diff, 1, view with { NotListed = 4 }), StringComparison.Ordinal);
        Assert.Contains("gönderilirdi 2 (gölge, gönderilmedi)", HourlySummaryText.Line(FullStockReconcileModes.Shadow, 0, view), StringComparison.Ordinal);
        Assert.EndsWith(HourlyBreakers.Label(HourlyBreakers.DiffCap), HourlySummaryText.Line(FullStockReconcileModes.Diff, 0, view with { Breaker = HourlyBreakers.DiffCap }), StringComparison.Ordinal);
    }
}
