using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// O7 / ARC-003 (audit 6 Dec 2026): no marketplace strategy layer (rejected as YAGNI), only this guard. A forgotten branch
// for a platform must not silently take another platform's behaviour: every switch on a platform code throws on an
// unknown one, except the listed switches whose default is display text, fail-closed or a shared rule.
public sealed partial class PlatformSwitchArchitectureTests
{
    [GeneratedRegex("\"(TRENDYOL|HEPSIBURADA|N11|PAZARAMA|PTTAVM|SHOPIFY)\"", RegexOptions.CultureInvariant)]
    private static partial Regex PlatformLiteral();

    [GeneratedRegex(@"\bswitch\b", RegexOptions.CultureInvariant)]
    private static partial Regex SwitchKeyword();

    internal sealed record PlatformSwitch(int Line, string Default, string Arm);

    // Every switch (statement or expression) with a platform code among its arm patterns or case labels, and what its
    // default does: "throws", "value" (a default arm that returns something), "none" (no default at all).
    internal static List<PlatformSwitch> Scan(string code)
    {
        var found = new List<PlatformSwitch>();
        foreach (Match keyword in SwitchKeyword().Matches(code))
        {
            var at = keyword.Index + keyword.Length;
            while (at < code.Length && char.IsWhiteSpace(code[at])) at++;
            if (at >= code.Length) continue;
            var statement = code[at] == '(';
            if (statement)
            {
                at = ArchitectureSource.Closing(code, at) + 1;
                while (at < code.Length && char.IsWhiteSpace(code[at])) at++;
            }
            if (at >= code.Length || code[at] != '{') continue;
            var body = code[(at + 1)..ArchitectureSource.Closing(code, at)];
            var (kind, arm) = statement ? Statement(body) : Expression(body);
            if (kind is not null) found.Add(new PlatformSwitch(ArchitectureSource.LineOf(code, keyword.Index), kind, arm));
        }
        return found;
    }

    private static (string? Kind, string Arm) Expression(string body)
    {
        var platform = false;
        var kind = "none";
        var text = "";
        foreach (var arm in ArchitectureSource.SplitTopLevel(body, ','))
        {
            var arrow = ArchitectureSource.TopLevelArrow(arm);
            if (arrow < 0) continue;
            var pattern = arm[..arrow].Trim();
            if (PlatformLiteral().IsMatch(pattern)) platform = true;
            if (pattern == "_" || DiscardLike().IsMatch(pattern))
            {
                text = Flat(arm[(arrow + 2)..]);
                kind = text.StartsWith("throw", StringComparison.Ordinal) ? "throws" : "value";
            }
        }
        return (platform ? kind : null, text);
    }

    [GeneratedRegex(@"^var\s+\w+$", RegexOptions.CultureInvariant)]
    private static partial Regex DiscardLike();

    [GeneratedRegex(@"(?<![\w.])case\s+(?<label>[^:]*?)\s*:", RegexOptions.CultureInvariant)]
    private static partial Regex CaseLabel();

    [GeneratedRegex(@"(?<![\w.])default\s*:", RegexOptions.CultureInvariant)]
    private static partial Regex DefaultLabel();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Space();

    private static string Flat(string text) => Space().Replace(text, " ").Trim();

    private static (string? Kind, string Arm) Statement(string body)
    {
        // Only the labels of this switch: nested blocks (a nested switch, a lambda) are blanked first.
        var top = new char[body.Length];
        var depth = 0;
        for (var at = 0; at < body.Length; at++)
        {
            if (body[at] is '(' or '[' or '{') depth++;
            top[at] = depth == 0 ? body[at] : ' ';
            if (body[at] is ')' or ']' or '}') depth--;
        }
        var flat = new string(top);
        if (!CaseLabel().Matches(flat).Any(label => PlatformLiteral().IsMatch(label.Groups["label"].Value))) return (null, "");
        var @default = DefaultLabel().Match(flat);
        if (!@default.Success) return ("none", "");
        var text = Flat(body[(@default.Index + @default.Length)..]);
        return (text.StartsWith("throw", StringComparison.Ordinal) ? "throws" : "value", text);
    }

