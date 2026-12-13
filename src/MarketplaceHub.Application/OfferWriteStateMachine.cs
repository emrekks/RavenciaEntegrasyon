using System.Globalization;

namespace MarketplaceHub.Application;

// The offer write model (plan of 5 Dec 2026, §3): per offer two lanes, STOCK and PRICE, each with a desired value D and its
// version, at most one send in flight F (job, version, value, phase) and a confirmed value C (value, state, version, code).
// Pure functions over immutable lanes, no database: the shadow (phase F0) and later the send pipeline fold the pipeline's
// events into a lane with them, and NeedsSend says whether the lane is due. In F0 nothing reads its answer to send.
public static class OfferLaneModes
{
    public const string Send = "SEND";
    // Hepsiburada fulfilment and n11depom keep the stock themselves: the stock lane never sends.
    public const string NotApplicableDepot = "NOT_APPLICABLE_DEPOT";
    // No MAIN stock row: nothing to send.
    public const string NoInventory = "NO_INVENTORY";
    // The offer cannot be sent as it is (another currency, no price PTT AVM or Trendyol takes): the send leaves it out.
    public const string Blocked = "BLOCKED";
}

public static class OfferConfirmedStates
{
    public const string None = "NONE";
    public const string Confirmed = "CONFIRMED";
    public const string Unknown = "UNKNOWN";
    public const string Ambiguous = "AMBIGUOUS";
    public const string Observed = "OBSERVED";
    // Seeded from the offer's LastSent* values (the running pipeline's own confirmation record).
    public const string Legacy = "LEGACY";

    // A value the lane may compare with. LEGACY is trusted as the running pipeline trusts it (its sends compare with the
    // same LastSent* values), so the shadow judges what the pipeline judges; NONE, UNKNOWN and AMBIGUOUS never equal anything.
    public static bool Trusted(string state) => state is Confirmed or Observed or Legacy;
}

public static class OfferInFlightPhases
{
    public const string Claimed = "CLAIMED";
    public const string Submitted = "SUBMITTED";
    // Submitted while another send of the lane was in flight or not yet reported: its own result cannot confirm alone.
    public const string Overlapped = "OVERLAPPED";
    // Submitted while exactly one other send of the lane was out and it carries the very same value (plan of 11 Dec 2026,
    // option E: a scheduled reconcile and a manual stock change sending one value twice). The older send is still remembered
    // (OverlapPending: it may land after a later value), but this send's own result confirms: whichever of the two lands
    // last, the marketplace holds that value.
    public const string Duplicate = "DUPLICATE";
}

public static class OfferHoldReasons
{
    public const string FirstPrice = "FIRST_PRICE";
    public const string Guard = "GUARD";
    public const string Baseline = "BASELINE";
    public const string OwnerHold = "OWNER_HOLD";
}

// The measurement rows of the shadow (offer_write_shadow_diffs.Kind).
public static class OfferWriteShadowDiffKinds
{
    // The pipeline settled or skipped a lane the model holds due (FS-1: a value equal to the confirmed one while another is
    // on its way).
    public const string LegacySettledShadowDue = "LEGACY_SETTLED_SHADOW_DUE";
    // The pipeline sent a lane the model holds not due (the model would miss a send: must stay 0 before F1).
    public const string LegacySentShadowIdle = "LEGACY_SENT_SHADOW_IDLE";
    // A send was submitted while another send of the same lane was still in flight.
    public const string ShadowInflightOverlap = "SHADOW_INFLIGHT_OVERLAP";
    // A send's result arrived after a newer version had been confirmed.
    public const string OutOfOrderResult = "OUT_OF_ORDER_RESULT";
    // A send ended uncertain while the pipeline's marks already name a newer version as sent (§1.8-1).
    public const string UnknownAfterSettle = "UNKNOWN_AFTER_SETTLE";
    // Seeding: the pipeline's marks say sent, but the value it last confirmed is not the desired one.
    public const string SeedMismatch = "SEED_MISMATCH";
    // Both the pipeline and the model leave a lane that could send quiet, the model only because it trusts a LEGACY value
    // (LastSent*) equal to the desired one: what F1 would rest on unproven.
    public const string IdleOnLegacy = "IDLE_ON_LEGACY";
    // The nightly read saw another value than the LEGACY one of a lane with nothing in flight: how often LastSent* is wrong.
    public const string LegacyVsObserved = "LEGACY_VS_OBSERVED";
    // F1 (the mirror): a result the pipeline saved as sent (LastSent*) and the model confirmed in the same transaction, and
    // the two hold different values or addresses afterwards. Must stay 0: each one is a path where the model and the pipeline
    // part, which F2 (readers moving to the model) would turn into a wrong number or a wrong send.
    public const string MirrorDiverged = "MIRROR_DIVERGED";
    // A deep nightly read of an AMBIGUOUS lane (plan of 11 Dec 2026, option A): one row per run and lane, its verdict VERIFIED
    // (the read saw the confirmed value after the last send: the lane is trusted again, VerifiedByRead) or DIFFERENT (the
    // marketplace holds another value: the lane stays AMBIGUOUS, a real difference to explain before F2).
    public const string AmbiguousVsObserved = "AMBIGUOUS_VS_OBSERVED";
    // F2 (OfferWriteDecision): a build whose platform decides from the model, where the model's answer was not used: it parted
    // from the legacy answer (the write fell back to legacy), the model had no readable row, or the offer has no code.
    public const string ModelDecision = "MODEL_DECISION";
}

