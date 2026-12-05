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

    // §7: random sequences of panel changes, sends (overlapping or not), results in any order and timeouts against a
    // simulated marketplace. A job's effect lands on the marketplace at most once and never after its own result was read
    // as uncertain (an uncertain send either landed before or never). Invariants: at no step is a lane quiet while its
    // trusted confirmed value differs from the desired one; once the sends drain, every lane that may send holds the desired
    // value on the marketplace and is not due.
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
                    // A dispatch: sends when due; overlaps a send in flight only sometimes (K2 undecided).
                    if (NeedsSend(Lane, Code) && (Lane.InFlight is null || random.Next(2) == 0)) Dispatch();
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
        }
    }
}
