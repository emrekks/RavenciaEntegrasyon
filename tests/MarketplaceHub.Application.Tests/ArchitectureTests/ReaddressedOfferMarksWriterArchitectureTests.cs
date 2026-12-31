using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 (big job 7, phase F5a, 19 Dec 2026): K-3 (a re-addressed variant link unsends its offers) is applied by the writer, right
// before its save (ChannelOfferSendMarks.SettleAsync); AppDbContext's ReaddressedOfferMarksCheck only checks that it did and, until
// phase F5b, settles a link no writer did as the old step did (with a warning). This pins the writers: every file of src that writes a
// variant link's address (ExternalId, ExternalBarcode, ExternalSku or VariantId assigned on a link, or a link removed) is named with
// the file(s) whose save settles what it wrote, and those files call SettleAsync. A new writer fails here until it is named and its save
// settles, so phase F5b can turn the fallback into a refusal without a writer the scan never saw.
public sealed partial class ReaddressedOfferMarksWriterArchitectureTests
{
    private const string Persistence = "src/MarketplaceHub.Infrastructure/Persistence/";
    private const string Context = Persistence + "AppDbContext.cs";
    private const string ModelSave = Persistence + "JobProcessing/CatalogImportService.ProductImportMapping.cs";

    // Writer → the files whose save settles what it wrote (the save that follows the write in the same unit of work).
    private static readonly Dictionary<string, string[]> Writers = new(StringComparer.Ordinal)
    {
        // PTT AVM's model mapping (PttAvmProductMapping.ApplyAsync, Refresh) re-keys and removes links: the model's save (SaveModelLinksAsync) settles them.
        [Persistence + "JobProcessing/PttAvmProductMapping.cs"] = [ModelSave],
        // The variant upsert moves a link to its variant and gives a "listing:" placeholder the read id (no re-address): the model's save.
        [Persistence + "JobProcessing/CatalogImportService.ProductImportVariants.cs"] = [ModelSave],
        // UnlinkMissingListingAsync removes the links of a card the marketplace no longer has; its caller settles before the save.
        [Persistence + "JobProcessing/ProductJobService.ProductCreate.cs"] = [Persistence + "JobProcessing/ProductJobService.ProductCreate.cs"],
        // UpsertMarketplaceVariantLink gives a Trendyol placeholder the approved variant id: the approval check's save settles it. The
        // product link's id (ReplacePlaceholderProductLink) and EnsureLiveListingLink's "listing:" placeholder are no variant re-address.
        [Persistence + "JobProcessing/ProductJobService.ProductLinks.cs"] = [Persistence + "JobProcessing/ProductApprovalReconciler.cs"],
        // RekeyHepsiburadaVariantLinks settles before its own save; RecordVariantLinkCodes' barcodes and stock codes go with the model's save.
        // MoveToListedIdAsync (a Hepsiburada listing opened again under a new hbSku) is settled by the lookup that found it (RunListingLookups).
        [Persistence + "JobProcessing/VariantLinkBookkeeping.cs"] = [Persistence + "JobProcessing/VariantLinkBookkeeping.cs", ModelSave, Persistence + "JobProcessing/ListingVerificationService.cs"],
        // The product editor's codes: the links it removes are settled before the save that removes them.
        [Persistence + "ProductMarketplaceCodesService.cs"] = [Persistence + "ProductMarketplaceCodesService.cs"],
    };

    // Files the wider scan reads that write no link address (the assignment is on another type that carries the same name).
    private static readonly Dictionary<string, string> NotLinkWrites = new(StringComparer.Ordinal)
    {
        // ChannelListingVariant.ExternalSku and ExternalBarcode: the codes a publication sends, not a link's address.
        [Persistence + "CatalogPublicationService.cs"] = "ChannelListingVariant codes",
        // OrderLine.VariantId: an order line rematched to a panel variant; the file only reads links.
        [Persistence + "JobProcessing/OrderIngestionService.OrderLineAllocation.cs"] = "OrderLine.VariantId",
    };

