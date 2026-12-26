using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 7 Nov 2026: every message the panel shows must say in plain Turkish what is wrong and what to do. A refusal
// (ServiceResult.Fail) and a note written on a job outside the job result (closing, hygiene, supersession) reach the
// screen as written, so their literals are held to the same words as JobErrorMessages.
public sealed class UserFacingTextTests
{
    private static readonly Regex Jargon = new(
        @"listing|payload|composer|dedup|\bnull\b|snapshot|\bbatch\b|\blease\b|contract|endpoint|cursor|imleci|merchantSku|hbSku|contentId|variantId|trackingId|\bjob\b|job'|canary|capability|fixture|\bpoll\b|projection|sözleşme|\bStage\b|\bSIT\b|If-Match|Idempotency|tenant|\benum\b|\bscope\b|\bmapping\b|\bworker\b|Unsupported",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Fail = new(
        @"ServiceResult(?:<[^>]*>)?\.Fail\(\s*""(?<code>[A-Z0-9_]+)""\s*,\s*\$?@?""(?<text>(?:[^""\\]|\\.)*)""",
        RegexOptions.CultureInvariant);

    // A note set on a job by hand: job.LastErrorSummary = "…", SetProperty(x => x.LastErrorSummary, "…"), or the summary
    // passed after the code to a JobStateMachine stop (Cancel, CancelWhereAsync) or to the running attempt it closes
    // (CloseRunningAttemptAsync, K3: the attempt list shows it as written).
    private static readonly Regex SummaryWrite = new(
        @"LastErrorSummary\s*(?:\?\?=|=|,)\s*\$?@?""(?<text>(?:[^""\\]|\\.)*)"""
        + @"|JobStateMachine\.(?:Cancel|CancelWhereAsync|CloseRunningAttemptAsync)\([^;]*?,\s*(?:""[A-Z0-9_]+""|[\w.]+)\s*,\s*\$?@?""(?<text>(?:[^""\\]|\\.)*\s(?:[^""\\]|\\.)*)""",
        RegexOptions.CultureInvariant);

    private static readonly Regex Hole = new(@"\{[^{}]*\}", RegexOptions.CultureInvariant);
    private static readonly Regex Turkish = new("[çğışöüÇĞİŞÖÜ]", RegexOptions.CultureInvariant);
    private static readonly Regex RawCode = new(@"\b[A-Z]{2,}_[A-Z0-9_]{3,}\b", RegexOptions.CultureInvariant);
    private static readonly Regex Guid36 = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant);

    // Refusals only an operator or the API itself meets (no screen sends such a request); each says why it stays.
    private static readonly HashSet<string> FailAllowlist = new(StringComparer.Ordinal)
    {
    };

    // Messages that were written before this rule and reach the screen as they are; the exact text is listed (not its code, which
    // other refusals share), so a new message under the same code is still checked. Rewriting each in plain Turkish is the owner's
    // call (the text is user-facing); this list only shrinks.
    private static readonly HashSet<string> KnownJargonMessages = new(StringComparer.Ordinal)
    {
        // The manual order document's key reuse (moved from the endpoint, where the scan did not see it): "idempotency" is jargon.
        "Aynı idempotency anahtarı farklı belge bilgileriyle kullanılamaz.",
    };

    [Fact]
    public void Refusals_are_plain_turkish()
    {
        var offending = Scan(Fail, 500, match => FailAllowlist.Contains(match.Groups["code"].Value) || KnownJargonMessages.Contains(match.Groups["text"].Value) ? null : $"{match.Groups["code"].Value}: {match.Groups["text"].Value}");
        Assert.True(offending.Count == 0, "Rewrite these ServiceResult.Fail messages in plain Turkish:\n" + string.Join("\n", offending));
    }

