using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Çalışanlar's marketplace sends (owner, 19 Dec 2026): what a person's open send is called and where it stands.
public sealed class RunningSendPolicyTests
{
    [Theory]
    [InlineData(MarketplaceJobTypes.ProductCreate, false, null, false, false, false, RunningSendPolicy.Publish)]
    [InlineData(MarketplaceJobTypes.ProductCreate, true, null, false, false, false, RunningSendPolicy.Update)]
    [InlineData(MarketplaceJobTypes.ProductUpdate, false, null, false, false, false, RunningSendPolicy.Update)]
    [InlineData(MarketplaceJobTypes.ProductUpdate, false, "IMAGES", false, false, false, RunningSendPolicy.Pictures)]
    [InlineData(MarketplaceJobTypes.ProductUpdate, false, "IMAGES,TITLE", false, false, false, RunningSendPolicy.Update)]
    [InlineData(MarketplaceJobTypes.ProductArchive, false, null, true, false, false, RunningSendPolicy.SaleClose)]
    [InlineData(MarketplaceJobTypes.ProductArchive, false, null, false, false, false, RunningSendPolicy.SaleOpen)]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, false, null, false, false, false, RunningSendPolicy.PriceStock)]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, false, null, false, true, false, RunningSendPolicy.Stock)]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, false, null, false, false, true, RunningSendPolicy.Price)]
    public void A_send_is_named_by_its_job_and_what_its_payload_carries(string jobType, bool updateOnly, string? fields, bool close, bool holdPrice, bool holdStock, string expected) =>
        Assert.Equal(expected, RunningSendPolicy.Operation(jobType, updateOnly, fields?.Split(','), close, holdPrice, holdStock));

    [Theory]
    [InlineData(JobStatus.Pending, null, RunningSendPolicy.Queued)]
    [InlineData(JobStatus.Leased, null, RunningSendPolicy.Sending)]
    [InlineData(JobStatus.RetryScheduled, "PRODUCT_UPDATE_BATCH_PENDING", RunningSendPolicy.AwaitingResult)]
    [InlineData(JobStatus.RetryScheduled, "PRODUCT_BATCH_PENDING", RunningSendPolicy.AwaitingResult)]
    [InlineData(JobStatus.RetryScheduled, "PRICE_INVENTORY_BATCH_PENDING", RunningSendPolicy.AwaitingResult)]
    [InlineData(JobStatus.RetryScheduled, "PRODUCT_ARCHIVE_BATCH_PENDING", RunningSendPolicy.AwaitingResult)]
    [InlineData(JobStatus.RetryScheduled, "PRODUCT_APPROVAL_PENDING", RunningSendPolicy.AwaitingApproval)]
    [InlineData(JobStatus.RetryScheduled, "HEPSIBURADA_PRODUCT_APPROVAL_PENDING", RunningSendPolicy.AwaitingApproval)]
    [InlineData(JobStatus.RetryScheduled, "PRODUCT_UPDATE_NEXT_PHASE", RunningSendPolicy.Sending)]
    [InlineData(JobStatus.RetryScheduled, "PRODUCT_UPDATE_GROUP_PENDING", RunningSendPolicy.Queued)]
    [InlineData(JobStatus.RetryScheduled, "PRODUCT_WRITE_IN_PROGRESS", RunningSendPolicy.Queued)]
    [InlineData(JobStatus.RetryScheduled, "TRENDYOL_RATE_LIMITED", RunningSendPolicy.Retrying)]
    [InlineData(JobStatus.RetryScheduled, null, RunningSendPolicy.Retrying)]
    public void A_job_stands_where_its_status_and_last_code_say(JobStatus status, string? code, string expected) =>
        Assert.Equal(expected, RunningSendPolicy.State(status, code));

    [Fact]
    public void A_row_of_several_jobs_says_the_furthest_any_got()
    {
        Assert.Equal(RunningSendPolicy.Sending, RunningSendPolicy.RowState([RunningSendPolicy.Queued, RunningSendPolicy.Sending, RunningSendPolicy.AwaitingResult]));
        Assert.Equal(RunningSendPolicy.AwaitingResult, RunningSendPolicy.RowState([RunningSendPolicy.Queued, RunningSendPolicy.AwaitingResult, RunningSendPolicy.Retrying]));
        Assert.Equal(RunningSendPolicy.Queued, RunningSendPolicy.RowState([]));
    }

    [Fact]
    public void Only_a_persons_open_marketplace_sends_are_listed()
    {
        Assert.Equal("user", RunningSendPolicy.UserTrigger);
        Assert.Equal([JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled], RunningSendPolicy.OpenStatuses);
        // The bulk return decision is a background run of its own: its jobs are never a send here, so nothing shows twice.
        Assert.DoesNotContain(MarketplaceJobTypes.ReturnAction, RunningSendPolicy.JobTypes);
        Assert.DoesNotContain(MarketplaceJobTypes.ReturnBulkAction, RunningSendPolicy.JobTypes);
        // A status refresh only reads.
        Assert.DoesNotContain(MarketplaceJobTypes.ProductApprovalReconcile, RunningSendPolicy.JobTypes);
    }

    [Fact]
    public void The_jobs_a_browser_follows_are_read_from_a_comma_list_each_once_and_at_most_fifty()
    {
        var id = Guid.NewGuid();
        Assert.Empty(RunningSendPolicy.StartedJobIds(null));
        Assert.Equal([id], RunningSendPolicy.StartedJobIds($" {id:D}, x,{id:N},,{Guid.Empty}"));
        Assert.Equal(RunningSendPolicy.MaximumStartedJobIds, RunningSendPolicy.StartedJobIds(string.Join(',', Enumerable.Range(0, 80).Select(_ => Guid.NewGuid()))).Count);
    }

    [Fact]
    public void The_picked_fields_are_kept_upper_cased_once_each_in_order()
    {
        Assert.Null(RunningSendPolicy.NormalizedFields(null));
        Assert.Equal(["IMAGES", "TITLE"], RunningSendPolicy.NormalizedFields([" title", "IMAGES", "images", "", "origin"]));
    }
}
