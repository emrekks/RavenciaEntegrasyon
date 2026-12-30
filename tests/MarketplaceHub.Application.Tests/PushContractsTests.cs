using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Which server notices reach a phone (PushKinds). The keys come from the producers' own policies, so a changed key shape fails here.
public sealed class PushContractsTests
{
    private static readonly Guid Id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, string> PushedKeys() => new()
    {
        { NewOrderNoticePolicy.ClientKey(Id, Id), "NEW_ORDERS" },
        { CancelledOrderNoticePolicy.ClientKey(Id, Id), "CANCELLED_ORDERS" },
        { InvoiceProblemNoticePolicy.KeyStem(Id, InvoiceProblemNoticePolicy.State.ReviewRequired) + "1", "INVOICE_ERRORS" },
        { JobFailureAlertPolicy.ClientKey(Id, InvoicingJobTypes.InvoiceSubmit, "TIMEOUT", Now, Id), "INVOICE_ERRORS" },
        { JobFailureAlertPolicy.InvoiceSummaryKey("20261222"), "INVOICE_ERRORS" },
        { JobFailureAlertPolicy.ClientKey(Id, MarketplaceJobTypes.PriceInventorySync, "TIMEOUT", Now), "JOB_ERRORS" },
        { JobFailureAlertPolicy.SummaryKey("20261222"), "JOB_ERRORS" },
        { JobFailureAlertPolicy.InvoiceSummaryKey("20261222", waiting: true), "INVOICE_ERRORS" },
        { OperationalIssueAlerts.ClientKey(Id, 1), "JOB_ERRORS" },
        { OperationalIssueAlerts.SummaryPrefix + "20261222", "JOB_ERRORS" },
        { FullStockReconcilePolicy.NoticeKeyPrefix + "x", "JOB_ERRORS" },
        { OrderQuarantinePolicy.NoticeKey(Id), "ORDER_QUARANTINE" },
        { OrderQuarantinePolicy.EarlierNoticeKey(Id), "ORDER_QUARANTINE" },
        { ReconcileDigestPolicy.ClientKey(new DateOnly(2026, 12, 23)), "STOCK_CHECK_DIGEST" },
        // The Admin Paneli's: a block of one store alone stays the shop's own.
        { InstallationRoomPolicy.StalledClientKey(Id, Now), "PLATFORM_ALERTS" },
        { AttentionNoticePolicy.OffsiteBackupClientKey(Now), "PLATFORM_ALERTS" },
        { AdminNoticePolicy.BackupPrefix + "x", "PLATFORM_ALERTS" },
        { PlatformBlockPolicy.ClientKey("TRENDYOL", shared: true, Now), "PLATFORM_ALERTS" },
        { PlatformBlockPolicy.ClientKey("TRENDYOL", shared: false, Now), "JOB_ERRORS" },
    };

    // The keys the bell already holds stay the summaries of the stopped jobs, and each summary knows the alerts it counts.
    [Fact]
    public void ASummaryNamesTheAlertsItCounts()
    {
        Assert.Equal(("job-alert:20261222:summary", "job-alert:20261222:invoice:summary"), (JobFailureAlertPolicy.SummaryKey("20261222"), JobFailureAlertPolicy.InvoiceSummaryKey("20261222")));
        foreach (var waiting in new[] { false, true })
        {
            Assert.Equal("job-alert:20261222:", JobFailureAlertPolicy.CountedPrefix(JobFailureAlertPolicy.SummaryKey("20261222", waiting)));
            Assert.Equal("job-alert:20261222:invoice:", JobFailureAlertPolicy.CountedPrefix(JobFailureAlertPolicy.InvoiceSummaryKey("20261222", waiting)));
        }
    }

    [Theory]
    [MemberData(nameof(PushedKeys))]
    public void AServerNoticeOfThisKindIsPushed(string clientKey, string kind) => Assert.Equal(kind, PushKinds.Of(clientKey));

    public static TheoryData<string> OtherKeys() => new()
    {
        NewSignInNotice.KeyPrefix + "x",
        PanelNotificationPolicy.AttentionKeyPrefix + "x",
        ReactivationCatchUpPolicy.ClientKey(Id, 3),
        BackgroundRunPolicy.NoticeKey(Id),
        RunningSendNoticePolicy.KeyPrefix + "x",
        "4b7c0c1e-browser",
        "",
    };

    [Theory]
    [MemberData(nameof(OtherKeys))]
    public void AnyOtherNoticeIsNeverPushed(string clientKey) => Assert.Null(PushKinds.Of(clientKey));