    // The same words for the refusals the pattern above does not read: a ServiceResult.Fail message written in parts
    // (a ternary, a ??, a concatenation, a nested generic type) and the refusals built by CatalogResults and
    // OffsiteBackupResult. Every literal of the call that is more than one word is checked.
    private static readonly Regex RefusalCall = new(
        @"\b(?:ServiceResult(?:<(?:[^<>()]|<(?:[^<>]|<[^<>]*>)*>)*>)?\.Fail(?=\(\s*"")|OffsiteBackupResult\.Fail|CatalogResults\.(?:Invalid|Conflict)(?:<[^()]*>)?)\(",
        RegexOptions.CultureInvariant);

    // Turkish sentences that happen to carry no Turkish letter ("Kaydedilecek fiyat yok.").
    private static readonly Regex PlainTurkishWord = new(@"\b(?:yok|var|zaten|olamaz|olabilir|kaydedilebilir|zorunludur|desteklemiyor|etmedi|indirilemedi|silindi|olmayan|zekâ|sayfa|izinler|izinlerini)\b", RegexOptions.CultureInvariant);

    [Fact]
    public void Refusals_written_in_parts_or_by_another_helper_are_plain_turkish()
    {
        var offending = new List<string>();
        var scanned = 0;
        foreach (var file in SourceFiles())
        {
            var source = File.ReadAllText(file);
            foreach (Match call in RefusalCall.Matches(source))
                foreach (var literal in LiteralsOfCall(source, call.Index + call.Length))
                {
                    if (KnownJargonMessages.Contains(literal)) continue;
                    var words = Hole.Replace(literal, " ").Trim();
                    if (!words.Any(char.IsWhiteSpace)) continue;
                    scanned++;
                    if (Jargon.IsMatch(words) || words.Any(char.IsLetter) && !Turkish.IsMatch(words) && !PlainTurkishWord.IsMatch(words))
                        offending.Add($"{Path.GetFileName(file)}: {literal}");
                }
        }
        Assert.True(scanned >= 640, $"Only {scanned} sentences found; the scan no longer reads the source.");
        Assert.True(offending.Count == 0, "Rewrite these refusals in plain Turkish:\n" + string.Join("\n", offending));
    }

    // The API layer's own refusals, which no ServiceResult carries: ApiProblems.Of and WriteAsync, Problem(http, new(…)), a
    // ServiceError built in place, a row's own refusal (new(id, 428, "CODE", "…")), and the catalog's default titles
    // (ApiErrorCatalog). The request key and record version refusals are among them: they name what to do, not a header.
    private static readonly Regex ApiRefusalCall = new(
        @"\bApiProblems\.(?:Of|WriteAsync|NotFound)\(|\bProblem\(\s*http\s*,\s*new\(|\bnew ServiceError\(|\bnew\((?=""[A-Z0-9_]+"",\s*\d{3},)"
        + @"|\bnew\(\s*\w+\s*,\s*(?:\d{3}|StatusCodes\.\w+)\s*,\s*(?=""[A-Z0-9_]+"")",
        RegexOptions.CultureInvariant);

    [Fact]
    public void The_api_layers_own_refusals_are_plain_turkish()
    {
        var offending = new List<string>();
        var scanned = 0;
        var api = $"{Path.DirectorySeparatorChar}MarketplaceHub.Api{Path.DirectorySeparatorChar}";
        // VariantBulkWriteService writes the same per-row refusals for the bulk save (/variants/bulk-writes).
        foreach (var file in SourceFiles().Where(file => file.Contains(api, StringComparison.Ordinal) || Path.GetFileName(file) == "VariantBulkWriteService.cs"))
        {
            var source = File.ReadAllText(file);
            foreach (Match call in ApiRefusalCall.Matches(source))
                foreach (var literal in LiteralsOfCall(source, call.Index + call.Length))
                {
                    var words = Hole.Replace(literal, " ").Trim();
                    if (!words.Any(char.IsWhiteSpace)) continue;
                    scanned++;
                    if (Jargon.IsMatch(words) || words.Any(char.IsLetter) && !Turkish.IsMatch(words) && !PlainTurkishWord.IsMatch(words))
                        offending.Add($"{Path.GetFileName(file)}: {literal}");
                }
        }
        Assert.True(scanned >= 375, $"Only {scanned} sentences found; the scan no longer reads the source.");
        Assert.True(offending.Count == 0, "Rewrite these API refusals in plain Turkish:\n" + string.Join("\n", offending));
    }

