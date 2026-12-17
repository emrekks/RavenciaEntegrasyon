using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The end notice of a bulk return decision (review of 17 Dec 2026): Z-2, it fits the bell's limits however long the reasons are;
// Z-3, an unknown outcome is read again with a growing wait.
public sealed class BackgroundRunNoticeTests
{
    [Fact]
    public void Z2_the_notice_fits_the_bells_limits_with_fifty_long_reasons()
    {
        var now = DateTimeOffset.UtcNow;
        var run = new BackgroundRun { Id = Guid.CreateVersion7(), TenantId = Guid.NewGuid(), ActorUserId = Guid.NewGuid(), Kind = BackgroundRunKinds.ReturnBulkApprove, Title = "Toplu İade Kabulü", Status = BackgroundRunStatuses.Completed, Total = 50, CreatedAt = now };
        var items = Enumerable.Range(1, 50).Select(index => new BackgroundRunItem
        {
            Id = Guid.CreateVersion7(),
            TenantId = run.TenantId,
            RunId = run.Id,
            SubjectType = ReturnBulkActionPolicy.SubjectType,
            SubjectId = Guid.NewGuid(),
            Label = $"#10000000000{index}",
            CommandJson = "{}",
            SnapshotJson = "{}",
            Status = BackgroundRunItemStatuses.Failed,
            Message = new string('ş', 500),
            CreatedAt = now,
            CompletedAt = now
        }).ToList();
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=unused").Options);
        var notice = new PanelNotification { Id = Guid.CreateVersion7(), TenantId = run.TenantId, ClientKey = BackgroundRunPolicy.NoticeKey(run.Id), Severity = "ERROR", Category = "RETURN", Title = "", Message = "" };
        BackgroundRuns.WriteNotice(db, run, items, now, notice);
        Assert.True(notice.Message.Length <= PanelNotificationPolicy.MaximumMessageLength);
        Assert.True(notice.Payload!.Length <= PanelNotificationPolicy.MaximumPayloadLength, $"{notice.Payload.Length}");
        Assert.Contains("\"result\":\"error\"", notice.Payload, StringComparison.Ordinal);
        Assert.StartsWith("50 iade onaylanamadı", notice.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Z3_an_unknown_outcome_is_read_again_less_often_the_older_it_is()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), BackgroundRunSweep.RecheckAfter(TimeSpan.FromMinutes(5)));
        Assert.Equal(TimeSpan.FromMinutes(30), BackgroundRunSweep.RecheckAfter(TimeSpan.FromHours(5)));
        Assert.Equal(TimeSpan.FromHours(1), BackgroundRunSweep.RecheckAfter(TimeSpan.FromDays(6)));
    }
}
