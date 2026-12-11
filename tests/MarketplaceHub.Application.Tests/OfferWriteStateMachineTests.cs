using Xunit;
using static MarketplaceHub.Application.OfferWriteStateMachine;

namespace MarketplaceHub.Application.Tests;

// The offer write model's pure state machine (plan of 5 Dec 2026, §3 and §7): each event against the lane states it can
// meet, the plan's scenarios A and B, and random event sequences against a simulated marketplace.
public sealed class OfferWriteStateMachineTests
{
    private const string Code = "8690000000001";
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid J1 = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid J2 = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid J3 = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly Guid J4 = Guid.Parse("00000000-0000-0000-0000-000000000004");

    private static OfferLaneValue Q(decimal quantity) => OfferLaneValue.Stock(quantity);
    private static string H(decimal quantity) => $"Q:{quantity}";
    private static OfferLane Want(OfferLane lane, decimal quantity) => Desire(lane, OfferLaneModes.Send, Q(quantity), H(quantity));

    // A lane whose value v was confirmed for the code.
    private static OfferLane Synced(decimal value)
    {
        var lane = Want(OfferLane.Empty(), value);
        return lane with { Confirmed = new(Q(value), OfferConfirmedStates.Confirmed, lane.DesiredVersion, Code, T0) };
    }

    private static OfferLane Send(OfferLane lane, Guid job) => Submit(lane, job, lane.DesiredVersion, lane.Desired!.Value, T0);

    [Fact]
    public void Desire_counts_a_version_per_new_value_and_none_for_the_same_value()
    {
        var lane = Want(OfferLane.Empty(), 5);
        Assert.Equal(1, lane.DesiredVersion);
        lane = Want(lane, 5);
        Assert.Equal(1, lane.DesiredVersion);
        lane = Want(Want(lane, 6), 5);
        Assert.Equal(3, lane.DesiredVersion);
    }

    [Fact]
    public void Desire_drops_a_refusal_of_another_value()
    {
        var lane = Want(OfferLane.Empty(), 5) with { RefusedHash = H(5) };
        Assert.False(NeedsSend(lane, Code));
        lane = Want(lane, 6);
        Assert.Null(lane.RefusedHash);
        Assert.True(NeedsSend(lane, Code));
    }

    [Theory]
    [InlineData(OfferConfirmedStates.None, true)]
    [InlineData(OfferConfirmedStates.Unknown, true)]
    [InlineData(OfferConfirmedStates.Ambiguous, true)]
    [InlineData(OfferConfirmedStates.Confirmed, false)]
    [InlineData(OfferConfirmedStates.Observed, false)]
    [InlineData(OfferConfirmedStates.Legacy, false)]
    public void NeedsSend_trusts_only_confirmed_observed_and_legacy_values(string state, bool due)
    {
        var lane = Synced(5) with { Confirmed = new(Q(5), state, 1, Code, T0) };
        Assert.Equal(due, NeedsSend(lane, Code));
    }

    [Fact]
    public void NeedsSend_is_due_for_another_value_or_another_code_and_never_for_a_blocked_held_or_baselined_lane()
    {
        var synced = Synced(5);
        Assert.False(NeedsSend(synced, Code));
        Assert.True(NeedsSend(Want(synced, 6), Code));
        Assert.True(NeedsSend(synced, "OTHER"));
        Assert.False(NeedsSend(Want(synced, 6) with { Mode = OfferLaneModes.NotApplicableDepot }, Code));
        Assert.False(NeedsSend(Want(synced, 6) with { Mode = OfferLaneModes.Blocked }, Code));
        Assert.False(NeedsSend(Want(synced, 6) with { HoldReason = OfferHoldReasons.FirstPrice }, Code));
        var baselined = Baseline(Want(synced, 6));
        Assert.False(NeedsSend(baselined, Code));
        Assert.True(NeedsSend(Want(baselined, 7), Code));
    }

    [Fact]
    public void Claim_takes_only_a_due_lane()
    {
        var (idle, claimedIdle) = Claim(Synced(5), Code, J1, T0);
        Assert.False(claimedIdle);
        Assert.Null(idle.InFlight);
        var (due, claimed) = Claim(Want(Synced(5), 6), Code, J1, T0);
        Assert.True(claimed);
        Assert.Equal(new OfferLaneInFlight(J1, 2, Q(6), OfferInFlightPhases.Claimed, T0), due.InFlight);
        // Claimed and in flight with the desired version: not due again.
        Assert.False(NeedsSend(due, Code));
    }

    // COD-002 (audit of 6 Dec 2026): J1 carries 6 and waits for its answer; the panel goes back to 5 and J2 claims and sends
    // it. Claim must not forget J1: J2 goes OVERLAPPED, and whichever order the answers come in, both applied leave the value
    // AMBIGUOUS, so 5 goes once more alone (the proof send). Before, Claim replaced J1 in the flight, J2's Submit saw no overlap
    // and a J1 landing after J2 was confirmed as 5 while the marketplace held 6.
    [Fact]
    public void Claim_over_a_send_in_flight_keeps_the_overlap_and_both_answers_end_ambiguous_with_a_proof_send()
    {
        foreach (var j1First in new[] { true, false })
        {
            var lane = Want(Send(Want(Synced(5), 6), J1), 5);
            var (claimed, taken) = Claim(lane, Code, J2, T0);
            Assert.True(taken);
            Assert.True(claimed.OverlapPending);
            var submitted = Submit(claimed, J2, claimed.DesiredVersion, Q(5), T0);
            Assert.Equal(OfferInFlightPhases.Overlapped, submitted.InFlight!.Phase);
            Assert.True(submitted.OverlapPending);
            var reported = j1First
                ? Applied(Applied(submitted, J1, 2, Q(6), Code, T0), J2, 3, Q(5), Code, T0)
                : Applied(Applied(submitted, J2, 3, Q(5), Code, T0), J1, 2, Q(6), Code, T0);
            Assert.Equal(OfferConfirmedStates.Ambiguous, reported.Confirmed.State);
            Assert.Null(reported.InFlight);
            Assert.True(NeedsSend(reported, Code), $"j1First={j1First}: the proof send is due");
            var proved = Applied(Send(reported, J3), J3, reported.DesiredVersion, Q(5), Code, T0);
            Assert.Equal(new OfferLaneConfirmed(Q(5), OfferConfirmedStates.Confirmed, reported.DesiredVersion, Code, T0), proved.Confirmed);
            Assert.False(NeedsSend(proved, Code));
        }
    }

