using System.Net;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using MarketplaceHub.Api.Security;

namespace MarketplaceHub.Application.Tests;

public sealed partial class ApiDbContextMoveRound3aPostgreSqlTests
{
    // The invoice provider of these requests: any call to it is a failure of the test (nothing reaches E-Faturam).
    private sealed class NoProviderCalls : IInvoiceProviderPort
    {
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private WebApplicationFactory<SessionAuthMiddleware> HostWithOpenWritesAndNoProvider() => fixture.Host!.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Marketplace:PublicBaseUrl", PublicBaseUrl);
        builder.UseSetting("FeatureFlags:ExternalWrites", "true");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IInvoiceProviderPort>();
            services.AddScoped<IInvoiceProviderPort>(_ => new NoProviderCalls());
        });
    });

    // ---- Faturalar › E-Faturam'a Gönder (submit-jobs): the route's service branch, with the connection read that decides
    // whether the marketplace connection may invoice at all

    [PostgreSqlFact]
    public async Task SubmitJobs_RefusesAConnectionWithInvoicingOffAndQueuesTheSubmissionOtherwise()
    {
        using var host = HostWithOpenWritesAndNoProvider();
        const string open = "{\"ExternalWritesEnabled\":true}";
        var enabled = await SeedWorldAsync("sb1", "TRENDYOL", invoiceStatus: InvoiceStatus.Ready, providerSettings: open);
        var off = await SeedWorldAsync("sb2", "TRENDYOL", invoiceStatus: InvoiceStatus.Ready, providerSettings: open, marketSettings: "{\"InvoiceCreationEnabled\":false}");
        var other = await SeedWorldAsync("sb3", "TRENDYOL", tenantId: await OtherTenantIdAsync(), invoiceStatus: InvoiceStatus.Ready, providerSettings: open);
        var (owner, csrf) = await SignInAsync(host, fixture, MembershipRole.Owner);
        using (owner)
        {
            string Path(World world) => $"/api/v1/invoices/{world.Invoice!.Id:D}/submit-jobs";
            var disabled = await CallAsync(owner, csrf, HttpMethod.Post, Path(off), new { confirmed = false }, ifMatch: 1);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, MarketplaceInvoiceCreationPolicy.DisabledErrorCode), (disabled.Status, disabled.Code));
            Assert.Equal(MarketplaceInvoiceCreationPolicy.DisabledMessage, disabled.Json.GetProperty("title").GetString());
            Assert.Equal((InvoiceStatus.Ready, 1L), await WithDbAsync(async db => { var row = await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == off.Invoice!.Id); return (row.Status, row.Version); }));
            Assert.False(await WithDbAsync(db => db.IntegrationJobs.AnyAsync(x => x.TenantId == fixture.TenantId && x.PayloadJson.Contains(off.Invoice!.Id.ToString()))));

            var foreign = await CallAsync(owner, csrf, HttpMethod.Post, Path(other), new { confirmed = false }, ifMatch: 1);
            Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), (foreign.Status, foreign.Code));

            var queued = await CallAsync(owner, csrf, HttpMethod.Post, Path(enabled), new { confirmed = false }, ifMatch: 1);
            Assert.True(queued.Status == HttpStatusCode.Accepted, $"{(int)queued.Status}: {queued.Text}");
            var jobId = queued.Json.GetProperty("jobId").GetGuid();
            Assert.Equal($"/api/v1/jobs/{jobId:D}", queued.Headers.Location?.ToString());
            var invoice = await WithDbAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == enabled.Invoice!.Id));
            Assert.Equal((InvoiceStatus.Submitting, 2L), (invoice.Status, invoice.Version));
            var job = await WithDbAsync(db => db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId));
            Assert.Equal((InvoicingJobTypes.InvoiceSubmit, JobStatus.Pending, fixture.TenantId), (job.JobType, job.Status, job.TenantId));
            Assert.Contains(enabled.Invoice!.Id.ToString(), job.PayloadJson, StringComparison.OrdinalIgnoreCase);
        }
    }
}