    [Theory]
    [InlineData("JOB_ERRORS", "ERROR", true)]
    [InlineData("JOB_ERRORS", "WARNING", false)]
    [InlineData("INVOICE_ERRORS", "ERROR", true)]
    [InlineData("INVOICE_ERRORS", "WARNING", false)]
    [InlineData("INVOICE_ERRORS", "SUCCESS", false)]
    [InlineData("NEW_ORDERS", "SUCCESS", true)]
    [InlineData("NEW_ORDERS", "INFO", true)]
    [InlineData("CANCELLED_ORDERS", "WARNING", true)]
    [InlineData("ORDER_QUARANTINE", "WARNING", true)]
    [InlineData("STOCK_CHECK_DIGEST", "SUCCESS", true)]
    [InlineData("PLATFORM_ALERTS", "ERROR", true)]
    [InlineData("PLATFORM_ALERTS", "WARNING", false)]
    [InlineData("SOMETHING_ELSE", "ERROR", false)]
    public void OnlyTheErrorKindsAskForAnError(string kind, string severity, bool qualifies) => Assert.Equal(qualifies, PushKinds.Qualifies(kind, severity, "job-alert:20261223:x"));

    // The bell's one warning that goes to the phone: an invoice whose result is not known, while its notice is open.
    [Theory]
    [InlineData(InvoiceProblemNoticePolicy.State.ResultUnknown, PanelNotificationSeverities.Warning, true)]
    [InlineData(InvoiceProblemNoticePolicy.State.ResultUnknown, PanelNotificationSeverities.Success, false)]
    [InlineData(InvoiceProblemNoticePolicy.State.ResultUnknown, PanelNotificationSeverities.Info, false)]
    [InlineData(InvoiceProblemNoticePolicy.State.ReviewRequired, PanelNotificationSeverities.Warning, false)]
    [InlineData(InvoiceProblemNoticePolicy.State.AdjustmentRequired, PanelNotificationSeverities.Warning, false)]
    [InlineData(InvoiceProblemNoticePolicy.State.DeliveryFailed, PanelNotificationSeverities.Warning, false)]
    [InlineData(InvoiceProblemNoticePolicy.State.DeliveryFailed, PanelNotificationSeverities.Error, true)]
    public void AnUnknownInvoiceResultIsTheOnlyWarningOfItsKind(InvoiceProblemNoticePolicy.State state, string severity, bool qualifies) =>
        Assert.Equal(qualifies, PushKinds.Qualifies(PushKinds.InvoiceErrors, severity, InvoiceProblemNoticePolicy.KeyStem(Guid.NewGuid(), state) + "1"));

    [Fact]
    public void QuarantineIsTheOnlyKindThatStartsOffAndIsElevated()
    {
        Assert.Equal(["NEW_ORDERS", "CANCELLED_ORDERS", "JOB_ERRORS", "INVOICE_ERRORS", "STOCK_CHECK_DIGEST", "ORDER_QUARANTINE", "PLATFORM_ALERTS"], PushKinds.All.Select(kind => kind.Code));
        Assert.All(PushKinds.All, kind => Assert.Equal(kind.Code != "ORDER_QUARANTINE", kind.DefaultOn));
        Assert.All(PushKinds.All, kind => Assert.Equal(kind.Code == "ORDER_QUARANTINE", kind.ElevatedOnly));
        Assert.All(PushKinds.All, kind => Assert.Equal(kind.Code == "PLATFORM_ALERTS", kind.AdminOnly));
    }

    // Managing the installation and a role in the workspace are two rights: neither brings the other's kinds.
    [Theory]
    [InlineData("PLATFORM_ALERTS", true, false, false)]
    [InlineData("PLATFORM_ALERTS", false, true, true)]
    [InlineData("ORDER_QUARANTINE", false, true, false)]
    [InlineData("ORDER_QUARANTINE", true, false, true)]
    [InlineData("NEW_ORDERS", false, false, true)]
    public void AKindIsOfferedToWhoeverHasItsRight(string code, bool elevated, bool administrator, bool offered) =>
        Assert.Equal(offered, PushKinds.All.Single(kind => kind.Code == code).IsFor(elevated, administrator));

    // A locked phone shows no firm's name.
    [Fact]
    public void ThePhoneSaysWhatKindOfAlertItIs()
    {
        Assert.Equal("Bir Firmanın Siparişleri Okunmuyor", AdminNoticePolicy.PhoneWords(InstallationRoomPolicy.StalledClientKey(Id, Now)));
        Assert.Equal("Google Drive Yedeğinde Sorun Var", AdminNoticePolicy.PhoneWords(AttentionNoticePolicy.OffsiteBackupClientKey(Now)));
        Assert.Equal(PlatformBlockPolicy.Title, AdminNoticePolicy.PhoneWords(PlatformBlockPolicy.ClientKey("N11", shared: true, Now)));
    }

    // A request that ends up in a log line or an exception names no secret.
    [Fact]
    public void ARequestWithASecretPrintsNone()
    {
        var token = new string('a', 64);
        foreach (var printed in new[] { new PushDeviceRequest(token, "PRODUCTION").ToString(), new LogoutRequest(token).ToString() })
        {
            Assert.DoesNotContain(token, printed, StringComparison.Ordinal);
        }
    }
}
