using System.Text;
using System.Text.Json;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // IDEM-1: "Fatura Kes" runs its invoice in the request (InvoiceInlineRunner), which drops everything the request's context tracks, the
    // idempotency record among it. A repeat of the request under its key gets the first answer; the action does not run a second time and the
    // provider is asked for one invoice.
    [PostgreSqlFact]
    public async Task ARepeatedInvoiceRequestGetsTheFirstAnswer_AndTheInvoiceIsSentOnce()
    {
        var (seed, jobId) = await SeedSubmitAsync("repeated-request");
        try
        {
            var (uuid, number) = (InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"), NextInvoiceNumber());
            var provider = IssuingProvider(uuid, number);
            var runs = 0;
            async Task<(int Status, string Body)> SendAsync()
            {
                await using var db = fixture.CreateContext();
                var context = new DefaultHttpContext();
                context.Request.Method = HttpMethods.Post;
                context.Request.Path = "/api/v1/invoice-workspace/confirm";
                context.Request.ContentType = "application/json";
                context.Request.Headers["Idempotency-Key"] = "repeated-request";
                context.Request.Body = new MemoryStream("{}"u8.ToArray());
                using var answer = new MemoryStream();
                context.Response.Body = answer;
                await new IdempotencyMiddleware(async http =>
                {
                    runs++;
                    var outcome = await new InvoiceInlineRunner(db, JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider), NewProcessor(db, UnverifiedRead(), provider: provider), fixture.TimeProvider)
                        .RunAsync(seed.Tenant.Id, seed.Invoice.Id, jobId, fixture.Now, CancellationToken.None);
                    await http.Response.WriteAsJsonAsync(outcome);
                }).InvokeAsync(context, db, new RequestTenant(seed.Tenant.Id), TimeProvider.System, fixture.TokenHasher, IdempotencyAnswerMask.None);
                return (context.Response.StatusCode, Encoding.UTF8.GetString(answer.ToArray()));
            }

            var first = await SendAsync();
            var again = await SendAsync();

            Assert.Equal((1, 1), (runs, provider.SubmitCalls));
            Assert.Equal(StatusCodes.Status200OK, first.Status);
            Assert.Equal(InvoiceInlineRunner.SubmittedStatus, JsonDocument.Parse(first.Body).RootElement.GetProperty("status").GetString());
            Assert.Equal(first, again);
            await AssertStoredAsync(seed, jobId, JobStatus.Succeeded, InvoiceStatus.Submitted, uuid, number, "SUCCEEDED", "after-submit");
        }
        finally
        {
            await using (var db = fixture.CreateContext())
                await db.ApiIdempotencyRecords.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private sealed class RequestTenant(Guid tenantId) : ITenantContextAccessor
    {
        public TenantContext? Current { get; } = new(Guid.Empty, tenantId, "OWNER");
    }
}
