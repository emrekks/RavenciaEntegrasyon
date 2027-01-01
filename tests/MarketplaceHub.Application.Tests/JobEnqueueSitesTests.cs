using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Jobs;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// KUYRUK-8: the table of job-creating sites (JobEnqueueSites) stays complete and its priority verdicts stay true.
public sealed partial class JobEnqueueSitesTests
{
    [Fact]
    public void EveryFileThatCreatesJobsIsInTheTableWithItsCount()
    {
        var root = RepositoryRoot();
        var found = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.EndsWith("JobEnqueuer.cs", StringComparison.Ordinal)
                && !path.EndsWith("JobEnqueueSites.cs", StringComparison.Ordinal))
            .Select(path => (File: Path.GetRelativePath(root, path).Replace('\\', '/'), Count: CreatingCall().Matches(File.ReadAllText(path)).Count))
            .Where(file => file.Count > 0)
            .ToDictionary(file => file.File, file => file.Count, StringComparer.Ordinal);

        Assert.Equal(JobEnqueueSites.CreatingCallsPerFile.OrderBy(x => x.Key, StringComparer.Ordinal), found.OrderBy(x => x.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void EachSitesAutoFillVerdictMatchesThePriorityPolicy()
    {
        // 65 since an n11 store known by its key alone is asked for its number once a day (StoreClaims.SettleAsync, 29 Dec 2026);
        // 64 since a reopened tenant tests its connections (TenantReopeningService, 28 Dec 2026);
        // 63 since Pazarama's waiting price edits may go in one send (PriceSendGathering, 25 Dec 2026);
        // 61 since the one-time Hepsiburada invoice delivery is gone (L16-8, 24 Dec 2026);
        // 62 since the unused Imports page went with its two file jobs (23 Dec 2026);
        // 64 since a card left waiting for approval gets its missing check (ApprovalCheckQueue.QueueMissingAsync, 22 Dec 2026);
        // 63 since a sale's decrease goes ahead of any other (the dispatch and the send of the other decreases, 17 Dec 2026);
        // 61 since a bulk return decision runs in the background, one job per return at BulkUserAction (ReturnBulkActionService, 17 Dec 2026);
        // 60 since opening a product on one marketplace sends what its price and stock still owe (SaleStatusJobService.QueueDueStockAsync, 16 Dec 2026);
        // 59 since a stock decrease is queued ahead (the dispatch and the send it makes, 16 Dec 2026);
        // 57 since the late re-read of a refused Hepsiburada product update (ProductJobService.ScheduleHepsiburadaLateReadAsync);
        // 56 since the instant order refresh became a job (InstantOrderReadRunner, ARC-007 F2); 55 since the panel's connection test did (F1);
        // 54 before, since the B14A-05 watch read of a replaced refused invoice (InvoiceRejectedReplacementWatch.QueueRejectedReplacementWatch).
        // 62 since the owner may ask about a product's broken links from its mark (LostLinkLookupService, 25 Dec 2026).
        // 66 since a store connected where the panel has products matches them itself (FirstSendService, 31 Dec 2026).
        // 67 since a package an invoice delivery never reached is sent by the invoice scan (InvoiceDueScan.QueueMissedPackages, 1 Jan 2027).
        Assert.Equal(67, JobEnqueueSites.All.Count);
        foreach (var site in JobEnqueueSites.All)
            Assert.True(site.AutoFillIdentical == (site.PriorityToday == JobPriorityPolicy.For(site.SampleJobType, site.UserInitiated)),
                $"{site.Location}: today {site.PriorityToday}, policy {JobPriorityPolicy.For(site.SampleJobType, site.UserInitiated)}, table says identical={site.AutoFillIdentical}");
        // Auto-fill would change 28 sites, so the factory keeps taking the priority from the request.
        Assert.Equal(28, JobEnqueueSites.All.Count(site => !site.AutoFillIdentical));
    }

    [Fact]
    public void EveryCallerCheckedSiteNamesItsOwnRule()
    {
        foreach (var site in JobEnqueueSites.All)
        {
            Assert.Contains(site.Dedup, new[] { JobEnqueueSites.CallerChecked, JobEnqueueSites.ReuseAnyWithKey, JobEnqueueSites.ReuseHeldElseRetire, JobEnqueueSites.ReuseOpenElseRetire, JobEnqueueSites.OnConflict });
            if (site.Dedup == JobEnqueueSites.CallerChecked) Assert.False(string.IsNullOrWhiteSpace(site.CallerRule), site.Location);
        }
    }

    [GeneratedRegex(@"JobEnqueuer\.(EnqueueAsync|Add)\(|IntegrationJobFactory\.New\(|INSERT INTO integration\.jobs")]
    private static partial Regex CreatingCall();

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) return directory.FullName;
        throw new InvalidOperationException("MarketplaceHub.sln not found above the test output.");
    }
}