    // Every other call that carries a code and its message: the refusals of the publication composers (Fail, Refuse, Stop), a job's
    // outcome (JobExecutionResult.Blocked, ManualReview, Retry), an adapter's error (AdapterError, Failure), a service's own refusal. A
    // code JobErrorMessages knows is read in that table's words; the message of any other code reaches the screen as written. After a
    // state name ("MANUAL_REVIEW", "CODE", "…") the second one is the code.
    private static readonly Regex CodedCall = new(@"\(\s*(?:(?:[\w.]+|""[A-Z_]+"")\s*,\s*){0,4}""(?<code>[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+)""\s*,(?!\s*""[A-Z][A-Z0-9_]+""\s*,)", RegexOptions.CultureInvariant);

    // The same calls with the code held in a constant (TokenServiceUnavailableCode, X.SignInUnavailableCode).
    private static readonly Regex ConstantCodedCall = new(@"\(\s*(?:(?:[\w.]+|""[A-Z_]+"")\s*,\s*){0,4}(?:\w+\.)*(?<name>[A-Z]\w*Code)\s*,", RegexOptions.CultureInvariant);
    private static readonly Regex CodeConstant = new(@"\bconst string (?<name>[A-Z]\w*Code)\s*=\s*""(?<code>[A-Z0-9_]+)""", RegexOptions.CultureInvariant);

    [Fact]
    public void The_message_beside_a_code_constant_is_plain_turkish()
    {
        var sources = SourceFiles().ToDictionary(file => file, File.ReadAllText);
        var codes = sources.Values.SelectMany(source => CodeConstant.Matches(source)).ToLookup(match => match.Groups["name"].Value, match => match.Groups["code"].Value, StringComparer.Ordinal);
        var offending = new List<string>();
        var scanned = 0;
        foreach (var (file, source) in sources)
            foreach (Match call in ConstantCodedCall.Matches(source))
            {
                var name = call.Groups["name"].Value;
                // A code JobErrorMessages knows is read in that table's words, whatever is written beside it; ModelCode is a field, not a code.
                if (name == "ModelCode" || codes[name].Any() && codes[name].All(JobErrorMessages.Messages.ContainsKey)) continue;
                foreach (var literal in LiteralsOfCall(source, call.Index + call.Length))
                {
                    var words = literal;
                    while (Hole.IsMatch(words)) words = Hole.Replace(words, "");
                    words = words.Trim();
                    if (!words.Any(char.IsWhiteSpace)) continue;
                    scanned++;
                    if (Jargon.IsMatch(words) || words.Any(char.IsLetter) && !Turkish.IsMatch(words) && !PlainTurkishWord.IsMatch(words))
                        offending.Add($"{Path.GetFileName(file)}: {name}: {literal}");
                }
            }
        Assert.True(offending.Count == 0, "Rewrite these messages in plain Turkish:\n" + string.Join("\n", offending));
        Assert.True(scanned >= 215, $"Only {scanned} sentences found; the scan no longer reads the source.");
    }