    [Fact]
    public void Claim_over_another_jobs_claim_that_never_went_takes_it_over_without_an_overlap()
    {
        var (first, _) = Claim(Want(Synced(5), 6), Code, J1, T0);
        var (second, taken) = Claim(Want(first, 7), Code, J2, T0);
        Assert.True(taken);
        Assert.False(second.OverlapPending);
        var sent = Submit(second, J2, second.DesiredVersion, Q(7), T0);
        Assert.Equal(OfferInFlightPhases.Submitted, sent.InFlight!.Phase);
        Assert.Equal(OfferConfirmedStates.Confirmed, Applied(sent, J2, sent.DesiredVersion, Q(7), Code, T0).Confirmed.State);
    }

    // Ended (pinned, COD-002): the newer send of an overlap ends without applying (refused, not sent) while the older one has
    // not reported. The overlap stays, because the older send is still out and may land: a later send taken meanwhile is
    // still OVERLAPPED, and the older send's own later success is AMBIGUOUS, costing one proof send (accepted: the model does
    // not keep the older job's id). The older send ending without applying ends the overlap and confirms nothing new.
    [Fact]
    public void Ended_of_the_newer_send_keeps_the_overlap_while_the_older_one_is_out()
    {
        var (claimed, _) = Claim(Want(Send(Want(Synced(5), 6), J1), 5), Code, J2, T0);
        var overlapped = Submit(claimed, J2, claimed.DesiredVersion, Q(5), T0);

        var refused = Rejected(overlapped, J2, Q(5), "REFUSED");
        Assert.Null(refused.InFlight);
        Assert.True(refused.OverlapPending);
        Assert.Equal(OfferInFlightPhases.Overlapped, Submit(Want(refused, 4), J3, refused.DesiredVersion + 1, Q(4), T0).InFlight!.Phase);
        // A refusal holds its own value: the older send landing after it leaves 6 ambiguous, and 5 waits for a new value.
        var olderLandedAfterRefusal = Applied(refused, J1, 2, Q(6), Code, T0);
        Assert.Equal((OfferConfirmedStates.Ambiguous, false), (olderLandedAfterRefusal.Confirmed.State, olderLandedAfterRefusal.OverlapPending));
        Assert.False(NeedsSend(olderLandedAfterRefusal, Code));
        Assert.True(NeedsSend(Want(olderLandedAfterRefusal, 4), Code));

        var notSent = NotSent(overlapped, J2, "NOT_SENT");
        Assert.True(notSent.OverlapPending);
        var olderLanded = Applied(notSent, J1, 2, Q(6), Code, T0);
        Assert.Equal((OfferConfirmedStates.Ambiguous, false), (olderLanded.Confirmed.State, olderLanded.OverlapPending));
        Assert.True(NeedsSend(olderLanded, Code));

        var olderRefused = Rejected(overlapped, J1, Q(6), "REFUSED");
        Assert.False(olderRefused.OverlapPending);
        Assert.Equal((J2, OfferInFlightPhases.Submitted), (olderRefused.InFlight!.JobId, olderRefused.InFlight.Phase));
        Assert.Equal(OfferConfirmedStates.Confirmed, Applied(olderRefused, J2, 3, Q(5), Code, T0).Confirmed.State);
    }

    // Review of 7 Dec 2026: J1 (6) is out, J2 has only claimed 5. J1 ending uncertain may still land after J2 goes, so J2's
    // claim carries the overlap: J2 goes OVERLAPPED, its success is AMBIGUOUS and one proof send confirms 5. Before, the overlap
    // was dropped and J2's success was confirmed although J1 could land after it.
    [Fact]
    public void An_older_send_ending_uncertain_while_the_newer_is_only_claimed_keeps_the_overlap_on_the_claim()
    {
        var (claimed, _) = Claim(Want(Send(Want(Synced(5), 6), J1), 5), Code, J2, T0);
        var unknown = Unknown(claimed, J1, "PRICE_INVENTORY_OUTCOME_UNKNOWN");
        Assert.False(unknown.OverlapPending);
        Assert.Equal((J2, OfferInFlightPhases.Overlapped), (unknown.InFlight!.JobId, unknown.InFlight.Phase));
        var sent = Submit(unknown, J2, unknown.DesiredVersion, Q(5), T0);
        Assert.Equal(OfferInFlightPhases.Overlapped, sent.InFlight!.Phase);
        var applied = Applied(sent, J2, sent.DesiredVersion, Q(5), Code, T0);
        Assert.Equal(OfferConfirmedStates.Ambiguous, applied.Confirmed.State);
        Assert.True(NeedsSend(applied, Code));
        var proved = Applied(Send(applied, J3), J3, applied.DesiredVersion, Q(5), Code, T0);
        Assert.Equal(OfferConfirmedStates.Confirmed, proved.Confirmed.State);
    }