// One lane's value: the stock (A) or the sale (A) and list (B) price.
public readonly record struct OfferLaneValue(decimal A, decimal? B = null)
{
    public static OfferLaneValue Stock(decimal quantity) => new(quantity);
    public static OfferLaneValue Price(decimal sale, decimal list) => new(sale, list);

    // Plan of 11 Dec 2026 (options E and A): two values of one lane are the same only when both are known and every part is
    // equal as a number (5 and 5.00 are one stock; a price is its sale AND its list price). Unknown stays unknown: a missing
    // value is never the same as anything. The currency is not part of the value: the caller says whether the two values
    // can be compared at all (OfferWriteStateMachine.Submit, Applied: comparable).
    public static bool Same(OfferLaneValue? left, OfferLaneValue? right) => left is { } a && right is { } b && a.A == b.A && a.B == b.B;

    public override string ToString() => B is { } b ? string.Create(CultureInfo.InvariantCulture, $"{A:0.####}/{b:0.####}") : A.ToString("0.####", CultureInfo.InvariantCulture);
}

public sealed record OfferLaneInFlight(Guid JobId, long Version, OfferLaneValue Value, string Phase, DateTimeOffset At);

public sealed record OfferLaneConfirmed(OfferLaneValue? Value, string State, long? Version, string? Code, DateTimeOffset? At)
{
    public static readonly OfferLaneConfirmed None = new(null, OfferConfirmedStates.None, null, null, null);
}

// Hash: the desired value's fingerprint (the price's is value based: rounded prices, currency, PTT AVM's VAT, never the
// price version); a refusal is held against it (RefusedHash).
public sealed record OfferLane(
    string Mode,
    OfferLaneValue? Desired,
    string? DesiredHash,
    long DesiredVersion,
    string? HoldReason,
    OfferLaneInFlight? InFlight,
    OfferLaneConfirmed Confirmed,
    long? SuppressedThrough,
    string? RefusedHash,
    bool OverlapPending,
    string? LastResult = null,
    string? LastErrorCode = null)
{
    public static OfferLane Empty(string mode = OfferLaneModes.Send) => new(mode, null, null, 0, null, null, OfferLaneConfirmed.None, null, null, false);
}

public static class OfferWriteStateMachine
{
    // A send in flight is given up this long after its poll window ended (event 9).
    public static readonly TimeSpan InFlightGrace = TimeSpan.FromMinutes(30);