    // A link's address assigned on a variable that names a link (link, variantLink, existingVariantLink…) or PTT AVM's `own`, or a link
    // removed through the set. Comments and strings are blanked first (ArchitectureSource).
    [GeneratedRegex(@"(?<![\w.])(?:\w*[Ll]ink\w*|own)\s*\.\s*(?:ExternalId|ExternalBarcode|ExternalSku|VariantId)\s*=(?![=>])|MarketplaceVariantLinks\s*\.\s*Remove(?:Range)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex LinkAddressWrite();

    // F5b prep, wider (any file): a barcode or stock code assigned on any variable (only links and channel listing variants carry them).
    [GeneratedRegex(@"\.\s*(?:ExternalBarcode|ExternalSku)\s*=(?![=>])", RegexOptions.CultureInvariant)]
    private static partial Regex CodeWrite();

    // F5b prep, wider (a file that names MarketplaceVariantLink): an id or variant assigned on any variable (existing, target…), a row
    // removed through the context, an entry marked Deleted, or values copied into an entry.
    [GeneratedRegex(@"\.\s*(?:ExternalId|VariantId)\s*=(?![=>])|\b(?:db|context|dbContext|Db)\s*\.\s*Remove(?:Range)?\s*\(|\.\s*State\s*=\s*EntityState\s*\.\s*Deleted\b|CurrentValues\s*\.\s*SetValues\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex WriteInALinkFile();

    internal static bool WritesALinkAddress(string code) =>
        LinkAddressWrite().IsMatch(code) || CodeWrite().IsMatch(code) || code.Contains("MarketplaceVariantLink", StringComparison.Ordinal) && WriteInALinkFile().IsMatch(code);

    private const string Settle = "ChannelOfferSendMarks.SettleAsync(";

    private static Dictionary<string, string> Sources() => ArchitectureSource.Files("src").ToDictionary(x => x.File, x => x.Code, StringComparer.Ordinal);

    [Fact]
    public void Every_writer_of_a_link_address_is_named_with_the_save_that_settles_it()
    {
        var files = Sources();
        var writers = files.Where(x => WritesALinkAddress(x.Value)).Select(x => x.Key).Order(StringComparer.Ordinal).ToList();
        var named = Writers.Keys.Concat(NotLinkWrites.Keys).Order(StringComparer.Ordinal).ToList();
        Assert.True(writers.SequenceEqual(named, StringComparer.Ordinal),
            $"Files that write a variant link's address: {string.Join(", ", writers)}\nNamed here: {string.Join(", ", named)}\n"
            + "A new writer calls ChannelOfferSendMarks.SettleAsync right before the save that writes its links (K-3) and is named here with that file; "
            + "a file that writes another type's field of the same name goes to NotLinkWrites with the type.");
        foreach (var settling in Writers.Values.SelectMany(x => x).Distinct(StringComparer.Ordinal))
            Assert.True(files[settling].Contains(Settle, StringComparison.Ordinal), $"{settling} saves re-addressed links but never calls {Settle}…).");
    }

    // The save checks; only the named writers settle; nothing else unsends a re-addressed link's offers behind the writer's back.
    [Fact]
    public void The_save_only_checks_and_only_the_named_files_settle()
    {
        var files = Sources();
        var context = files[Context];
        Assert.Contains("ChannelOfferSendMarks.CheckSettledAsync(this", context, StringComparison.Ordinal);
        Assert.DoesNotContain("ChannelOfferSendMarks.ResetLoaded(", context, StringComparison.Ordinal);
        Assert.DoesNotContain("ChannelOfferSendMarks.Candidates(", context, StringComparison.Ordinal);
        var callers = files.Where(x => x.Value.Contains(Settle, StringComparison.Ordinal)).Select(x => x.Key).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(Writers.Values.SelectMany(x => x).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), callers);
    }

    // The call is "right before the save": the statement after each SettleAsync is the save itself (or a try block whose first statement
    // is), so nothing can change a link or an offer in between and the result stays the old step's (the characterization pins that equality).
    [GeneratedRegex(@"\G\s*(?:try\s*\{\s*)?await\s+db\s*\.\s*SaveChangesAsync\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex SaveRightAfter();

    internal static List<string> SettlesNotFollowedBySave(string code)
    {
        var offenders = new List<string>();
        for (var at = code.IndexOf(Settle, StringComparison.Ordinal); at >= 0; at = code.IndexOf(Settle, at + Settle.Length, StringComparison.Ordinal))
        {
            var end = code.IndexOf(';', at);
            if (end < 0 || !SaveRightAfter().IsMatch(code, end + 1)) offenders.Add($"line {ArchitectureSource.LineOf(code, at)}");
        }
        return offenders;
    }

    [Fact]
    public void Each_settle_is_followed_by_the_save_itself()
    {
        var files = Sources();
        var problems = Writers.Values.SelectMany(x => x).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .SelectMany(file => SettlesNotFollowedBySave(files[file]).Select(place => $"{file} {place}")).ToList();
        Assert.True(problems.Count == 0, "The statement after ChannelOfferSendMarks.SettleAsync must be `await db.SaveChangesAsync(…)` (or `try { await db.SaveChangesAsync(…)`):\n    "
            + string.Join("\n    ", problems));
    }

    [Theory]
    [InlineData("await ChannelOfferSendMarks.SettleAsync(db, ct);\n        await db.SaveChangesAsync(ct);", true)]
    [InlineData("await ChannelOfferSendMarks.SettleAsync(db, ct);\n        try\n        {\n            await db.SaveChangesAsync(ct);\n        }\n        catch { }", true)]
    [InlineData("await ChannelOfferSendMarks.SettleAsync(db, ct);\n        // the save\n        await db.SaveChangesAsync(ct);", true)]
    [InlineData("await ChannelOfferSendMarks.SettleAsync(db, ct);\n        link.ExternalId = code;\n        await db.SaveChangesAsync(ct);", false)]
    [InlineData("await ChannelOfferSendMarks.SettleAsync(db, ct);\n        try\n        {\n            offer.LastPriceHash = null;\n            await db.SaveChangesAsync(ct);\n        }\n        catch { }", false)]
    [InlineData("await ChannelOfferSendMarks.SettleAsync(db, ct);\n        await other.SaveChangesAsync(ct);", false)]
    public void The_save_after_check_tells_each_shape(string code, bool followed) =>
        Assert.Equal(followed, SettlesNotFollowedBySave(ArchitectureSource.Code(code)).Count == 0);

    // The pattern, on invented lines: each write shape is caught, a read or a comparison is not.
    [Theory]
    [InlineData("link.ExternalId = code;", true)]
    [InlineData("existingVariantLink.VariantId = variant.Id;", true)]
    [InlineData("own.ExternalBarcode = variant.Barcode?.Trim();", true)]
    [InlineData("variantLink.ExternalSku = sku;", true)]
    [InlineData("db.MarketplaceVariantLinks.RemoveRange(links);", true)]
    [InlineData("if (own is not null) db.MarketplaceVariantLinks.Remove(own);", true)]
    [InlineData("if (link.VariantId == variant.Id) return;", false)]
    [InlineData("var id = link.ExternalId;", false)]
    [InlineData("listing.ExternalSku = variant.Sku;", false)]
    [InlineData("row.Line.VariantId = variantId;", false)]
    public void The_pattern_catches_each_write_shape(string line, bool caught) => Assert.Equal(caught, LinkAddressWrite().IsMatch(ArchitectureSource.Code(line)));

    // The wider scan (F5b prep), on invented sources: a file that names MarketplaceVariantLink and writes through another variable name,
    // the context, the entry state or copied values is caught; the same lines in a file that never names a link are not, except the codes.
    private const string LinkFile = "MarketplaceVariantLink link = Load();\n";

    [Theory]
    [InlineData(LinkFile + "existing.ExternalId = code;", true)]
    [InlineData(LinkFile + "target.VariantId = variant.Id;", true)]
    [InlineData(LinkFile + "db.Remove(row);", true)]
    [InlineData(LinkFile + "db.RemoveRange(rows);", true)]
    [InlineData(LinkFile + "db.Entry(row).State = EntityState.Deleted;", true)]
    [InlineData(LinkFile + "entry.CurrentValues.SetValues(copy);", true)]
    [InlineData(LinkFile + "if (existing.VariantId == variant.Id) return;", false)]
    [InlineData(LinkFile + "var state = db.Entry(row).State == EntityState.Deleted;", false)]
    [InlineData(LinkFile + "names.Remove(name);", false)]
    [InlineData("existing.ExternalId = code;", false)]
    [InlineData("db.Remove(row);", false)]
    [InlineData("listing.ExternalBarcode = barcode;", true)]
    public void The_wider_scan_catches_each_write_shape(string source, bool caught) => Assert.Equal(caught, WritesALinkAddress(ArchitectureSource.Code(source)));
}
