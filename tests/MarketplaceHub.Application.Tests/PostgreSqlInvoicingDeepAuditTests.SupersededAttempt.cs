using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 12 Dec 2026: the invoice's reconcile closes a submission attempt left STARTED by a run that lost to a later, accepted attempt,
// once the invoice is issued (IsIssuedState, with the provider's reference). Any other attempt or invoice stays as it is.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.Submitted, "STARTED,SUCCEEDED", "UNKNOWN,SUCCEEDED")]
    [InlineData(InvoiceStatus.Completed, "STARTED,SUCCEEDED", "UNKNOWN,SUCCEEDED")]
    // A STARTED attempt after the accepted one is not superseded by it.
    [InlineData(InvoiceStatus.Submitted, "SUCCEEDED,STARTED", "SUCCEEDED,STARTED")]
    // No accepted attempt: unknown stays unknown.
    [InlineData(InvoiceStatus.Submitted, "STARTED,UNKNOWN", "STARTED,UNKNOWN")]
    [InlineData(InvoiceStatus.Accepted, "STARTED,SUCCEEDED", "UNKNOWN,SUCCEEDED")]
    [InlineData(InvoiceStatus.MarketplaceFailed, "STARTED,SUCCEEDED", "UNKNOWN,SUCCEEDED")]
    // An invoice not issued (IsIssuedState) keeps its attempts.
    [InlineData(InvoiceStatus.Cancelled, "STARTED,SUCCEEDED", "STARTED,SUCCEEDED")]
    [InlineData(InvoiceStatus.ManualReview, "STARTED,SUCCEEDED", "STARTED,SUCCEEDED")]
    public async Task TheReconcileClosesOnlyAStartedAttemptALaterAcceptedOneSuperseded(InvoiceStatus status, string outcomes, string expected)
    {
        var seed = NewSeed($"superseded-{status.ToString().ToLowerInvariant()}-{outcomes.Replace(',', '-').ToLowerInvariant()}", status);
        var given = outcomes.Split(',');
        await SeedAsync(seed, db =>
        {
            for (var i = 0; i < given.Length; i++)
                db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.Tenant.Id,
                    InvoiceId = seed.Invoice.Id,
                    AttemptNumber = i + 1,
                    RequestHash = "superseded",
                    Outcome = given[i],
                    ExternalReference = seed.Invoice.ExternalReference,
                    StartedAt = fixture.Now.AddMinutes(-10 + i),
                    CompletedAt = given[i] == "STARTED" ? null : fixture.Now.AddMinutes(-9 + i)
                });
        });
        try
        {
            long version;
            await using (var before = fixture.CreateContext())
                version = (await before.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Version;
            await using (var db = fixture.CreateContext())
                await NewProcessor(db, null, OpenWrites, new ScriptedProvider()).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceReconcile, InvoicePayload(seed), "superseded", CancellationToken.None);

            await using var verification = fixture.CreateContext();
            var attempts = await verification.InvoiceSubmissionAttempts.AsNoTracking().Where(item => item.InvoiceId == seed.Invoice.Id).OrderBy(item => item.AttemptNumber).ToListAsync();
            Assert.Equal(expected, string.Join(',', attempts.Select(item => item.Outcome)));
            var closed = attempts.Where((item, index) => given[index] == "STARTED" && item.Outcome == "UNKNOWN").ToList();
            Assert.All(closed, item => Assert.Equal((InvoicingJobProcessor.SupersededAttemptCode, true), (item.ErrorCode, item.CompletedAt is not null)));
            // The close itself writes nothing on the invoice (a Completed one is not touched by this reconcile at all).
            if (status == InvoiceStatus.Completed)
                Assert.Equal(version, (await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Version);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }
}