    // The marketplace adapters' own codes whose message still names a field or a list of the marketplace's API. This list only shrinks:
    // a code whose messages are plain is taken out, a new code is never added.
    private static readonly HashSet<string> AdapterCodesWithTechnicalText = new(StringComparer.Ordinal)
    {
        // Not a message: the name the read probe gives its connection ("PttAVM REST").
        "PTTAVM_REST",
        // Hepsiburada's and E-Faturam's test hosts and payload checks that run before a send.
        "HEPSIBURADA_TEST_ORDER_STAGE_ONLY", "HEPSIBURADA_TEST_ORDER_INPUT_INVALID", "HEPSIBURADA_AUTHENTICATION_UNVERIFIED",
        "HEPSIBURADA_PRICE_INVENTORY_PAYLOAD_INVALID", "HEPSIBURADA_INVENTORY_UPLOAD_CONTRACT_INVALID", "HEPSIBURADA_REFERENCE_SCOPE_INVALID",
        "HEPSIBURADA_PRODUCT_IMPORT_PAYLOAD_INVALID", "HEPSIBURADA_PRODUCT_UPDATE_PAYLOAD_INVALID", "HEPSIBURADA_SHIPPING_INFO_PAYLOAD_INVALID",
        "EFATURAM_APPLICATION_NOT_ACTIVE",
    };

    [Fact]
    public void The_message_of_a_code_without_its_own_text_is_plain_turkish()
    {
        var offending = new List<string>();
        var technical = new HashSet<string>(StringComparer.Ordinal);
        var scanned = 0;
        var adapters = $"{Path.DirectorySeparatorChar}Adapters{Path.DirectorySeparatorChar}";
        foreach (var file in SourceFiles())
        {
            var source = File.ReadAllText(file);
            foreach (Match call in CodedCall.Matches(source))
            {
                var code = call.Groups["code"].Value;
                if (JobErrorMessages.Messages.ContainsKey(code)) continue;
                foreach (var literal in LiteralsOfCall(source, call.Index + call.Length))
                {
                    if (KnownJargonMessages.Contains(literal)) continue;
                    // A key built from ids ("company:{…};user:{…}") has no space of its own; a hole may hold another one.
                    var words = literal;
                    while (Hole.IsMatch(words)) words = Hole.Replace(words, "");
                    words = words.Trim();
                    if (!words.Any(char.IsWhiteSpace)) continue;
                    scanned++;
                    if (!Jargon.IsMatch(words) && (!words.Any(char.IsLetter) || Turkish.IsMatch(words) || PlainTurkishWord.IsMatch(words))) continue;
                    if (file.Contains(adapters, StringComparison.Ordinal) && AdapterCodesWithTechnicalText.Contains(code)) technical.Add(code);
                    else offending.Add($"{Path.GetFileName(file)}: {code}: {literal}");
                }
            }
        }
        Assert.True(scanned >= 2200, $"Only {scanned} sentences found; the scan no longer reads the source.");
        Assert.True(offending.Count == 0, "Rewrite these messages in plain Turkish:\n" + string.Join("\n", offending));
        var done = AdapterCodesWithTechnicalText.Except(technical).Order(StringComparer.Ordinal).ToList();
        Assert.True(done.Count == 0, "These codes no longer have a technical text; take them out of the list:\n" + string.Join("\n", done));
    }

    [Fact]
    public void Notes_written_on_jobs_are_plain_turkish()
    {
        var offending = Scan(SummaryWrite, 15, match => match.Groups["text"].Value);
        Assert.True(offending.Count == 0, "Rewrite these job notes in plain Turkish:\n" + string.Join("\n", offending));
    }

    [Fact]
    public void Closing_notes_name_no_job_id_and_no_raw_code()
    {
        var notes = new List<string>
        {
            // K3: the operator's stop of a waiting or a running job.
            JobOperationsService.RunningStoppedNote,
            JobOperationsService.CancelledNote,
            ProductWriteSupersession.Summary(DateTimeOffset.Parse("2026-11-07T00:48:00Z")),
            PublicationJobSupersession.Summary,
            ScheduledReadSupersession.Summary,
            ScheduledReadSupersession.ReferenceSummary
        };
        foreach (var status in Enum.GetValues<InvoiceStatus>())
            foreach (var confirmed in new[] { false, true })
                foreach (var owner in new[] { false, true })
                    if (InvoiceDeliveryJobHygiene.CloseReason(status, confirmed, owner) is { } reason) notes.Add(reason.Summary);
        foreach (var note in notes)
        {
            Assert.DoesNotMatch(Guid36, note);
            Assert.DoesNotMatch(RawCode, note);
            Assert.DoesNotMatch(Jargon, note);
            Assert.Matches(Turkish, note);
        }
    }