    // Review of 7 Dec 2026: the older send ending without applying (refused) while the newer one is only claimed ends the
    // overlap and leaves the claim a claim (it has not gone): its later send stands alone and its success is confirmed.
    [Fact]
    public void An_older_send_ending_refused_leaves_a_merely_claimed_newer_send_claimed()
    {
        var (claimed, _) = Claim(Want(Send(Want(Synced(5), 6), J1), 5), Code, J2, T0);
        var ended = Rejected(claimed, J1, Q(6), "REFUSED");
        Assert.False(ended.OverlapPending);
        Assert.Equal((J2, OfferInFlightPhases.Claimed), (ended.InFlight!.JobId, ended.InFlight.Phase));
        var sent = Submit(ended, J2, ended.DesiredVersion, Q(5), T0);
        Assert.Equal(OfferInFlightPhases.Submitted, sent.InFlight!.Phase);
        Assert.Equal(OfferConfirmedStates.Confirmed, Applied(sent, J2, sent.DesiredVersion, Q(5), Code, T0).Confirmed.State);
    }

    [Fact]
    public void Scenario_A_a_value_equal_to_the_confirmed_one_is_due_while_another_value_is_in_flight()
    {
        // C=5 (v1); a return makes it 6 (v2) and J2 carries it; an order makes it 5 (v3).
        var lane = Send(Want(Synced(5), 6), J2);
        lane = Want(lane, 5);
        Assert.Equal(Q(6), Expected(lane));
        Assert.True(NeedsSend(lane, Code));
        // J2 applied: C=6 (v2) and 5 is still due.
        var applied = Applied(lane, J2, 2, Q(6), Code, T0);
        Assert.Equal(new OfferLaneConfirmed(Q(6), OfferConfirmedStates.Confirmed, 2, Code, T0), applied.Confirmed);
        Assert.True(NeedsSend(applied, Code));
        var settled = Applied(Send(applied, J3), J3, 3, Q(5), Code, T0);
        Assert.Equal(OfferConfirmedStates.Confirmed, settled.Confirmed.State);
        Assert.False(NeedsSend(settled, Code));
        // J2 uncertain instead: 5 goes again.
        var unknown = Unknown(lane, J2, "PRICE_INVENTORY_LINE_UNCONFIRMED");
        Assert.Equal(OfferConfirmedStates.Unknown, unknown.Confirmed.State);
        Assert.True(NeedsSend(unknown, Code));
    }

    [Fact]
    public void In_flight_value_equal_to_the_desired_one_is_waited_for()
    {
        var lane = Want(Send(Want(Synced(5), 6), J2), 7);
        lane = Want(lane, 6);
        Assert.Equal(4, lane.DesiredVersion);
        Assert.False(NeedsSend(lane, Code));
    }

    [Fact]
    public void Scenario_B_results_out_of_order_end_with_one_proof_send()
    {
        // J2 (v2, 6) and J3 (v3, 5) overlap.
        var lane = Send(Want(Send(Want(Synced(5), 6), J2), 5), J3);
        Assert.True(lane.OverlapPending);
        Assert.Equal(OfferInFlightPhases.Overlapped, lane.InFlight!.Phase);
        // J3 first: 5 but ambiguous while J2 is out.
        lane = Applied(lane, J3, 3, Q(5), Code, T0);
        Assert.Equal(OfferConfirmedStates.Ambiguous, lane.Confirmed.State);
        Assert.True(lane.OverlapPending);
        // J2 after: older than the confirmed version, still ambiguous, overlap over.
        lane = Applied(lane, J2, 2, Q(6), Code, T0);
        Assert.Equal(OfferConfirmedStates.Ambiguous, lane.Confirmed.State);
        Assert.False(lane.OverlapPending);
        Assert.True(NeedsSend(lane, Code));
        // J4 (v3, 5) without an overlap confirms.
        lane = Applied(Send(lane, J4), J4, 3, Q(5), Code, T0);
        Assert.Equal(new OfferLaneConfirmed(Q(5), OfferConfirmedStates.Confirmed, 3, Code, T0), lane.Confirmed);
        Assert.False(NeedsSend(lane, Code));
    }

    [Fact]
    public void Scenario_B_older_send_refused_or_uncertain()
    {
        var overlapped = Applied(Send(Want(Send(Want(Synced(5), 6), J2), 5), J3), J3, 3, Q(5), Code, T0);
        var refused = Rejected(overlapped, J2, Q(6), "REFUSED");
        Assert.Equal(OfferConfirmedStates.Confirmed, refused.Confirmed.State);
        Assert.False(refused.OverlapPending);
        Assert.False(NeedsSend(refused, Code));
        var unknown = Unknown(overlapped, J2, "UNKNOWN");
        Assert.Equal(OfferConfirmedStates.Unknown, unknown.Confirmed.State);
        Assert.True(NeedsSend(unknown, Code));
        // The older one refused before the newer one reported: the newer one stands alone.
        var early = Rejected(Send(Want(Send(Want(Synced(5), 6), J2), 5), J3), J2, Q(6), "REFUSED");
        Assert.Equal(OfferInFlightPhases.Submitted, early.InFlight!.Phase);
        Assert.Equal(OfferConfirmedStates.Confirmed, Applied(early, J3, 3, Q(5), Code, T0).Confirmed.State);
    }

    [Fact]
    public void Older_send_applied_while_the_newer_one_is_in_flight_makes_the_newer_result_a_proof_send()
    {
        var lane = Send(Want(Send(Want(Synced(5), 6), J2), 5), J3);
        lane = Applied(lane, J2, 2, Q(6), Code, T0);
        Assert.Equal(OfferConfirmedStates.Ambiguous, lane.Confirmed.State);
        Assert.False(lane.OverlapPending);
        lane = Applied(lane, J3, 3, Q(5), Code, T0);
        Assert.Equal(OfferConfirmedStates.Ambiguous, lane.Confirmed.State);
        lane = Applied(Send(lane, J4), J4, 3, Q(5), Code, T0);
        Assert.Equal(OfferConfirmedStates.Confirmed, lane.Confirmed.State);
    }