    [Theory]
    [InlineData("var x = platform switch { \"TRENDYOL\" => 1, \"N11\" => 2, _ => throw new InvalidOperationException() };", "throws")]
    [InlineData("var x = platform switch { \"TRENDYOL\" => 1, \"N11\" or \"PAZARAMA\" => 2, _ => 0 };", "value")]
    [InlineData("var x = platform switch { \"N11\" when y => 2, var other => Fail(other) };", "value")]
    [InlineData("switch (platform) { case \"TRENDYOL\": a(); break; case \"N11\": b(); break; }", "none")]
    [InlineData("switch (platform) { case \"TRENDYOL\": a(); break; default: b(); break; }", "value")]
    [InlineData("switch (platform) { case \"TRENDYOL\": a(); break; default: throw new X(); }", "throws")]
    [InlineData("var x = kind switch { \"ORDERS\" => 1, _ => 0 };", null)]
    // A nested platform switch inside a non-platform one counts once, as itself.
    [InlineData("var x = kind switch { \"ORDERS\" => platform switch { \"N11\" => 1, _ => 0 }, _ => 2 };", "value")]
    // Text inside a comment or an interpolated string is no switch.
    [InlineData("// x switch { \"N11\" => 1, _ => 0 }\nvar s = $\"{a} switch {{ \\\"N11\\\" => 1 }}\";", null)]
    // A switch inside an interpolation hole is code, also after a nested interpolated string.
    [InlineData("var s = $\"{(b ? \"\" : $\" ({c})\")} {(p switch { \"N11\" => \"n\", _ => \"t\" })} x\";", "value")]
    public void The_scanner_classifies_a_platform_switch_and_its_default(string source, string? expected)
    {
        var found = Scan(ArchitectureSource.Code(source));
        Assert.Equal(expected, found.Count == 0 ? null : found[^1].Default);
    }

    private const string Display = "Display text only (a marketplace name, a label, a message); no behaviour depends on it.";
    private const string Neutral = "Fail-closed default (null, none, empty, false, zero, unsupported, manual): an unknown code gets nothing, not another platform's behaviour.";
    private const string Shared = "The default is a shared rule named for several platforms (the standard composer, Trendyol's generic job names, configuration defaults) and is reached only by codes the caller has already limited to the six marketplaces; changing it would change a write, schedule or read path.";

    // The platform switches whose default does not throw, by file (count, why). The list may only shrink: a new switch on
    // a platform code ends in `_ => throw …` (an unknown or seventh marketplace stops loudly instead of being treated as
    // Trendyol or Hepsiburada), and a switch that is fixed or removed is taken off here.
    private static readonly Dictionary<string, (int Count, string Why)> NonThrowing = new(StringComparer.Ordinal)
    {
        ["src/MarketplaceHub.Application/AttentionNoticeContracts.cs"] = (1, Display),
        ["src/MarketplaceHub.Application/ConnectionDataResetPolicy.cs"] = (1, Neutral),
        ["src/MarketplaceHub.Application/FullStockReconcileContracts.cs"] = (5, Shared + " Batch size, gap, batches per hour, start time; PriceNote is display text."),
        ["src/MarketplaceHub.Application/InvoiceIssuePolicy.cs"] = (2, "PlatformName: " + Display + " VatRatePaths: " + Neutral),
        ["src/MarketplaceHub.Application/InvoicingContracts.cs"] = (2, "ModeFor: " + Neutral + " The other is a message."),
        ["src/MarketplaceHub.Application/ListingVerificationPolicy.cs"] = (2, Neutral + " / " + Display),
        ["src/MarketplaceHub.Application/MarketplaceComparisonPolicy.cs"] = (1, Neutral),
        ["src/MarketplaceHub.Application/MarketplaceContracts.cs"] = (2, "ForPlatform: " + Shared + " SupportedBy: " + Neutral),
        ["src/MarketplaceHub.Application/MarketplaceInvoiceLinkPolicy.cs"] = (1, Display),
        ["src/MarketplaceHub.Application/OrderLineVariantMatching.cs"] = (1, "A statement with all six marketplaces and no default: an unknown code adds no extra key (fail-closed)."),
        ["src/MarketplaceHub.Application/ReactivationCatchUpContracts.cs"] = (3, Shared + " The third: " + Neutral),
        ["src/MarketplaceHub.Application/SynchronizationPolicies.cs"] = (2, Neutral + " / " + Shared),
        ["src/MarketplaceHub.Infrastructure/Adapters/N11/N11Products.cs"] = (1, Neutral),
        ["src/MarketplaceHub.Infrastructure/Adapters/TrendyolEFaturam/Contracts/TrendyolEFaturamCanonicalPayload.cs"] = (1, Neutral + " It records EFATURAM_MARKETPLACE_PAYMENT_INFO_UNSUPPORTED."),
        ["src/MarketplaceHub.Infrastructure/Adapters/UnreadableOrderLines.cs"] = (1, Display),
        ["src/MarketplaceHub.Infrastructure/MarketplaceWebhookVerifier.cs"] = (1, Neutral + " A NotSupported failure."),
        ["src/MarketplaceHub.Infrastructure/Persistence/ConnectionCredentialSave.cs"] = (1, Display),
        ["src/MarketplaceHub.Infrastructure/Persistence/InstantNotificationService.cs"] = (1, Display + " Webhooks exist only on Trendyol, Shopify and Hepsiburada."),
        ["src/MarketplaceHub.Infrastructure/Persistence/JobOperationsService.cs"] = (1, Display),
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/CatalogImportService.CatalogStructure.cs"] = (1, Display),
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ConnectionTestService.cs"] = (1, Display + " Its caller has already limited the code to four marketplaces."),
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/MarketplaceComparisonJob.cs"] = (1, Shared),
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/OrderIngestionService.OrderLineAllocation.cs"] = (1, Display),
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ProductJobService.ProductCreate.cs"] = (1, Neutral),
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ReturnIngestionService.ReturnIngestion.cs"] = (1, Neutral),
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/VariantLinkBookkeeping.cs"] = (1, Display),
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceConnectionService.cs"] = (5, "Credential payload, hint and capability list: the default is the e-invoice provider, the only connection that is not a marketplace. The other two: " + Neutral),
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceModelLinks.cs"] = (1, Neutral),
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceQuestionService.cs"] = (1, Shared + " An unknown code is then refused by the port router before any call."),
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceWebhookService.cs"] = (1, Neutral),
        ["src/MarketplaceHub.Infrastructure/Persistence/OfferDesiredValues.cs"] = (1, Shared + " Standard covers Trendyol, Hepsiburada and Shopify."),
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs"] = (1, Display + " Webhooks exist only on Trendyol, Shopify and Hepsiburada."),
        ["src/MarketplaceHub.Infrastructure/Persistence/OrphanedOperationalIssues.cs"] = (1, Neutral),
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelStockExpectation.cs"] = (1, Shared + " The standard rule covers Hepsiburada and Shopify."),
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportBuilder.cs"] = (1, Neutral),
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportMarketplaceCommissions.cs"] = (2, Display + " / " + Neutral),
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportPlatformCosts.cs"] = (2, Neutral + " Zero cost."),
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportPriceAssumptions.cs"] = (2, Shared + " The other is a sort order (int.MaxValue last)."),
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnDecisionService.ReplacementShipped.cs"] = (1, Display),
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnMarketplaceAmounts.cs"] = (1, Neutral),
        ["src/MarketplaceHub.Infrastructure/Persistence/ScheduledJobProducer.cs"] = (2, Shared + " The connections are filtered to the six marketplaces first; a throw would stop every connection's schedule. The other: " + Neutral),
        ["src/MarketplaceHub.Infrastructure/Persistence/TrendyolWriteComposers.cs"] = (2, Shared + " The standard price rule covers Trendyol, Hepsiburada and Shopify."),
    };

