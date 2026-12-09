using System.Text.Json;
using System.Text.Json.Serialization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// PRF-011: an hourly check's read keeps its "same" results out of marketplace_comparison_rows. What a "same" row carried that
// anything reads is kept per page in catalog.marketplace_comparison_same_pages (MarketplaceComparisonSamePage): the variant,
// its listing's rank and code (the second listings and Shopify's re-read check of later pages), the marketplace stock and
// the cells (a later better listing turns it into a second listing; the plan's difference set and K9's proof read the cells).
// Every reader takes both: the rows and these results, so a read whose rows were written before (or with KeepSameRows) and
// one kept here give the same answers.
internal sealed class MarketplaceComparisonSameLedger
{
    internal sealed record Entry(
        [property: JsonPropertyName("v")] Guid VariantId,
        [property: JsonPropertyName("r")] int Rank,
        [property: JsonPropertyName("c")] string? ExternalCode,
        [property: JsonPropertyName("m")] string? MarketplaceValue,
        [property: JsonPropertyName("k")] IReadOnlyList<MarketplaceComparisonCell> Cells);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Guid tenantId;
    private readonly Guid runId;
    private readonly Dictionary<Guid, (Entry Entry, MarketplaceComparisonSamePage? Page)> byVariant = [];
    private readonly Dictionary<Guid, List<Entry>> pages = [];
    private readonly HashSet<MarketplaceComparisonSamePage> changed = new(ReferenceEqualityComparer.Instance);
    private readonly List<Entry> added = [];

    private MarketplaceComparisonSameLedger(Guid tenantId, Guid runId)
    {
        this.tenantId = tenantId;
        this.runId = runId;
    }

    // The run's kept results, tracked (a result that becomes a second listing leaves its page).
    internal static async Task<MarketplaceComparisonSameLedger> LoadAsync(AppDbContext db, Guid tenantId, Guid runId, CancellationToken cancellationToken)
    {
        var ledger = new MarketplaceComparisonSameLedger(tenantId, runId);
        foreach (var page in await db.MarketplaceComparisonSamePages.Where(x => x.TenantId == tenantId && x.RunId == runId).OrderBy(x => x.Id).ToListAsync(cancellationToken))
        {
            var entries = Parse(page.Entries);
            ledger.pages[page.Id] = entries;
            foreach (var entry in entries) ledger.byVariant.TryAdd(entry.VariantId, (entry, page));
        }
        return ledger;
    }

    internal bool TryGet(Guid variantId, out Entry entry)
    {
        var found = byVariant.TryGetValue(variantId, out var kept);
        entry = kept.Entry;
        return found;
    }

    internal IEnumerable<Guid> VariantIds => byVariant.Keys;

    internal IEnumerable<string> ExternalCodes => byVariant.Values.Select(x => x.Entry.ExternalCode).Where(code => code is not null).Select(code => code!);

    // A "same" result of the page being read; stored with the page (Flush).
    internal void Add(Entry entry)
    {
        added.Add(entry);
        byVariant[entry.VariantId] = (entry, null);
    }

    // A result that is no longer the variant's compared one (a better listing came later).
    internal void Remove(Guid variantId)
    {
        if (!byVariant.Remove(variantId, out var kept)) return;
        if (kept.Page is null) { added.Remove(kept.Entry); return; }
        pages[kept.Page.Id].Remove(kept.Entry);
        changed.Add(kept.Page);
    }

    // Puts this page's results into the context: a new record for the page's own, the records a result left rewritten (or
    // removed when empty). Saved by the caller with the page's rows and cursor.
    internal void Flush(AppDbContext db, DateTimeOffset now)
    {
        foreach (var page in changed)
        {
            var entries = pages[page.Id];
            if (entries.Count == 0) { db.MarketplaceComparisonSamePages.Remove(page); pages.Remove(page.Id); continue; }
            page.Entries = JsonSerializer.Serialize(entries, Json);
            page.Count = entries.Count;
        }
        changed.Clear();
        if (added.Count == 0) return;
        var record = new MarketplaceComparisonSamePage { Id = Guid.CreateVersion7(), TenantId = tenantId, RunId = runId, Count = added.Count, Entries = JsonSerializer.Serialize(added, Json), CreatedAt = now.ToUniversalTime() };
        db.MarketplaceComparisonSamePages.Add(record);
        pages[record.Id] = [.. added];
        foreach (var entry in added) byVariant[entry.VariantId] = (entry, record);
        added.Clear();
    }

    // How many "same" results the run keeps here.
    internal static async Task<int> CountAsync(AppDbContext db, Guid tenantId, Guid runId, CancellationToken cancellationToken) =>
        await db.MarketplaceComparisonSamePages.Where(x => x.TenantId == tenantId && x.RunId == runId).SumAsync(x => (int?)x.Count, cancellationToken) ?? 0;

    // Every "same" result the run keeps here.
    internal static async Task<List<Entry>> EntriesAsync(AppDbContext db, Guid tenantId, Guid runId, CancellationToken cancellationToken) =>
        (await db.MarketplaceComparisonSamePages.AsNoTracking().Where(x => x.TenantId == tenantId && x.RunId == runId).OrderBy(x => x.Id).Select(x => x.Entries).ToListAsync(cancellationToken))
            .SelectMany(Parse).ToList();

    // Puts the "same" results of a whole read here at once (a read written outside the job: tests, tools).
    internal static void AddRead(AppDbContext db, Guid tenantId, Guid runId, IReadOnlyList<Entry> entries, DateTimeOffset now)
    {
        if (entries.Count == 0) return;
        db.MarketplaceComparisonSamePages.Add(new MarketplaceComparisonSamePage
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            RunId = runId,
            Count = entries.Count,
            Entries = JsonSerializer.Serialize(entries, Json),
            CreatedAt = now.ToUniversalTime(),
        });
    }

    // A record that cannot be read fails the read or the plan: a lost "same" result would count as no result (and be sent).
    private static List<Entry> Parse(string json) =>
        JsonSerializer.Deserialize<List<Entry>>(json, Json) ?? throw new InvalidOperationException("Karşılaştırmanın aynı sonuç kaydı okunamadı.");
}