    // Gönderilecek (plan §3, with Senaryo A's rule): the lane is due when it may send at all (SEND, no hold, past the
    // baseline, not the refused value) and the value the marketplace will hold (the one in flight if any, else the
    // confirmed one) is not the desired one or cannot be trusted. A send in flight carrying the desired value (or version) is
    // waited for. Whether a second send may go while one is in flight is the overlap rule (K2), not this function.
    // F2 (owner, 13 Dec 2026): an offer without a marketplace code is never due: it has no listing to write to (12 offers on
    // live, Hepsiburada 9 and PTT AVM 3, refused as ListingNotFound when tried); it is an "Eşleşme Yok" offer, not a retry loop.
    public static bool NeedsSend(OfferLane lane, string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || !MaySend(lane)) return false;
        if (lane.InFlight is { } inFlight) return inFlight.Version != lane.DesiredVersion && inFlight.Value != lane.Desired;
        return !OfferConfirmedStates.Trusted(lane.Confirmed.State) || lane.Confirmed.Value != lane.Desired
            || !string.Equals(lane.Confirmed.Code, code, StringComparison.Ordinal);
    }

    // The lane may carry its desired value at all (mode, hold, baseline, refusal); the ride-along of the price uses it too.
    public static bool MaySend(OfferLane lane) =>
        lane.Mode == OfferLaneModes.Send && lane.Desired is not null && lane.HoldReason is null
        && !(lane.SuppressedThrough is { } through && lane.DesiredVersion <= through)
        && !(lane.RefusedHash is not null && string.Equals(lane.RefusedHash, lane.DesiredHash, StringComparison.Ordinal));

    // Owner rule of 18 Nov 2026: a stock line carries the price in force even when the price lane itself is not due, unless
    // the price is held, refused or unknown.
    public static bool PriceRidesAlong(OfferLane stock, OfferLane price, string? code) =>
        NeedsSend(stock, code) && price.Mode == OfferLaneModes.Send && price.Desired is not null && price.HoldReason is null
        && !(price.RefusedHash is not null && string.Equals(price.RefusedHash, price.DesiredHash, StringComparison.Ordinal));

    // The value the marketplace is expected to hold once the send in flight lands (Senaryo A).
    public static OfferLaneValue? Expected(OfferLane lane) => lane.InFlight?.Value ?? lane.Confirmed.Value;

    // 1. PanelDeğişti: the desired value as computed now. A new value (or address of the value: its hash) is a new version;
    // the same value again is no change (5 → 6 → 5 is two versions, a projection bump that keeps 5 is none).
    public static OfferLane Desire(OfferLane lane, string mode, OfferLaneValue? desired, string? hash, string? holdReason = null)
    {
        var changed = lane.Desired != desired || !string.Equals(lane.DesiredHash, hash, StringComparison.Ordinal);
        return lane with
        {
            Mode = mode,
            Desired = desired,
            DesiredHash = hash,
            HoldReason = holdReason,
            DesiredVersion = changed ? lane.DesiredVersion + 1 : lane.DesiredVersion,
            // A refusal holds only its own value: a new value drops it.
            RefusedHash = changed ? null : lane.RefusedHash
        };
    }

    // 2. Sahiplenme: a dispatch takes a due lane for its job. Not due: nothing is taken (the row stays out of the batch).
    // Whether a lane may be taken while another job's send is in flight is the overlap rule (K2, the caller's). When it is,
    // the older send is not forgotten (COD-002, audit of 6 Dec 2026): taking its place in the flight would let the new job's
    // Submit see no overlap, so a late landing of the older value would be confirmed as the newer one. The overlap is kept
    // (OverlapPending) and the new send is submitted OVERLAPPED. Another job's mere claim (never sent) is simply taken over.
    public static (OfferLane Lane, bool Claimed) Claim(OfferLane lane, string? code, Guid jobId, DateTimeOffset at)
    {
        if (!NeedsSend(lane, code) || lane.Desired is not { } desired) return (lane, false);
        var olderSent = lane.InFlight is { } inFlight && inFlight.JobId != jobId && inFlight.Phase != OfferInFlightPhases.Claimed;
        return (lane with { InFlight = new(jobId, lane.DesiredVersion, desired, OfferInFlightPhases.Claimed, at), OverlapPending = lane.OverlapPending || olderSent }, true);
    }

    // 3. PartiGönderildi: the marketplace took the request carrying version `version` with `value`. Another job still in
    // flight on the lane, or an older one not yet reported, makes it an overlap (phase OVERLAPPED): the older one may land
    // after it, so its own result cannot confirm the value alone.
    // Option E (plan of 11 Dec 2026): when the one other send out carries the very same value (comparable: the caller can tell,
    // e.g. both prices in one currency), the send is a DUPLICATE, not an overlap: the older one stays remembered (OverlapPending)
    // but cannot change what lands last. With more sends out (OverlapPending already set) the chain stays an overlap.
    public static OfferLane Submit(OfferLane lane, Guid jobId, long version, OfferLaneValue value, DateTimeOffset at, bool comparable = true)
    {
        var other = lane.InFlight is { } inFlight && inFlight.JobId != jobId;
        var ownPhase = lane.InFlight?.JobId == jobId ? lane.InFlight.Phase : null;
        var duplicate = other ? comparable && !lane.OverlapPending && OfferLaneValue.Same(lane.InFlight!.Value, value)
            : ownPhase == OfferInFlightPhases.Duplicate;
        var overlapped = !duplicate && (other || lane.OverlapPending || ownPhase == OfferInFlightPhases.Overlapped);
        var phase = duplicate ? OfferInFlightPhases.Duplicate : overlapped ? OfferInFlightPhases.Overlapped : OfferInFlightPhases.Submitted;
        return lane with { InFlight = new(jobId, version, value, phase, at), OverlapPending = lane.OverlapPending || other };
    }

    // 4. SonuçUygulandı: the marketplace applied `value` (version `version`) of job `jobId` to `code`. The job in flight
    // confirms it unless it overlapped another send; an older job reporting while a newer one is in flight or after it was
    // confirmed leaves the value AMBIGUOUS, so the desired value goes once more without an overlap (proof send).
    // Option E (plan of 11 Dec 2026): a result that cannot have changed what lands last is no ambiguity. A DUPLICATE confirms;
    // an older job reporting the value of the newer send in flight (a DUPLICATE, or one that overlapped nothing still out)
    // confirms; the older job of a DUPLICATE reporting after it, with the value and address it confirmed, keeps it; an older
    // version reporting the confirmed value and address changes nothing. Any other value, or one that cannot be compared
    // (comparable: false), stays as before.
    public static OfferLane Applied(OfferLane lane, Guid jobId, long? version, OfferLaneValue value, string? code, DateTimeOffset at, bool comparable = true)
    {
        var current = lane.InFlight?.JobId == jobId;
        var carried = version ?? (current ? lane.InFlight!.Version : lane.Confirmed.Version ?? 0);
        var stale = lane.Confirmed.Version is { } confirmedVersion && carried < confirmedVersion && lane.Confirmed.State != OfferConfirmedStates.None;
        var asConfirmed = comparable && OfferLaneValue.Same(lane.Confirmed.Value, value) && string.Equals(lane.Confirmed.Code, code, StringComparison.Ordinal);
        if (current)
        {
            var overlapped = lane.InFlight!.Phase != OfferInFlightPhases.Duplicate && (lane.InFlight.Phase == OfferInFlightPhases.Overlapped || lane.OverlapPending);
            var confirmed = stale ? asConfirmed ? lane.Confirmed : lane.Confirmed with { State = OfferConfirmedStates.Ambiguous }
                : new OfferLaneConfirmed(value, overlapped ? OfferConfirmedStates.Ambiguous : OfferConfirmedStates.Confirmed, carried, code, at);
            return lane with { InFlight = null, Confirmed = confirmed, LastResult = "APPLIED", LastErrorCode = null };
        }
        // Not the job in flight: the older job of an overlap (it has reported now), or a send the model did not see go.
        var ambiguous = lane.InFlight is { } newer
            ? !(comparable && OfferLaneValue.Same(newer.Value, value) && (newer.Phase == OfferInFlightPhases.Duplicate || newer.Phase != OfferInFlightPhases.Overlapped && !lane.OverlapPending))
            : lane.OverlapPending && !(asConfirmed && lane.Confirmed.State == OfferConfirmedStates.Confirmed && lane.LastResult == "APPLIED");
        var keep = stale && asConfirmed && (lane.InFlight is null || !ambiguous);
        var older = keep ? lane.Confirmed
            : stale ? lane.Confirmed with { State = OfferConfirmedStates.Ambiguous }
            : new OfferLaneConfirmed(value, ambiguous ? OfferConfirmedStates.Ambiguous : OfferConfirmedStates.Confirmed, carried, code, at);
        return lane with { Confirmed = older, OverlapPending = false, LastResult = "APPLIED", LastErrorCode = null };
    }

    // 5. SonuçReddedildi: a final refusal of `value`. The confirmed value stays; the refused value is not sent again by
    // itself while it is the desired one. The older job of an overlap refused: the newer one's result stands alone.
    public static OfferLane Rejected(OfferLane lane, Guid jobId, OfferLaneValue? value, string? errorCode)
    {
        var refusedValue = value ?? (lane.InFlight?.JobId == jobId ? lane.InFlight.Value : null);
        var ended = Ended(lane, jobId);
        var refused = refusedValue is { } refusal && refusal == lane.Desired ? lane.DesiredHash : lane.RefusedHash;
        return ended with { RefusedHash = refused, LastResult = "REJECTED", LastErrorCode = errorCode };
    }

    // 8. NOT_SENT (a send cut off part-way): nothing reached the marketplace.
    public static OfferLane NotSent(OfferLane lane, Guid jobId, string? errorCode) =>
        Ended(lane, jobId) with { LastResult = "NOT_SENT", LastErrorCode = errorCode };

    // A job that ended without applying anything. The job in flight leaves the flight. The older job of an overlap ends the
    // overlap: a newer send still in flight now stands alone, and a newer value already applied (AMBIGUOUS only because of
    // this job) is confirmed.
    private static OfferLane Ended(OfferLane lane, Guid jobId)
    {
        if (lane.InFlight?.JobId == jobId) return lane with { InFlight = null };
        if (!lane.OverlapPending) return lane;
        // A newer send that is only claimed stays claimed (it has not gone; review of 7 Dec 2026).
        if (lane.InFlight is { } newer)
            return lane with { OverlapPending = false, InFlight = newer.Phase == OfferInFlightPhases.Claimed ? newer : newer with { Phase = OfferInFlightPhases.Submitted } };
        var confirmed = lane.Confirmed.State == OfferConfirmedStates.Ambiguous ? lane.Confirmed with { State = OfferConfirmedStates.Confirmed } : lane.Confirmed;
        return lane with { OverlapPending = false, Confirmed = confirmed };
    }

    // 6. SonuçBelirsiz (no line in the answer, the poll window passed, an unreadable status, an unclear last attempt): the
    // marketplace may hold the value or not, so the confirmed value cannot be trusted and the lane is due again. A newer
    // send in flight keeps its overlap (this one may still have landed after it).
    // The older job of an overlap ending uncertain while the newer one is only claimed (review of 7 Dec 2026): the older send
    // may still land after the newer one goes, so the claim carries the overlap with it (OVERLAPPED, its Submit keeps it) once
    // OverlapPending, which waits for the older job's report, ends here.
    public static OfferLane Unknown(OfferLane lane, Guid jobId, string? errorCode)
    {
        var current = lane.InFlight?.JobId == jobId;
        var claimAfterOlder = !current && lane.OverlapPending && lane.InFlight is { Phase: OfferInFlightPhases.Claimed } claim ? claim with { Phase = OfferInFlightPhases.Overlapped } : null;
        return lane with
        {
            InFlight = current ? null : claimAfterOlder ?? lane.InFlight,
            OverlapPending = current && lane.OverlapPending,
            Confirmed = lane.Confirmed with { State = OfferConfirmedStates.Unknown },
            LastResult = "UNKNOWN",
            LastErrorCode = errorCode
        };
    }

    // 7. TekrarİsteğiReddi (Trendyol 15 minutes, PTT AVM five): the send stays in flight and is tried again after the window,
    // unless the value is the one the marketplace confirmed for the same code (only a CONFIRMED value counts).
    public static OfferLane RepeatRefused(OfferLane lane, Guid jobId, OfferLaneValue value, string? code, DateTimeOffset at)
    {
        if (lane.Confirmed.State == OfferConfirmedStates.Confirmed && lane.Confirmed.Value == value && string.Equals(lane.Confirmed.Code, code, StringComparison.Ordinal))
            return Applied(lane, jobId, lane.InFlight?.JobId == jobId ? lane.InFlight.Version : lane.Confirmed.Version, value, code, at);
        return lane with { LastResult = "REPEAT_REFUSED" };
    }

    // 9. ZamanAşımı: a send in flight whose job died, was cancelled or got lost (the caller checks the job is not active).
    // Submitted: it may have landed (UNKNOWN); only claimed: it never went (the confirmed value stays). An overlap whose
    // older job never reported ends with the window too, so a lost job cannot keep every later result ambiguous.
    public static OfferLane TimedOut(OfferLane lane, DateTimeOffset now, TimeSpan pollDeadline)
    {
        if (lane.InFlight is not { } inFlight)
            return lane.OverlapPending && (lane.Confirmed.At ?? DateTimeOffset.MinValue) + pollDeadline + InFlightGrace <= now ? lane with { OverlapPending = false } : lane;
        if (inFlight.At + pollDeadline + InFlightGrace > now) return lane;
        var submitted = inFlight.Phase != OfferInFlightPhases.Claimed;
        return lane with
        {
            InFlight = null,
            OverlapPending = false,
            Confirmed = submitted ? lane.Confirmed with { State = OfferConfirmedStates.Unknown } : lane.Confirmed,
            LastResult = submitted ? "TIMED_OUT" : lane.LastResult
        };
    }

    // 10. GeceOkumasıFarklıGördü (K4): what the nightly read saw becomes the confirmed value only when nothing was in flight
    // and no order moved the variant after the read; F0–F1 pass updateConfirmed: false (observation only).
    public static OfferLane Observed(OfferLane lane, OfferLaneValue? seen, string? code, DateTimeOffset at, bool orderActivityAfterRead, bool updateConfirmed)
    {
        if (!updateConfirmed || seen is not { } value || lane.InFlight is not null || orderActivityAfterRead) return lane;
        return lane with { Confirmed = new(value, OfferConfirmedStates.Observed, lane.Confirmed.Version, code, at) };
    }

    // 13. OkumaDoğruladı (plan of 11 Dec 2026, option A; the narrow form of K4): an AMBIGUOUS lane is trusted again (OBSERVED)
    // when a deep nightly read saw the marketplace hold exactly its confirmed value at the address it was confirmed for, the
    // read began at least ReadAfterSendMargin after the last send of the lane had landed (lastSendAt: the latest submit or result of any send of the offer,
    // DateTimeOffset.MaxValue while one is still out), and nothing is in flight or pending. The value, version, code and time
    // stay as they are: the read only removes the doubt, it never writes a value. Anything else (another value, no value read,
    // a state other than AMBIGUOUS such as UNKNOWN or NONE, a send during the read) leaves the lane as it is.
    // ReadAfterSendMargin: a marketplace's read API may answer from a cache or a replica that lags its writes, so a send that
    // ended shortly before the read began may not be in what the read saw (an older value equal to the confirmed one would
    // then be taken as proof). The last send and the confirmation must lie at least this long before the read began; inside
    // the margin the lane stays AMBIGUOUS and the next night tries again (as MarketplaceComparisonPolicy.OrderActivityMargin).
    public static readonly TimeSpan ReadAfterSendMargin = TimeSpan.FromMinutes(15);

    public static OfferLane VerifiedByRead(OfferLane lane, OfferLaneValue? seen, string? code, DateTimeOffset readStartedAt, DateTimeOffset? lastSendAt)
    {
        if (lane.Confirmed.State != OfferConfirmedStates.Ambiguous || lane.InFlight is not null || lane.OverlapPending) return lane;
        if (code is null || !string.Equals(lane.Confirmed.Code, code, StringComparison.Ordinal) || !OfferLaneValue.Same(lane.Confirmed.Value, seen)) return lane;
        var settledBy = readStartedAt - ReadAfterSendMargin;
        if (lane.Confirmed.At is not { } confirmedAt || confirmedAt > settledBy || lastSendAt is { } sent && sent > settledBy) return lane;
        return lane with { Confirmed = lane.Confirmed with { State = OfferConfirmedStates.Observed } };
    }

    // 11. AdresDeğişti (ChannelOfferSendMarks.Reset): what was confirmed at the old address says nothing of the new one.
    public static OfferLane Readdressed(OfferLane lane) => lane with { Confirmed = OfferLaneConfirmed.None, RefusedHash = null };

    // 12. YazmaAçıldı (decision B): the desired values at the moment the writes open never go by themselves; the confirmed
    // values are unknown from here on, except a price known without a code (read from the marketplace), which stays.
    public static OfferLane Baseline(OfferLane lane) => lane with
    {
        SuppressedThrough = lane.DesiredVersion,
        Confirmed = lane.Confirmed.Code is null && lane.Confirmed.Value is not null ? lane.Confirmed : OfferLaneConfirmed.None
    };
}