    [Fact]
    public void A_platform_switch_throws_on_an_unknown_code_unless_it_is_listed()
    {
        var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (file, code) in ArchitectureSource.Files("src"))
            foreach (var hit in Scan(code).Where(hit => hit.Default != "throws"))
            {
                if (!found.TryGetValue(file, out var lines)) found[file] = lines = [];
                lines.Add($"{file}:{hit.Line} ({hit.Default}: {hit.Arm[..Math.Min(100, hit.Arm.Length)]})");
            }
        var grown = found.Where(x => x.Value.Count > NonThrowing.GetValueOrDefault(x.Key).Count).SelectMany(x => x.Value).ToList();
        Assert.True(grown.Count == 0,
            "A switch on a platform code ends in `_ => throw new InvalidOperationException(…)`, so an unknown or seventh marketplace stops instead of " +
            "taking another platform's behaviour (ARC-003). New or changed switches without it:\n" + string.Join("\n", grown));
        var shrunk = NonThrowing.Where(x => found.GetValueOrDefault(x.Key)?.Count != x.Value.Count)
            .Select(x => $"{x.Key}: listed {x.Value.Count}, found {found.GetValueOrDefault(x.Key)?.Count ?? 0}").ToList();
        Assert.True(shrunk.Count == 0, "Shrink the list to what is left (it may only shrink):\n" + string.Join("\n", shrunk));
    }

    // The scan sees the switches it is meant to see: the router's (throws) and a few listed ones.
    [Fact]
    public void The_scan_finds_the_known_platform_switches()
    {
        var all = ArchitectureSource.Files("src").ToDictionary(x => x.File, x => Scan(x.Code), StringComparer.Ordinal);
        Assert.Contains(all["src/MarketplaceHub.Infrastructure/MarketplacePortRouter.cs"], hit => hit.Default == "throws");
        Assert.Contains(all["src/MarketplaceHub.Infrastructure/Persistence/PanelStockExpectation.cs"], hit => hit.Default == "value");
        Assert.Contains(all["src/MarketplaceHub.Application/OrderLineVariantMatching.cs"], hit => hit.Default == "none");
        // A switch written inside an interpolated string's hole.
        Assert.Single(all["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ConnectionTestService.cs"]);
    }
}