    [Fact]
    public void Rejected_holds_the_refused_desired_value_until_it_changes()
    {
        var lane = Rejected(Send(Want(Synced(5), 6), J2), J2, Q(6), "PRICE_REFUSED");
        Assert.Null(lane.InFlight);
        Assert.Equal(Q(5), lane.Confirmed.Value);
        Assert.Equal(H(6), lane.RefusedHash);
        Assert.False(NeedsSend(lane, Code));
        Assert.True(NeedsSend(Want(lane, 7), Code));
        // A refusal of a value that is not the desired one any more holds nothing.
        var moved = Rejected(Want(Send(Want(Synced(5), 6), J2), 7), J2, Q(6), "REFUSED");
        Assert.Null(moved.RefusedHash);
        Assert.True(NeedsSend(moved, Code));
    }

    [Fact]
    public void NotSent_leaves_the_confirmed_value_and_the_lane_due()
    {
        var lane = NotSent(Send(Want(Synced(5), 6), J2), J2, "PRICE_INVENTORY_NOT_SENT");
        Assert.Null(lane.InFlight);
        Assert.Equal(OfferConfirmedStates.Confirmed, lane.Confirmed.State);
        Assert.True(NeedsSend(lane, Code));
    }

    [Fact]
    public void RepeatRefused_counts_only_a_confirmed_equal_value()
    {
        var equal = Send(Want(Want(Synced(5), 6), 5), J2);
        Assert.Null(RepeatRefused(equal, J2, Q(5), Code, T0).InFlight);
        Assert.Equal(OfferConfirmedStates.Confirmed, RepeatRefused(equal, J2, Q(5), Code, T0).Confirmed.State);
        var differs = Send(Want(Synced(5), 6), J2);
        Assert.Equal(J2, RepeatRefused(differs, J2, Q(6), Code, T0).InFlight!.JobId);
        var unknown = Send(Want(Synced(5), 6), J2) with { Confirmed = new(Q(6), OfferConfirmedStates.Unknown, 1, Code, T0) };
        Assert.Equal(J2, RepeatRefused(unknown, J2, Q(6), Code, T0).InFlight!.JobId);
    }

    [Fact]
    public void TimedOut_gives_up_a_dead_send_after_its_window()
    {
        var deadline = TimeSpan.FromHours(4);
        var submitted = Send(Want(Synced(5), 6), J2);
        Assert.Same(submitted, TimedOut(submitted, T0 + deadline, deadline));
        var timedOut = TimedOut(submitted, T0 + deadline + InFlightGrace, deadline);
        Assert.Null(timedOut.InFlight);
        Assert.Equal(OfferConfirmedStates.Unknown, timedOut.Confirmed.State);
        var (claimed, _) = Claim(Want(Synced(5), 6), Code, J2, T0);
        var neverSent = TimedOut(claimed, T0 + deadline + InFlightGrace, deadline);
        Assert.Null(neverSent.InFlight);
        Assert.Equal(OfferConfirmedStates.Confirmed, neverSent.Confirmed.State);
    }

    [Fact]
    public void Observed_changes_the_confirmed_value_only_when_allowed_and_quiet()
    {
        var lane = Want(Synced(5), 6);
        Assert.Same(lane, Observed(lane, Q(6), Code, T0, false, updateConfirmed: false));
        Assert.Equal(new OfferLaneConfirmed(Q(6), OfferConfirmedStates.Observed, 1, Code, T0), Observed(lane, Q(6), Code, T0, false, updateConfirmed: true).Confirmed);
        Assert.False(NeedsSend(Observed(lane, Q(6), Code, T0, false, updateConfirmed: true), Code));
        Assert.Same(lane, Observed(lane, Q(6), Code, T0, orderActivityAfterRead: true, updateConfirmed: true));
        var inFlight = Send(lane, J2);
        Assert.Same(inFlight, Observed(inFlight, Q(6), Code, T0, false, updateConfirmed: true));
        Assert.Same(lane, Observed(lane, null, Code, T0, false, updateConfirmed: true));
    }

    [Fact]
    public void Readdressed_and_baseline_forget_the_confirmed_value()
    {
        var readdressed = Readdressed(Synced(5) with { RefusedHash = H(5) });
        Assert.Equal(OfferLaneConfirmed.None, readdressed.Confirmed);
        Assert.Null(readdressed.RefusedHash);
        Assert.True(NeedsSend(readdressed, Code));
        var baseline = Baseline(Want(Synced(5), 6));
        Assert.Equal(2, baseline.SuppressedThrough);
        Assert.Equal(OfferLaneConfirmed.None, baseline.Confirmed);
        // A price known without a code stays.
        var known = new OfferLaneConfirmed(OfferLaneValue.Price(100, 120), OfferConfirmedStates.Legacy, null, null, null);
        Assert.Equal(known, Baseline(OfferLane.Empty() with { Confirmed = known }).Confirmed);
    }

    [Fact]
    public void Price_rides_along_a_due_stock_unless_held_refused_or_unknown()
    {
        var stock = Want(Synced(5), 6);
        var price = Desire(OfferLane.Empty(), OfferLaneModes.Send, OfferLaneValue.Price(100, 120), "P:100/120");
        price = price with { Confirmed = new(OfferLaneValue.Price(100, 120), OfferConfirmedStates.Confirmed, 1, Code, T0) };
        Assert.False(NeedsSend(price, Code));
        Assert.True(PriceRidesAlong(stock, price, Code));
        Assert.False(PriceRidesAlong(Synced(5), price, Code));
        Assert.False(PriceRidesAlong(stock, price with { HoldReason = OfferHoldReasons.FirstPrice }, Code));
        Assert.False(PriceRidesAlong(stock, price with { RefusedHash = "P:100/120" }, Code));
        Assert.False(PriceRidesAlong(stock, price with { Desired = null }, Code));
    }

