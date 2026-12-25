using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The shrink guard of every reference list (Kuyruk Faz 1B for the brand list, 27 Nov 2026; 28-2, 24 Dec 2026: the category, field
// and value lists too). A complete read may lack at most
//   max(50 rows, lists up to 100,000: min(20 %, 2,000 rows); larger lists: 2 %)
// of the list it would replace. The category, field and value lists have a floor of 5 rows instead of 50: they are short, and with 50 a
// value list of 40 could lose 39 without a word. A short page that ends a read early must never delete a large part of a big list (Trendyol ~820k
// brands: at most ~16k), nor send the mappings of a category tree to the archive; a short list may still lose a few entries for real.
// More is an unreliable read: nothing is written, an issue is raised, and only the owner's "Küçülmeyi Onayla" lets the next read apply
// it (once, 48 h). Shopify's categories are the store's own product types and stay outside (ReferenceSyncService.SyncReferences).
internal sealed class ReferenceListShrink(AppDbContext db, IssueRecorder? issues, SharedReferenceStore? sharedStore, Guid? jobId)
{
    internal const string Code = "REFERENCE_LIST_SHRANK";
    internal const string Brands = "BRANDS";
    internal const int MinimumRows = 50;
    internal const int ShortListMinimumRows = 5;
    internal const int LargeSize = 100_000;
    internal const int SmallDropCap = 2_000;
    internal static readonly TimeSpan ApprovalLifetime = TimeSpan.FromHours(48);

    internal static string IssuePrefix(Guid connectionId) => $"reference-list-shrank:{connectionId:N}:";

    internal static string IssueKey(Guid connectionId, string resourceType = Brands, string scope = "") =>
        $"{IssuePrefix(connectionId)}{resourceType}{(scope.Length == 0 ? "" : $":{scope}")}";

    // The list as the owner knows it: how the sentence starts, what was not deleted and where the approval waits.
    internal sealed record Label(string List, string Kept, string Where);

    internal static readonly Label BrandLabel = new("Marka listesi", "hiçbir marka silinmedi", "Eşleştirmeler › Marka Eşleme'de");
    private const string CategoryPage = "Eşleştirmeler › Kategori Eşleme'de";

    // How many entries a complete read may lack against a current list of currentCount (the shrink rule above).
    internal static int AllowedDrop(int currentCount, string resourceType) =>
        Math.Max(resourceType == Brands ? MinimumRows : ShortListMinimumRows, currentCount <= LargeSize ? Math.Min(currentCount / 5, SmallDropCap) : currentCount / 50);

    // Whether a complete read of readCount entries may replace a list of currentCount: not when it is empty or lacks more
    // than AllowedDrop (a marketplace answering a part of its list must never remove the rest).
    internal static bool IsTrustedSize(int readCount, int currentCount, string resourceType) =>
        readCount > 0 && currentCount - readCount <= AllowedDrop(currentCount, resourceType);

    // The owner's approval of a refused shrink: the shrink issue acknowledged (its LastSeenAt is the approval time) and
    // not older than ApprovalLifetime. The next successful apply resolves the issue, which uses it up.
    internal static bool IsLiveApproval(OperationalIssue? issue, DateTimeOffset now) =>
        issue is { Status: IssueStatus.Acknowledged } && now - issue.LastSeenAt <= ApprovalLifetime;

    internal static string Summary(int currentCount, int readCount) => Summary(BrandLabel, currentCount, readCount);

    internal static string Summary(Label label, int currentCount, int readCount)
    {
        var turkish = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
        var missingPercent = Math.Round(100.0 * (currentCount - readCount) / currentCount);
        return $"{label.List} {currentCount.ToString("N0", turkish)} kayıttan {readCount.ToString("N0", turkish)} kayda düştü (%{missingPercent} eksik). "
            + $"Okuma güvenilir sayılmadı: {label.Kept}, paneldeki liste korunuyor. Küçülme pazaryerinde gerçekse {label.Where} "
            + "«Küçülmeyi Onayla» ile sonraki okumanın bir kez uygulamasına izin verin (48 saat geçerli); değilse bir şey yapmanız gerekmez, "
            + "sonraki planlı okuma yeniden dener.";
    }

    // A complete read that lacks more of the current list than the shrink rule allows is not taken (unless the owner
    // approved the shrink): the stored list stays; the job's first tries are read again later (ReferenceListShrinkRetry), its
    // last raises the shrink issue (operational_issues) and ends blocked. Every write path asks here.
    public async Task RefuseUntrustedAsync(Guid tenantId, Guid connectionId, string resourceType, string scope, int currentCount, int readCount, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (IsTrustedSize(readCount, currentCount, resourceType)) return;
        if (IsLiveApproval(await IssueAsync(tenantId, connectionId, resourceType, scope, cancellationToken), now)) return;
        var label = await LabelAsync(tenantId, connectionId, resourceType, scope, cancellationToken);
        if (await ReferenceListShrinkRetry.RetryAsync(db, tenantId, jobId, label, currentCount, readCount, cancellationToken) is { } retry) throw new JobProcessingException(retry);
        var summary = Summary(label, currentCount, readCount);
        if (issues is not null)
        {
            await issues.RecordAsync(tenantId, IssueKey(connectionId, resourceType, scope), Code, summary, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        throw new JobProcessingException(JobExecutionResult.Blocked(Code, summary));
    }

    // D6: whether the store takes a read the connection's own list took: the read is trusted against the store's list it would replace
    // too (SharedReferenceHolders.ReplaceableCountAsync: none while another active connection reads it), or the owner approved the shrink
    // (asked before the read resolves the approval). Otherwise the connection keeps the read in its own rows and the store stays: the store
    // never shrinks without approval, and a read that did not shrink the connection's own list is never refused for the store's sake.
    public async Task<bool> StoreTakesAsync(Guid tenantId, Guid connectionId, string resourceType, string scope, int readCount, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (sharedStore is null) return false;
        var stored = await SharedReferenceHolders.ReplaceableCountAsync(db, tenantId, connectionId, resourceType, scope, now, cancellationToken);
        return stored == 0 || IsTrustedSize(readCount, stored, resourceType)
            || IsLiveApproval(await IssueAsync(tenantId, connectionId, resourceType, scope, cancellationToken), now);
    }

    // A category, field or value list as it was read, before anything is written: refused (thrown) when it is far below the list it
    // would replace; else whether the store takes it as well.
    public async Task<bool> HoldAsync(Guid tenantId, Guid connectionId, string resourceType, string scope, int readCount, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var baseline = await ConnectionReferenceRows.ShrinkBaselineAsync(db, sharedStore, tenantId, connectionId, resourceType, scope, now, cancellationToken);
        if (baseline > 0) await RefuseUntrustedAsync(tenantId, connectionId, resourceType, scope, baseline, readCount, now, cancellationToken);
        return await StoreTakesAsync(tenantId, connectionId, resourceType, scope, readCount, now, cancellationToken);
    }

    // The list was taken: its shrink issue closes, which uses an approval up.
    public Task ResolveAsync(Guid tenantId, Guid connectionId, string resourceType, string scope, DateTimeOffset now, CancellationToken cancellationToken) =>
        issues is null ? Task.CompletedTask : issues.ResolveAsync(tenantId, IssueKey(connectionId, resourceType, scope), now, cancellationToken);

    private Task<OperationalIssue?> IssueAsync(Guid tenantId, Guid connectionId, string resourceType, string scope, CancellationToken cancellationToken)
    {
        var key = IssueKey(connectionId, resourceType, scope);
        return db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenantId && x.DedupeKey == key)
            .OrderByDescending(x => x.LastSeenAt).FirstOrDefaultAsync(cancellationToken);
    }

    // The category and the field by the names the marketplace gives them; its own id where the stored lists do not name one.
    private async Task<Label> LabelAsync(Guid tenantId, Guid connectionId, string resourceType, string scope, CancellationToken cancellationToken)
    {
        if (resourceType == Brands) return BrandLabel;
        if (resourceType == "CATEGORIES") return new("Kategori listesi", "hiçbir kategori silinmedi", CategoryPage);
        var parts = scope.Split('/', 2);
        var category = await NameAsync("CATEGORIES", "", parts[0]);
        return resourceType == "ATTRIBUTE_VALUES" && parts.Length == 2
            ? new($"«{category}» kategorisindeki «{await NameAsync("CATEGORY_ATTRIBUTES", parts[0], parts[1])}» özelliğinin değer listesi", "hiçbir değer silinmedi", CategoryPage)
            : new($"«{category}» kategorisinin özellik listesi", "hiçbir özellik silinmedi", CategoryPage);

        async Task<string> NameAsync(string type, string listScope, string externalId) =>
            await db.ReferenceEntriesOf(tenantId)
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == type && x.ExternalId == externalId
                    && db.ReferenceSnapshots.Any(snapshot => snapshot.TenantId == tenantId && snapshot.Id == x.SnapshotId && snapshot.IsCurrent && snapshot.ScopeExternalId == listScope))
                .Select(x => x.Name).FirstOrDefaultAsync(cancellationToken) ?? externalId;
    }
}
