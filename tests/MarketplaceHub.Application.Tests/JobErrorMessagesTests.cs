using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 7 Nov 2026: a job stopped with "Ürün güncelleme listing state kayıtları eksik." Every job result the owner can
// read must name its cause in plain Turkish; a result written in developer wording needs a JobErrorMessages entry.
public sealed class JobErrorMessagesTests
{
    // Developer words the owner cannot act on. A summary with one of them (or one written in English) needs a plain entry.
    private static readonly Regex Jargon = new(
        @"listing|payload|composer|dedup|\bnull\b|snapshot|\bbatch\b|\blease\b|contract|endpoint|cursor|imleci|merchantSku|hbSku|contentId|variantId|trackingId|\bjob\b|canary|capability|fixture|\bpoll\b|projection|sözleşme|\bStage\b|uzak referans|veritabanı|altyapı|Unsupported",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex JobResult = new(
        @"JobExecutionResult\.(?:Blocked|ManualReview|Dead|Retry|Deferred|SuccessWithNote)\(\s*(?:""(?<code>[A-Z0-9_]+)""|(?<constant>[A-Za-z_][\w.]*))\s*,\s*\$?@?""(?<summary>(?:[^""\\]|\\.)*)""",
        RegexOptions.CultureInvariant);

    private static readonly Regex Interpolation = new(@"\{[^{}]*\}", RegexOptions.CultureInvariant);

    private static readonly Regex Constant = new(@"\bconst string (?<name>\w+)\s*=\s*""(?<value>[^""]*)""", RegexOptions.CultureInvariant);

    private static readonly Regex Turkish = new("[çğışöüÇĞİŞÖÜ]", RegexOptions.CultureInvariant);

    [Fact]
    public void Every_developer_worded_job_result_has_a_plain_message()
    {
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var scanned = 0;
        var scannedConstants = 0;
        var sources = Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(File.ReadAllText).ToArray();
        var constants = sources.SelectMany(source => Constant.Matches(source)).ToLookup(match => match.Groups["name"].Value, match => match.Groups["value"].Value, StringComparer.Ordinal);
        foreach (var source in sources)
        {
            foreach (Match match in JobResult.Matches(source))
            {
                scanned++;
                var constant = match.Groups["constant"].Value;
                if (constant.Length > 0) scannedConstants++;
                // A code given as a constant is read by the constant's own name; several classes may use one name.
                string[] codes = constant.Length > 0 ? [.. constants[constant.Split('.')[^1]]] : [match.Groups["code"].Value];
                var summary = match.Groups["summary"].Value;
                // An interpolated expression with its own quotes ({(a ? "x" : "y")} …) cannot be read here.
                if (summary.StartsWith("{(", StringComparison.Ordinal)) continue;
                var developerWorded = Jargon.IsMatch(summary) || !Turkish.IsMatch(summary);
                // A summary made only of interpolated values has no words of its own to judge here.
                if (constant.Length > 0 && !Interpolation.Replace(summary, string.Empty).Any(char.IsLetter)) continue;
                if (developerWorded && (codes.Length == 0 || !codes.All(JobErrorMessages.Messages.ContainsKey))) missing.Add($"{(codes.Length == 0 ? constant : string.Join("/", codes))}: {summary}");
            }
        }
        Assert.True(scanned > 100, $"Only {scanned} job results found; the scan no longer reads the source.");
        Assert.True(scannedConstants > 40, $"Only {scannedConstants} job results with a constant code found; the scan no longer reads them.");
        Assert.True(missing.Count == 0, "Add a plain JobErrorMessages entry for:\n" + string.Join("\n", missing));
    }

    [Fact]
    public void Every_message_is_plain_turkish_and_says_what_happened()
    {
        foreach (var (code, message) in JobErrorMessages.Messages)
        {
            Assert.False(string.IsNullOrWhiteSpace(message), code);
            Assert.False(Jargon.IsMatch(message), $"{code}: {message}");
            Assert.Matches(Turkish, message);
            Assert.EndsWith(".", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_stored_summary_reads_as_its_plain_sentence_and_unknown_codes_keep_theirs()
    {
        Assert.Equal(
            "Bu ürünün pazaryeri kaydı panelde eksik; güncelleme pazaryerine gönderilmedi. Ürün senkronizasyonu çalışınca düzelecek, sonra Platformlarda Güncelle'ye yeniden basın.",
            JobErrorMessages.Display("PRODUCT_UPDATE_STATE_INCOMPLETE", "Ürün güncelleme listing state kayıtları eksik."));
        Assert.Equal("Trendyol ürünü reddetti: desi eksik.", JobErrorMessages.Display("TRENDYOL_REJECTED", "Trendyol ürünü reddetti: desi eksik."));
        Assert.Null(JobErrorMessages.Display(null, null));
    }

    // Codes the 2026-11-15 scan fixes added: a developer-worded summary (dataId, page cap) reads as a plain sentence, and
    // the invoice identity clash says nothing was sent again.
    [Fact]
    public void The_scan_fix_codes_read_as_plain_sentences()
    {
        Assert.DoesNotContain("dataId", JobErrorMessages.Display("PAZARAMA_BATCH_ID_MISSING", "Pazarama fiyat-stok yanıtında işlem numarası (dataId) yok."));
        Assert.Contains("yeniden gönderilecek", JobErrorMessages.Display("PAZARAMA_BATCH_ID_MISSING", null));
        Assert.Contains("sayfa sınırını aştı", JobErrorMessages.Display("TRENDYOL_FINANCE_PAGE_CAP", null));
        Assert.Equal(MarketplaceHub.Infrastructure.Persistence.InvoiceProviderIdentityConflict.Message, JobErrorMessages.Display(MarketplaceHub.Infrastructure.Persistence.InvoiceProviderIdentityConflict.Code, null));
    }

    // The code has one text whatever the job's state and marketplace: it must hold for a job whose tries are used up, for a
    // batch the marketplace already took, and for every marketplace's reference list.
    [Fact]
    public void A_shared_code_promises_no_retry_and_names_no_marketplace()
    {
        foreach (var code in new[] { "TRANSIENT_EXECUTION_FAILURE", "UNHANDLED_EXECUTION_FAILURE" })
        {
            Assert.DoesNotContain("denenecek", JobErrorMessages.Messages[code]);
            Assert.Contains("deneme hakkı bitene kadar", JobErrorMessages.Messages[code]);
        }
        Assert.DoesNotContain("gönderilmedi", JobErrorMessages.Messages["PRICE_INVENTORY_STATE_INCOMPLETE"]);
        Assert.DoesNotContain("denenecek", JobErrorMessages.Messages["PRICE_INVENTORY_STATE_INCOMPLETE"]);
        Assert.DoesNotContain("Hepsiburada", JobErrorMessages.Messages["REFERENCE_IDENTIFIERS_DUPLICATE"]);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) return directory.FullName;
        throw new InvalidOperationException("MarketplaceHub.sln not found above the test output.");
    }
}