    // Option E (plan of 11 Dec 2026): a scheduled reconcile (J1) is out with 6 when a manual stock change (J2) sends 6 again.
    // J2 is a DUPLICATE, not an overlap; whichever answer comes first, both applied leave 6 CONFIRMED and nothing due. Before,
    // the lane ended AMBIGUOUS (37 offers on live, 11 Dec 2026) and F2 would have sent 6 once more.
    [Fact]
    public void A_duplicate_of_the_value_in_flight_confirms_in_either_order()
    {
        foreach (var j1First in new[] { true, false })
        {
            var lane = Send(Send(Want(Synced(5), 6), J1), J2);
            Assert.Equal((J2, OfferInFlightPhases.Duplicate, true), (lane.InFlight!.JobId, lane.InFlight.Phase, lane.OverlapPending));
            Assert.False(NeedsSend(lane, Code));
            if (j1First)
            {
                lane = Applied(lane, J1, 2, Q(6), Code, T0);
                Assert.Equal((OfferConfirmedStates.Confirmed, false, J2), (lane.Confirmed.State, lane.OverlapPending, lane.InFlight!.JobId));
                lane = Applied(lane, J2, 2, Q(6), Code, T0.AddMinutes(1));
            }
            else
            {
                lane = Applied(lane, J2, 2, Q(6), Code, T0);
                // J1 is still out and stays remembered: a later value would overlap it.
                Assert.Equal((OfferConfirmedStates.Confirmed, true), (lane.Confirmed.State, lane.OverlapPending));
                lane = Applied(lane, J1, 2, Q(6), Code, T0.AddMinutes(1));
            }
            Assert.Equal((Q(6), OfferConfirmedStates.Confirmed, 2L, false), (lane.Confirmed.Value!.Value, lane.Confirmed.State, lane.Confirmed.Version!.Value, lane.OverlapPending));
            Assert.Null(lane.InFlight);
            Assert.False(NeedsSend(lane, Code), $"j1First={j1First}");
        }
    }

    // The value is compared exactly: a number written with more decimals is the same stock, a price is its sale AND its list
    // price, and a value the caller cannot compare (e.g. two currencies) is never the same.
    [Fact]
    public void A_duplicate_needs_exactly_the_same_value_that_can_be_compared()
    {
        Assert.Equal(OfferInFlightPhases.Duplicate, Submit(Submit(Want(Synced(5), 6), J1, 2, Q(6), T0), J2, 2, Q(6.000m), T0).InFlight!.Phase);
        var price = Desire(OfferLane.Empty(), OfferLaneModes.Send, OfferLaneValue.Price(100, 120), "P:100/120");
        var out1 = Submit(price, J1, 1, OfferLaneValue.Price(100, 120), T0);
        Assert.Equal(OfferInFlightPhases.Duplicate, Submit(out1, J2, 1, OfferLaneValue.Price(100.00m, 120.0m), T0).InFlight!.Phase);
        foreach (var (other, comparable) in new[] { (OfferLaneValue.Price(100, 125), true), (OfferLaneValue.Price(99, 120), true), (OfferLaneValue.Price(100, 120), false) })
        {
            var overlapped = Submit(out1, J2, 1, other, T0, comparable);
            Assert.Equal((OfferInFlightPhases.Overlapped, true), (overlapped.InFlight!.Phase, overlapped.OverlapPending));
            var both = Applied(Applied(overlapped, J2, 1, other, Code, T0, comparable), J1, 1, OfferLaneValue.Price(100, 120), Code, T0, comparable);
            Assert.Equal(OfferConfirmedStates.Ambiguous, both.Confirmed.State);
        }
        Assert.False(OfferLaneValue.Same(null, Q(5)));
        Assert.False(OfferLaneValue.Same(Q(5), null));
        Assert.False(OfferLaneValue.Same(OfferLaneValue.Price(100, 120), new OfferLaneValue(100)));
    }

