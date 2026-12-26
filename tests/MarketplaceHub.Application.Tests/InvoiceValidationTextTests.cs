using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L51-4: the owner reads a failed draft's reason in the confirm window (InvoiceWorkspaceConfirmedIssue), so every code the
// draft's validation can leave has a sentence of its own there, never the bare code.
public sealed partial class InvoiceValidationTextTests
{
    // The codes ValidateAsync adds by name instead of as text; a new one fails the test until it is listed here.
    private static readonly Dictionary<string, string[]> NamedCodes = new(StringComparer.Ordinal)
    {
        ["InvoiceIssuePolicy.LineVatRateUnknownCode"] = [InvoiceIssuePolicy.LineVatRateUnknownCode],
        ["InvoiceIssuePolicy.LineVatRateConflictCode"] = [InvoiceIssuePolicy.LineVatRateConflictCode],
        ["InvoiceIssuePolicy.RecipientTaxIdInvalidCode"] = [InvoiceIssuePolicy.RecipientTaxIdInvalidCode],
        ["InvoiceDeliveryPolicies.DeliveryPackageSnapshotInvalidCode"] = [InvoiceDeliveryPolicies.DeliveryPackageSnapshotInvalidCode],
        // InvoiceDeliveryPolicies.RecipientIdentityRefusal answers one of these.
        ["recipientRefusal.Code"] = [InvoiceIssuePolicy.RecipientKindUnknownCode, InvoiceIssuePolicy.RecipientPlaceholderForCorporateCode, InvoiceIssuePolicy.RecipientCountryUnknownCode]
    };

    [GeneratedRegex(@"failures\.(?:Add|Insert)\((?:0, )?(?<code>[^()]+)\)")]
    private static partial Regex Failure();

    [Fact]
    public void EveryCodeTheDraftValidationLeavesHasItsOwnSentence()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MarketplaceHub.Infrastructure", "Persistence", "InvoiceDraftService.cs"));
        var written = Failure().Matches(source).Select(match => match.Groups["code"].Value).ToArray();
        Assert.Equal(source.Split("failures.Add(").Length + source.Split("failures.Insert(").Length - 2, written.Length);
        Assert.True(written.Length >= 15, $"Only {written.Length} validation failures were found in the source.");
        foreach (var code in written.SelectMany(text => text.StartsWith('"') ? [text.Trim('"')] : NamedCodes[text]))
        {
            var text = InvoiceIssuePolicy.DescribeValidationCode(code);
            Assert.DoesNotContain(code, text, StringComparison.Ordinal);
            Assert.True(text.Length > 30, $"{code}: {text}");
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
