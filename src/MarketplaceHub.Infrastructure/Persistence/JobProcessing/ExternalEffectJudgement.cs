using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a read of the marketplace says about an action whose answer was unclear. "Not applied" needs the read to show the
// state the action would have changed; a read that leaves it out (no package, no status, no carrier) or shows the
// marketplace still deciding is unknown, never "not applied".
internal static class ExternalEffectJudgement
{
    // Picking moves the package out of New; a cargo provider change leaves the new provider on it. read: the package as
    // this read brought it, null when the order came without it; status and cargoProvider: as stored after the read.
    public static EffectVerdict Package(string? action, string? expectedValue, RemotePackage? read, ShipmentPackageStatus status, string? cargoProvider)
    {
        if (action == "PICKING")
        {
            if (LeftNew(status)) return EffectVerdict.Applied;
            return status is ShipmentPackageStatus.New or ShipmentPackageStatus.PaymentPending && !string.IsNullOrWhiteSpace(read?.RawStatus)
                ? EffectVerdict.NotApplied : EffectVerdict.Unknown;
        }
        if (string.Equals(cargoProvider, expectedValue, StringComparison.OrdinalIgnoreCase)) return EffectVerdict.Applied;
        return string.IsNullOrWhiteSpace(read?.CargoProviderExternalId) ? EffectVerdict.Unknown : EffectVerdict.NotApplied;
    }

    // Picked, or past it. A held package and a status word the panel does not know say neither.
    public static bool LeftNew(ShipmentPackageStatus status) =>
        status is not (ShipmentPackageStatus.New or ShipmentPackageStatus.PaymentPending or ShipmentPackageStatus.OnHold or ShipmentPackageStatus.ManualReview);

    // The lines a return decision covers, each with a status of its own.
    public static EffectVerdict ReturnLines(IReadOnlyCollection<string?> lineStatuses) =>
        lineStatuses.Any(ReturnLineStatusPolicy.IsUnderMarketplaceReview) ? EffectVerdict.Unknown
        : lineStatuses.Any(ReturnLineStatusPolicy.IsActionable) ? EffectVerdict.NotApplied
        : EffectVerdict.Applied;

    public static EffectVerdict ReturnClaim(ReturnClaimStatus status, string? rawStatus) =>
        status == ReturnClaimStatus.Suspended ? EffectVerdict.Unknown
        : status is not (ReturnClaimStatus.ActionRequired or ReturnClaimStatus.Requested) ? EffectVerdict.Applied
        : ReturnLineStatusPolicy.IsUnderMarketplaceReview(rawStatus) ? EffectVerdict.Unknown
        : EffectVerdict.NotApplied;

    // A decision a claim read has settled already: confirmed, or decided the other way on the marketplace. The check of its
    // request must not reopen or fail it.
    public static bool IsSettled(ReturnDecision decision) =>
        decision.Status == "SUCCEEDED" || decision.Status == "MANUAL_REVIEW" && decision.ErrorCode == ReturnBulkActionPolicy.ReadbackConflictCode;
}
