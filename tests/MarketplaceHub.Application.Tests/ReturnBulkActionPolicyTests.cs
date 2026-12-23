using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The bulk return decision's rules (review of 17 Dec 2026): Z1, what became of a return is read from its decision rows; Z2, only
// a request that provably never left is sent again; Z10, the one end notice.
public sealed partial class ReturnBulkActionPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static ReturnBulkAttemptDecision Row(int attempt, string status, string? code = null, int minutesAgo = 1) => new(attempt, status, code, Now.AddMinutes(-minutesAgo));

    [Fact]
    public void Z1_an_item_is_told_by_its_decision_rows_never_by_an_answer()
    {
        Assert.Equal(ReturnBulkStep.Send, ReturnBulkActionPolicy.Decide([], 0, false, Now).Step);
        Assert.Equal(ReturnBulkStep.Succeeded, ReturnBulkActionPolicy.Decide([Row(0, "SUBMITTED")], 0, false, Now).Step);
        Assert.Equal(ReturnBulkStep.Succeeded, ReturnBulkActionPolicy.Decide([Row(0, "FAILED", "LOCAL_QUOTA_WAIT"), Row(1, "SUCCEEDED")], 1, false, Now).Step);
        // Answered OK while the read-back found a conflict: being checked, then unknown, never sent again.
        Assert.Equal(ReturnBulkStep.Verifying, ReturnBulkActionPolicy.Decide([Row(0, "MANUAL_REVIEW", ReturnBulkActionPolicy.ReadbackConflictCode)], 0, false, Now).Step);
        Assert.Equal(ReturnBulkStep.Unknown, ReturnBulkActionPolicy.Decide([Row(0, "MANUAL_REVIEW", ReturnBulkActionPolicy.ReadbackConflictCode, 31)], 0, false, Now).Step);
        // The read-back saw the claim cancelled after an accepted send.
        var cancelled = ReturnBulkActionPolicy.Decide([Row(0, "MANUAL_REVIEW", ReturnBulkActionPolicy.ReadbackConflictCode)], 0, true, Now);
        Assert.Equal((ReturnBulkStep.Unknown, "Karar pazaryerine gönderildi; pazaryerinde talep iptal görünüyor."), (cancelled.Step, cancelled.Message));
        Assert.Equal(ReturnBulkStep.Verifying, ReturnBulkActionPolicy.Decide([Row(0, "PENDING")], 0, false, Now).Step);
        Assert.Equal(ReturnBulkStep.Verifying, ReturnBulkActionPolicy.Decide([Row(0, "MANUAL_REVIEW", "EXTERNAL_EFFECT_VERIFYING")], 0, false, Now).Step);
        // Unresolved may still turn into success on a later claim read: unknown, not failed.
        Assert.Equal(ReturnBulkStep.Unknown, ReturnBulkActionPolicy.Decide([Row(0, "FAILED", ReturnBulkActionPolicy.UnresolvedCode)], 0, false, Now).Step);
        Assert.Equal(ReturnBulkStep.Failed, ReturnBulkActionPolicy.Decide([Row(0, "FAILED", "RETURN_ACTION_NOT_ALLOWED")], 0, false, Now).Step);
    }

    [Fact]
    public void Z2_only_a_request_that_never_left_goes_again_and_never_past_the_last_attempt()
    {
        foreach (var code in new[] { "LOCAL_QUOTA_WAIT", "LOCAL_QUOTA_BUSY", "N11_LOCAL_QUOTA_WAIT", "TRENDYOL_LOCAL_CIRCUIT_OPEN", "REMOTE_RATE_LIMITED", "HEPSIBURADA_RATE_LIMITED" })
            Assert.Equal(ReturnBulkStep.RetryNewKey, ReturnBulkActionPolicy.Decide([Row(0, "FAILED", code)], 0, false, Now).Step);
        foreach (var code in new[] { "EXTERNAL_EFFECT_NOT_APPLIED", "EXTERNAL_EFFECT_UNRESOLVED", "REMOTE_BAD_REQUEST", "PAZARAMA_GATEWAY_BLOCKED", "REMOTE_TIMEOUT", null })
            Assert.False(ReturnBulkActionPolicy.IsProvablyNotSent(code), code);
        Assert.Equal(ReturnBulkStep.Failed, ReturnBulkActionPolicy.Decide([Row(0, "FAILED", "EXTERNAL_EFFECT_NOT_APPLIED")], 0, false, Now).Step);
        var last = ReturnBulkActionPolicy.Decide([Row(4, "FAILED", "LOCAL_QUOTA_WAIT")], ReturnBulkActionPolicy.MaximumAttempts - 1, false, Now);
        Assert.Equal(ReturnBulkStep.Failed, last.Step);
        // The same texts answer a bulk refusal: they never ask the owner to approve (accept) the return.
        Assert.Equal("Pazaryeri istek kotası dolu olduğu için karar gönderilemedi; iade için kararı daha sonra yeniden verin.", last.Message);
        Assert.Equal("Karar pazaryerine ulaşmamış görünüyor; iade için kararı yeniden verebilirsiniz.", ReturnBulkActionPolicy.FailedMessage("EXTERNAL_EFFECT_NOT_APPLIED"));
    }

    // Z2: every quota refusal an adapter can answer is either sent again (it never left) or named here as not sent again.
    [Fact]
    public void Z2_every_adapter_quota_refusal_is_classified()
    {
        // _REPEAT_REQUEST_WAIT: a marketplace refusing the same price, stock or product body again too soon; no return decision gets it.
        string[] notRetried = ["_GATEWAY_BLOCKED", "_REPEAT_REQUEST_WAIT"];
        var root = RepositoryRoot();
        var sources = Directory.EnumerateFiles(Path.Combine(root, "src", "MarketplaceHub.Infrastructure", "Adapters"), "*.cs", SearchOption.AllDirectories)
            .Select(File.ReadAllText).ToList();
        var codes = sources.SelectMany(source => RateLimitCode().Matches(source).Select(match => match.Groups["code"].Value)).ToList();
        // A code given as a named constant is read from its declaration. A class chosen by a condition is not read.
        var constants = sources.SelectMany(source => CodeConstant().Matches(source))
            .ToLookup(match => match.Groups["name"].Value, match => match.Groups["code"].Value, StringComparer.Ordinal);
        var named = sources.SelectMany(source => RateLimitConstant().Matches(source).Select(match => match.Groups["name"].Value)).Distinct(StringComparer.Ordinal).ToList();
        Assert.Contains("LocalQuotaWaitCode", named);
        foreach (var name in named)
        {
            Assert.True(constants.Contains(name), $"{name} has no constant declaration");
            codes.AddRange(constants[name]);
        }
        codes = codes.Distinct(StringComparer.Ordinal).ToList();
        Assert.Contains(codes, code => code.EndsWith("_LOCAL_QUOTA_WAIT", StringComparison.Ordinal));
        foreach (var code in codes)
        {
            var sample = code.StartsWith('{') ? "PREFIX" + code[(code.IndexOf('}') + 1)..] : code;
            Assert.True(ReturnBulkActionPolicy.IsProvablyNotSent(sample) || notRetried.Any(suffix => sample.EndsWith(suffix, StringComparison.Ordinal)), code);
        }
        Assert.True(ReturnBulkActionPolicy.IsProvablyNotSent(LocalCircuitOpen.Code("ANY")));
    }

    [Fact]
    public void Z10_the_end_notice_names_what_could_not_be_done_and_stays_within_its_length()
    {
        BackgroundRunNoticeText.ItemOutcome Item(string label, string status, string? message = null, decimal? stock = null) => new(Guid.NewGuid(), label, status, message, stock);
        var done = BackgroundRunNoticeText.ForReturns(true, [Item("#1", BackgroundRunItemStatuses.Succeeded, stock: 2m), Item("#2", BackgroundRunItemStatuses.Succeeded)]);
        Assert.Equal((PanelNotificationSeverities.Success, "Toplu İade Kabulü Tamamlandı", "2 iade onaylandı ve stok 2 adet artırıldı."), (done.Severity, done.Title, done.Message));
        var partial = BackgroundRunNoticeText.ForReturns(true, [Item("#1", BackgroundRunItemStatuses.Succeeded), Item("#2", BackgroundRunItemStatuses.Failed, "Pazaryeri kararı kabul etmedi."),
            Item("#3", BackgroundRunItemStatuses.Unknown, "Karar pazaryerine gönderildi; sonucu doğrulanıyor.")]);
        Assert.Equal((PanelNotificationSeverities.Error, "Toplu İade Kabulü Kısmen Tamamlandı", "1 iade onaylandı, 1 iade onaylanamadı: #2 (Pazaryeri kararı kabul etmedi); 1 iadenin sonucu doğrulanıyor."),
            (partial.Severity, partial.Title, partial.Message));
        var rejected = BackgroundRunNoticeText.ForReturns(false, [Item("#1", BackgroundRunItemStatuses.Unknown)]);
        Assert.Equal((PanelNotificationSeverities.Warning, "Toplu İade Reddi Tamamlandı", "1 iadenin sonucu doğrulanıyor."), (rejected.Severity, rejected.Title, rejected.Message));
        var many = BackgroundRunNoticeText.ForReturns(true, [.. Enumerable.Range(1, 60).Select(index => Item($"#10000000{index}", BackgroundRunItemStatuses.Failed, new string('x', 60)))]);
        Assert.True(many.Message.Length <= PanelNotificationPolicy.MaximumMessageLength);
        Assert.StartsWith("60 iade onaylanamadı: #100000001 (", many.Message, StringComparison.Ordinal);
    }

    [GeneratedRegex("""AdapterErrorClass\.RateLimit,\s*\$?"(?<code>[^"]+)""")]
    private static partial Regex RateLimitCode();

    [GeneratedRegex("""AdapterErrorClass\.RateLimit,\s*(?:[A-Za-z_]\w*\.)*(?<name>[A-Za-z_]\w*Code)\b(?!\s*\()""")]
    private static partial Regex RateLimitConstant();

    [GeneratedRegex("""const\s+string\s+(?<name>\w+Code)\s*=\s*"(?<code>[^"]+)""")]
    private static partial Regex CodeConstant();

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) return directory.FullName;
        throw new InvalidOperationException("MarketplaceHub.sln not found above the test output.");
    }
}
