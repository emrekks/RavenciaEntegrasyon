namespace MarketplaceHub.Application;

// The picture archive (phase 1, 6 Dec 2026): the tenant's own jobs, not tied to a connection. ARCHIVE copies the originals of
// linked pictures (PRODUCT_MEDIA_URL) that have no archived copy yet, or whose retry is due; VERIFY re-reads a rolling share of
// the archive files and asks a rolling share of the sources whether they still serve the same bytes. Neither changes what the
// panel shows or what a marketplace receives.
public static class ProductMediaJobTypes
{
    public const string Archive = "PRODUCT_MEDIA_ARCHIVE";
    public const string Verify = "PRODUCT_MEDIA_ARCHIVE_VERIFY";

    public static bool IsProductMediaJob(string? jobType) => jobType is Archive or Verify;
}

// The archive's state for one tenant, counted from ops.file_asset_archives against the active linked pictures. Pending: an
// active picture without a record yet. Failed: by reason. SourceGone: never archived and the source answers "not found".
// ArchivedSourceGone: archived, but the source no longer serves it (our copy is the only one). Bytes: every stored version.
// NotVerifiedOriginal: archived from edge copies only (NOT_VERIFIED_ORIGINAL), until the verified original replaces it.
public sealed record ProductMediaArchiveSummary(
    int Total,
    int Archived,
    int Pending,
    int Failed,
    IReadOnlyDictionary<string, int> FailedByReason,
    int SourceGone,
    int ArchivedSourceGone,
    int SourceChanged,
    int Damaged,
    long Bytes,
    int NotVerifiedOriginal = 0);