    [Fact]
    public void A_closing_note_written_before_reads_without_the_job_id_and_the_raw_code()
    {
        var legacy = "Aynı ürünün bu bağlantıdaki sonraki yazma işi (01a1b37a-62a0-7d31-9107-bba39995557e, 7 Kasım 2026 03:48) başarılı oldu; bu eski hata kaydı kapatıldı (önceki hata: PRODUCT_UPDATE_STATE_INCOMPLETE).";
        Assert.Equal(
            "Aynı ürünün bu mağazadaki sonraki güncellemesi (7 Kasım 2026 03:48) başarılı oldu; bu eski hata kaydı kapatıldı.",
            JobErrorMessages.Display(ProductWriteSupersession.Code, legacy));
    }

    // Each literal, with its interpolation holes taken out, is checked; an interpolated expression with quotes of its
    // own ({(a ? "x" : "y")}) cannot be read by the pattern and is skipped.
    private static List<string> Scan(Regex pattern, int minimum, Func<Match, string?> describe)
    {
        var offending = new List<string>();
        var scanned = 0;
        foreach (var file in SourceFiles())
        {
            foreach (Match match in pattern.Matches(File.ReadAllText(file)))
            {
                scanned++;
                var text = match.Groups["text"].Value;
                if (text.StartsWith("{(", StringComparison.Ordinal) || text.StartsWith("{await", StringComparison.Ordinal)) continue;
                var words = Hole.Replace(text, " ");
                var plain = !Jargon.IsMatch(words) && (Turkish.IsMatch(words) || words.Trim().Length == 0);
                if (!plain && describe(match) is { } line) offending.Add($"{Path.GetFileName(file)}: {line}");
            }
        }
        Assert.True(scanned >= minimum, $"Only {scanned} literals found; the scan no longer reads the source.");
        return offending;
    }

    private static IEnumerable<string> SourceFiles()
    {
        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}Migrations{separator}", StringComparison.Ordinal)
                && !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
                && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal));
    }

    // A comment, a character or a string literal ("…", $"…" with quotes inside its holes, @"…"), or a parenthesis.
    private static readonly Regex Token = new(
        @"//[^\n]*|/\*[\s\S]*?\*/|'(?:\\.[^']*|[^'\\])'"
        + @"|(?:\$@|@\$)""(?<text>(?:[^""]|"""")*)""|@""(?<text>(?:[^""]|"""")*)"""
        + @"|\$""(?<text>(?:\{\{|\{(?>[^{}""]+|""(?:[^""\\]|\\.)*""|\{(?<depth>)|\}(?<-depth>))*(?(depth)(?!))\}|[^""\\{]|\\.)*)"""
        + @"|""(?<text>(?:[^""\\]|\\.)*)""|(?<open>\()|(?<close>\))",
        RegexOptions.CultureInvariant);

    // The string literals between a call's opening parenthesis (just before start) and its closing one.
    private static IEnumerable<string> LiteralsOfCall(string source, int start)
    {
        var depth = 1;
        for (var token = Token.Match(source, start); token.Success && depth > 0; token = token.NextMatch())
        {
            if (token.Groups["open"].Success) depth++;
            else if (token.Groups["close"].Success) depth--;
            else if (token.Groups["text"].Success) yield return token.Groups["text"].Value;
        }
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) return directory.FullName;
        throw new InvalidOperationException("MarketplaceHub.sln not found above the test output.");
    }
}