    // A different value stays an overlap as before; a chain (an older send already pending) stays an overlap even when the
    // newest value repeats the one before it (5, 4, 5 and 5, 5, 5), the model holding only one pending mark.
    [Fact]
    public void A_different_value_or_a_chain_stays_an_overlap()
    {
        var different = Send(Want(Send(Want(Synced(5), 6), J1), 7), J2);
        Assert.Equal(OfferInFlightPhases.Overlapped, different.InFlight!.Phase);
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(Applied(different, J2, 3, Q(7), Code, T0), J1, 2, Q(6), Code, T0).Confirmed.State);
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(Applied(different, J1, 2, Q(6), Code, T0), J2, 3, Q(7), Code, T0).Confirmed.State);

        var fiveFourFive = Submit(Submit(Submit(Want(Synced(4), 5), J1, 2, Q(5), T0), J2, 3, Q(4), T0), J3, 4, Q(5), T0);
        Assert.Equal(OfferInFlightPhases.Overlapped, fiveFourFive.InFlight!.Phase);
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(fiveFourFive, J3, 4, Q(5), Code, T0).Confirmed.State);

        var threeTimes = Send(Send(Send(Want(Synced(5), 6), J1), J2), J3);
        Assert.Equal((OfferInFlightPhases.Overlapped, true), (threeTimes.InFlight!.Phase, threeTimes.OverlapPending));
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(threeTimes, J3, 2, Q(6), Code, T0).Confirmed.State);
    }

    // The older send of a duplicate is not forgotten (COD-002): once the duplicate is confirmed, a new value sent while the
    // older one is still out is an overlap, so the older one landing last leaves the new value AMBIGUOUS, not confirmed.
    [Fact]
    public void The_older_send_of_a_confirmed_duplicate_still_overlaps_a_later_value()
    {
        var confirmed = Applied(Send(Send(Want(Synced(5), 6), J1), J2), J2, 2, Q(6), Code, T0);
        var later = Send(Want(confirmed, 7), J3);
        Assert.Equal(OfferInFlightPhases.Overlapped, later.InFlight!.Phase);
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(later, J3, 3, Q(7), Code, T0).Confirmed.State);
        // J1 reports 6 after 7 was confirmed ambiguous: older than it, it changes nothing to the better.
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(Applied(later, J3, 3, Q(7), Code, T0), J1, 2, Q(6), Code, T0).Confirmed.State);
        // J1 ending without applying before J3 is sent ends the overlap: J3 stands alone.
        var ended = Rejected(confirmed, J1, Q(6), "REFUSED");
        Assert.False(ended.OverlapPending);
        Assert.Equal(OfferConfirmedStates.Confirmed, Applied(Send(Want(ended, 7), J3), J3, 3, Q(7), Code, T0).Confirmed.State);
    }

    // An older version reporting the confirmed value for the confirmed address changes nothing; another value or address does.
    [Fact]
    public void A_stale_result_of_the_confirmed_value_keeps_the_confirmation()
    {
        var confirmed = Synced(5) with { Confirmed = new(Q(5), OfferConfirmedStates.Confirmed, 3, Code, T0) };
        Assert.Equal(confirmed.Confirmed, Applied(confirmed, J1, 2, Q(5), Code, T0.AddMinutes(5)).Confirmed);
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(confirmed, J1, 2, Q(6), Code, T0).Confirmed.State);
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(confirmed, J1, 2, Q(5), "OTHER", T0).Confirmed.State);
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(confirmed, J1, 2, Q(5), Code, T0, comparable: false).Confirmed.State);
        // An AMBIGUOUS confirmation is not made trusted by an older result of its value.
        var ambiguous = confirmed with { Confirmed = confirmed.Confirmed with { State = OfferConfirmedStates.Ambiguous } };
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(ambiguous, J1, 2, Q(5), Code, T0).Confirmed.State);
    }

    // A send whose submit the model never saw (its result folded at once) reporting the value of the send in flight confirms;
    // another value stays ambiguous.
    [Fact]
    public void An_unseen_send_reporting_the_value_in_flight_confirms()
    {
        var lane = Send(Want(Synced(5), 6), J2);
        Assert.Equal(OfferConfirmedStates.Confirmed, Applied(lane, J1, 2, Q(6), Code, T0).Confirmed.State);
        Assert.Equal(OfferConfirmedStates.Ambiguous, Applied(lane, J1, 1, Q(5), Code, T0).Confirmed.State);
    }

    // A duplicate confirmed for another address (the offer was readdressed meanwhile) confirms that address only: the lane stays
    // due for the current one.
    [Fact]
    public void A_duplicate_confirmed_for_another_address_leaves_the_lane_due()
    {
        var lane = Send(Send(Want(Synced(5), 6), J1), J2);
        lane = Applied(Applied(lane, J2, 2, Q(6), "OLD", T0), J1, 2, Q(6), "OLD", T0);
        Assert.Equal((OfferConfirmedStates.Confirmed, "OLD"), (lane.Confirmed.State, lane.Confirmed.Code));
        Assert.True(NeedsSend(lane, Code));
        Assert.False(NeedsSend(lane, "OLD"));
    }

    // Partial success of a duplicate pair: the newer one never went (not sent) while the older one is out, so the older one's
    // success stays AMBIGUOUS (the overlap mark cannot tell which sends are out: one proof send, as before option E); the older
    // one ending without applying leaves the newer one alone, and its success confirms.
    [Fact]
    public void A_duplicate_pair_where_one_send_fails()
    {
        var pair = Send(Send(Want(Synced(5), 6), J1), J2);
        var newerNotSent = NotSent(pair, J2, "NOT_SENT");
        Assert.True(newerNotSent.OverlapPending);
        var olderLanded = Applied(newerNotSent, J1, 2, Q(6), Code, T0);
        Assert.Equal((OfferConfirmedStates.Ambiguous, false, true), (olderLanded.Confirmed.State, olderLanded.OverlapPending, NeedsSend(olderLanded, Code)));
        var olderRefused = NotSent(pair, J1, "NOT_SENT");
        Assert.Equal((J2, OfferInFlightPhases.Submitted, false), (olderRefused.InFlight!.JobId, olderRefused.InFlight.Phase, olderRefused.OverlapPending));
        var newerLanded = Applied(olderRefused, J2, 2, Q(6), Code, T0);
        Assert.Equal((OfferConfirmedStates.Confirmed, false), (newerLanded.Confirmed.State, NeedsSend(newerLanded, Code)));
        var olderUncertain = Applied(Unknown(pair, J1, "UNKNOWN"), J2, 2, Q(6), Code, T0);
        Assert.Equal(OfferConfirmedStates.Confirmed, olderUncertain.Confirmed.State);
    }

    private static readonly DateTimeOffset ReadStart = T0.AddHours(2);

    private static OfferLane AmbiguousLane(decimal value) =>
        Synced(value) with { Confirmed = new(Q(value), OfferConfirmedStates.Ambiguous, 1, Code, T0) };

    // Option A (plan of 11 Dec 2026): a deep nightly read that began after the lane's last send and saw exactly its confirmed
    // value at its address makes the AMBIGUOUS lane trusted (OBSERVED); value, version, code and time stay; nothing is due.
    [Fact]
    public void VerifiedByRead_trusts_an_ambiguous_lane_the_read_saw_at_its_value()
    {
        var lane = AmbiguousLane(5);
        Assert.True(NeedsSend(lane, Code));
        var verified = VerifiedByRead(lane, Q(5.00m), Code, ReadStart, T0.AddMinutes(1));
        Assert.Equal(lane.Confirmed with { State = OfferConfirmedStates.Observed }, verified.Confirmed);
        Assert.Equal(lane with { Confirmed = verified.Confirmed }, verified);
        Assert.False(NeedsSend(verified, Code));
        // No send of the offer in the read's window at all: the same.
        Assert.Equal(OfferConfirmedStates.Observed, VerifiedByRead(lane, Q(5), Code, ReadStart, null).Confirmed.State);
        var price = Desire(OfferLane.Empty(), OfferLaneModes.Send, OfferLaneValue.Price(100, 120), "P:100/120") with
        {
            Confirmed = new(OfferLaneValue.Price(100, 120), OfferConfirmedStates.Ambiguous, 1, Code, T0)
        };
        Assert.Equal(OfferConfirmedStates.Observed, VerifiedByRead(price, OfferLaneValue.Price(100, 120), Code, ReadStart, null).Confirmed.State);
        Assert.Same(price, VerifiedByRead(price, OfferLaneValue.Price(100, 125), Code, ReadStart, null));
    }

    // Every precondition, each failing alone, leaves the lane as it is (the very same lane).
    [Fact]
    public void VerifiedByRead_leaves_the_lane_unless_every_precondition_holds()
    {
        var lane = AmbiguousLane(5);
        foreach (var state in new[] { OfferConfirmedStates.None, OfferConfirmedStates.Unknown, OfferConfirmedStates.Confirmed, OfferConfirmedStates.Legacy, OfferConfirmedStates.Observed })
        {
            var other = lane with { Confirmed = lane.Confirmed with { State = state } };
            Assert.Same(other, VerifiedByRead(other, Q(5), Code, ReadStart, null));
        }
        Assert.Same(lane, VerifiedByRead(lane, Q(4), Code, ReadStart, null));
        Assert.Same(lane, VerifiedByRead(lane, null, Code, ReadStart, null));
        Assert.Same(lane, VerifiedByRead(lane, Q(5), "OTHER", ReadStart, null));
        Assert.Same(lane, VerifiedByRead(lane, Q(5), null, ReadStart, null));
        var inFlight = Send(lane, J2);
        Assert.Same(inFlight, VerifiedByRead(inFlight, Q(5), Code, ReadStart, null));
        var pending = lane with { OverlapPending = true };
        Assert.Same(pending, VerifiedByRead(pending, Q(5), Code, ReadStart, null));
        var confirmedAtStart = lane with { Confirmed = lane.Confirmed with { At = ReadStart } };
        Assert.Same(confirmedAtStart, VerifiedByRead(confirmedAtStart, Q(5), Code, ReadStart, null));
        var noTime = lane with { Confirmed = lane.Confirmed with { At = null } };
        Assert.Same(noTime, VerifiedByRead(noTime, Q(5), Code, ReadStart, null));
    }

    // The race: a send of the offer submitted or answered after the read began (or still out) may have changed what the read
    // saw, so the read proves nothing. Nor does a send that ended within ReadAfterSendMargin (15 minutes) before the read began:
    // a lagging or cached read API may not show it yet.
    [Fact]
    public void VerifiedByRead_ignores_a_read_overtaken_by_a_send()
    {
        var lane = AmbiguousLane(5);
        Assert.Equal(TimeSpan.FromMinutes(15), ReadAfterSendMargin);
        Assert.Same(lane, VerifiedByRead(lane, Q(5), Code, ReadStart, ReadStart));
        Assert.Same(lane, VerifiedByRead(lane, Q(5), Code, ReadStart, ReadStart.AddMinutes(10)));
        Assert.Same(lane, VerifiedByRead(lane, Q(5), Code, ReadStart, DateTimeOffset.MaxValue));
        // Inside the margin: not verified (the next night tries again); at its edge and before: verified.
        Assert.Same(lane, VerifiedByRead(lane, Q(5), Code, ReadStart, ReadStart.AddTicks(-1)));
        Assert.Same(lane, VerifiedByRead(lane, Q(5), Code, ReadStart, ReadStart - ReadAfterSendMargin + TimeSpan.FromTicks(1)));
        Assert.Equal(OfferConfirmedStates.Observed, VerifiedByRead(lane, Q(5), Code, ReadStart, ReadStart - ReadAfterSendMargin).Confirmed.State);
        Assert.Equal(OfferConfirmedStates.Observed, VerifiedByRead(lane, Q(5), Code, ReadStart, ReadStart.AddHours(-1)).Confirmed.State);
        // The confirmation itself inside the margin: the same.
        var lateConfirmation = lane with { Confirmed = lane.Confirmed with { At = ReadStart.AddMinutes(-5) } };
        Assert.Same(lateConfirmation, VerifiedByRead(lateConfirmation, Q(5), Code, ReadStart, null));
    }

    // §7: random sequences of panel changes, sends (overlapping or not), results in any order and timeouts against a
    // simulated marketplace. A job's effect lands on the marketplace at most once and never after its own result was read
    // as uncertain (an uncertain send either landed before or never). Invariants: at no step is a lane quiet while its
    // trusted confirmed value differs from the desired one; once the sends drain, every lane that may send holds the desired
    // value on the marketplace and is not due. Option E (11 Dec 2026): the running pipeline also sends the value in flight a
    // second time (duplicates), and once every send has answered with never more than two out at once, a trusted confirmed
    // value is the one the marketplace holds.
    [Fact]
    public void Random_event_sequences_never_leave_a_trusted_difference_unsent_and_drain_to_the_desired_value()
    {
        var random = new Random(20261205);
        for (var round = 0; round < 3000; round++)
        {
            var sim = new Simulation(random);
            var steps = random.Next(5, 40);
            for (var step = 0; step < steps; step++)
            {
                sim.Step();
                sim.AssertNoSilentDifference();
            }
            sim.Drain();
            sim.AssertNoSilentDifference();
            Assert.False(NeedsSend(sim.Lane, Code), $"round {round}: still due after the drain");
            Assert.Equal(sim.Lane.Desired!.Value.A, sim.Marketplace);
            Assert.True(OfferConfirmedStates.Trusted(sim.Lane.Confirmed.State), $"round {round}: {sim.Lane.Confirmed.State}");
        }
    }

    private sealed class Simulation(Random random)
    {
        private sealed record Job(Guid Id, long Version, decimal Value)
        {
            public bool Landed { get; set; }
        }

        private readonly List<Job> jobs = [];
        // The most sends out (not yet answered) at one time: the model holds one pending mark, so three or more out at once is
        // modelled only approximately (OverlapPending; a third send may be forgotten, today as before option E).
        private int mostOut;
        public OfferLane Lane = Synced(5);
        public decimal Marketplace = 5;
        private DateTimeOffset now = T0;

        public void Step()
        {
            now = now.AddMinutes(1);
            switch (random.Next(6))
            {
                case 0: Lane = Want(Lane, random.Next(3, 8)); break;
                case 1:
                    // The running pipeline sends the value in flight once more (a reconcile and a manual change, option E).
                    if (Lane.InFlight is { Phase: not OfferInFlightPhases.Claimed } inFlight && random.Next(3) == 0) Duplicate(inFlight);
                    // A dispatch: sends when due; overlaps a send in flight only sometimes (K2 undecided).
                    else if (NeedsSend(Lane, Code) && (Lane.InFlight is null || random.Next(2) == 0)) Dispatch();
                    break;
                case 2:
                    // The marketplace applies a waiting job, in any order.
                    if (jobs.Where(job => !job.Landed).ToList() is { Count: > 0 } waiting)
                    {
                        var job = waiting[random.Next(waiting.Count)];
                        job.Landed = true;
                        Marketplace = job.Value;
                    }
                    break;
                default:
                    if (jobs.Count > 0) Report(jobs[random.Next(jobs.Count)]);
                    break;
            }
        }

        private void Dispatch()
        {
            var job = new Job(Guid.NewGuid(), Lane.DesiredVersion, Lane.Desired!.Value.A);
            jobs.Add(job);
            mostOut = Math.Max(mostOut, jobs.Count);
            // Half the dispatches claim the lane before they send (the F1 path), the others submit directly (the F0 shadow).
            if (random.Next(2) == 0)
            {
                var (claimed, taken) = Claim(Lane, Code, job.Id, now);
                Assert.True(taken);
                Lane = claimed;
            }
            Lane = Submit(Lane, job.Id, job.Version, Q(job.Value), now);
        }

        private void Duplicate(OfferLaneInFlight inFlight)
        {
            var job = new Job(Guid.NewGuid(), inFlight.Version, inFlight.Value.A);
            jobs.Add(job);
            mostOut = Math.Max(mostOut, jobs.Count);
            Lane = Submit(Lane, job.Id, job.Version, Q(job.Value), now);
        }

        private void Report(Job job)
        {
            jobs.Remove(job);
            switch (random.Next(10))
            {
                case 0:
                    // Refused: nothing landed (a job that landed is reported applied).
                    if (job.Landed) goto default;
                    Lane = Rejected(Lane, job.Id, Q(job.Value), "REFUSED");
                    // A refusal of the desired value holds it; the owner then changes it (the refusal ends with the value).
                    if (Lane.RefusedHash is not null) Lane = Want(Lane, Lane.Desired!.Value.A + 10);
                    break;
                case 1:
                    if (job.Landed) goto default;
                    Lane = NotSent(Lane, job.Id, "NOT_SENT");
                    break;
                case 2:
                    // Uncertain: it landed already or never will.
                    if (!job.Landed && random.Next(2) == 0) { job.Landed = true; Marketplace = job.Value; }
                    Lane = Unknown(Lane, job.Id, "UNKNOWN");
                    break;
                default:
                    if (!job.Landed) { job.Landed = true; Marketplace = job.Value; }
                    Lane = Applied(Lane, job.Id, job.Version, Q(job.Value), Code, now);
                    break;
            }
        }

        // Every outstanding job reports, then sends go one at a time until the lane is quiet.
        public void Drain()
        {
            while (jobs.Count > 0) Report(jobs[0]);
            for (var guard = 0; guard < 20 && NeedsSend(Lane, Code); guard++)
            {
                Dispatch();
                var job = jobs[0];
                job.Landed = true;
                Marketplace = job.Value;
                jobs.Clear();
                Lane = Applied(Lane, job.Id, job.Version, Q(job.Value), Code, now);
            }
        }

        public void AssertNoSilentDifference()
        {
            if (Lane.InFlight is null && OfferConfirmedStates.Trusted(Lane.Confirmed.State) && Lane.Confirmed.Value != Lane.Desired && Lane.RefusedHash is null)
                Assert.True(NeedsSend(Lane, Code), "a trusted confirmed value differs from the desired one and the lane is not due");
            // Every send answered, never more than two out at once: a trusted confirmed value is what the marketplace holds (option E
            // must never confirm a value an older send overwrote).
            if (jobs.Count == 0 && mostOut <= 2 && OfferConfirmedStates.Trusted(Lane.Confirmed.State) && Lane.Confirmed.Value is { } confirmed)
                Assert.True(confirmed.A == Marketplace, $"trusted {confirmed} while the marketplace holds {Marketplace}");
        }
    }
}
