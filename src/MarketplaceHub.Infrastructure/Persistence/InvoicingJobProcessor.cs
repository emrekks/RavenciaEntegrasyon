using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingJobProcessor(AppDbContext db, IInvoiceProviderPort provider, IInvoiceMarketplacePort marketplace, IPrivateFileStorage files, TimeProvider timeProvider, IConfiguration configuration, IDataProtectionProvider dataProtection) : IInvoicingJobProcessor
{
    private readonly IDataProtector partyProtector = dataProtection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1");

    private static readonly TimeSpan[] SubmissionSuccessSaveDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)];

    private static readonly HashSet<string> AcceptedDeliveryStatuses = new(StringComparer.Ordinal)
    {
        "DELIVERED", "CONFIRMED", "ACCEPTED", "SUCCESS", "SUCCEEDED", "COMPLETED", "INVOICED"
    };

    // Why the run's method answered false (ARC-006); reset at the start of every ProcessAsync.
    private JobExecutionResult? rejection;

    private bool Rejected(string code, string summary)
    {
        rejection = JobExecutionResult.Blocked(code, summary);
        return false;
    }

    // A run that ends as a success with its own note (COD-006: returned, no longer thrown as a JobProcessingException): the
    // method answers true at once, nothing after it runs (no other package of the invoice is delivered) and the job ends
    // with this result. Reset at the start of every ProcessAsync.
    private JobExecutionResult? finished;

    private bool Finished(string code, string summary)
    {
        finished = JobExecutionResult.SuccessWithNote(code, summary);
        return true;
    }

    // A step whose answer its caller does not use (the stage probe's submit, reconcile and document reads): its refusal is
    // its own, so it is not left behind to name a later, unrelated refusal of the caller.
    private async Task Unchecked(Task<bool> step)
    {
        await step;
        rejection = null;
    }

    public async Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        if (jobType != InvoicingJobTypes.InvoiceDueScan && connectionId is null)
            return JobExecutionResult.Blocked("CONNECTION_REQUIRED", "Job requires a provider connection.");
        if (connectionId is Guid connection
            && jobType is not InvoicingJobTypes.ConnectionTest and not InvoicingJobTypes.StageCapabilityProbe
            && !await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connection && (x.Status == "ACTIVE" || x.Status == "VERIFIED"), cancellationToken))
            return JobExecutionResult.Blocked("CONNECTION_INACTIVE", "Bağlantı pasif veya gizli olduğu için işlem çalıştırılmadı.");
        rejection = null;
        finished = null;
        try
        {
            var succeeded = jobType switch
            {
                InvoicingJobTypes.ConnectionTest => await TestConnection(tenantId, connectionId!.Value, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceSubmit => await Submit(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceReconcile => await Reconcile(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceDocumentFetch => await FetchDocument(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.MarketplaceDelivery => await Deliver(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.ManualOrderInvoiceDelivery => await DeliverManualOrderInvoiceDocument(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceCancellation => await Cancel(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceDueScan => await ScanDue(tenantId, cancellationToken),
                InvoicingJobTypes.StageCapabilityProbe => await StageCapabilityProbe(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                // ARC-006: a type this processor does not run dies as the worker's own router would, not as a refusal.
                _ => throw new JobProcessingException(JobExecutionResult.Dead("UNSUPPORTED_JOB_TYPE", $"Unsupported job type: {jobType}"))
            };
            // ARC-006: a refusal that named itself (Rejected) keeps its code; the rest stay F4, still Blocked as before. A run that
            // finished with its own note (Finished) ends with it.
            var result = succeeded
                ? finished ?? JobExecutionResult.Success()
                : rejection ?? JobExecutionResult.Blocked("F4_JOB_REJECTED", $"{jobType}: fatura işlemi, verisi ya da faturanın şu anki durumu nedeniyle yapılmadı.");
            await CloseSettledWaitingDeliveryJobs(tenantId, jobType, payloadJson);
            return result;
        }
        catch (JobProcessingException exception)
        {
            await CloseSettledWaitingDeliveryJobs(tenantId, jobType, payloadJson);
            return exception.Result;
        }
    }

    // After a job of an invoice ran, the invoice's other delivery jobs that still wait are closed at once when the invoice
    // went to review or was cancelled, or its delivery was confirmed (InvoiceDeliveryJobHygiene). Housekeeping only: it
    // reads what was saved, writes with guarded updates, and a failure here never changes the job's own result.
    private async Task CloseSettledWaitingDeliveryJobs(Guid tenantId, string jobType, string payloadJson)
    {
        if (jobType is not (InvoicingJobTypes.InvoiceSubmit or InvoicingJobTypes.InvoiceReconcile or InvoicingJobTypes.InvoiceDocumentFetch
                or InvoicingJobTypes.MarketplaceDelivery or InvoicingJobTypes.InvoiceCancellation)) return;
        if (DeliveryJobTarget(payloadJson) is not { } target) return;
        try
        {
            await InvoiceDeliveryJobHygiene.CloseWaitingJobsAsync(db, tenantId, target.InvoiceId, timeProvider.GetUtcNow(), CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { }
    }

    internal static string? PazaramaOrderId(string? customerSnapshotJson)
    {
        if (string.IsNullOrWhiteSpace(customerSnapshotJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(customerSnapshotJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("pazaramaOrderId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<bool> TestConnection(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == "TRENDYOL_EFATURAM", cancellationToken);
        if (connection is null) return Rejected("INVOICE_PROVIDER_CONNECTION_NOT_FOUND", "E-Faturam bağlantısı bulunamadı; bağlantı testi yapılmadı.");
        var now = timeProvider.GetUtcNow();
        connection.LastTestedAt = now;
        var result = await provider.TestConnectionAsync(Context(tenantId, connectionId, correlationId, "connection-test"), cancellationToken);
        connection.LastErrorCode = result.Error?.Code;
        connection.LastErrorClass = result.Error?.Class.ToString();
        if (result.IsSuccess)
        {
            connection.LastSuccessAt = now;
            // A passing test makes the provider ready to use. Creating an invoice stays a separate, confirmed action gated by the write switch.
            if (connection.Status is "DRAFT" or "VERIFIED") connection.Status = "ACTIVE";
            var capability = await db.PlatformCapabilities.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Code == InvoicingCapabilities.ConnectionTest, cancellationToken);
            if (capability is not null)
            {
                capability.SupportLevel = CapabilitySupportLevel.Supported;
                capability.SourceUrl = "https://developers.trendyolefaturam.com/OpenApi/Auth/sign-in";
                capability.SourceVersion = "1.0.0";
                capability.EvidenceNote = "Resmî sign-in sözleşmesi ve yapılandırılmış test hesabıyla x-access-token kanıtı.";
                capability.VerifiedAt = now;
                capability.BumpVersion();
            }
        }
        else
        {
            connection.Status = "DRAFT";
            connection.LastSuccessAt = null;
        }
        connection.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        if (!result.IsSuccess) throw JobProcessingException.FromAdapter(result.Error!);
        return true;
    }

    private static string NormalizeRemoteStatus(string? value) => string.IsNullOrWhiteSpace(value)
        ? "EMPTY"
        : value.Trim().Replace('-', '_').Replace(' ', '_').ToUpperInvariant();

    private async Task<Invoice?> FindInvoice(Guid tenantId, string payloadJson, CancellationToken cancellationToken)
    {
        try { using var document = JsonDocument.Parse(payloadJson); var id = document.RootElement.GetProperty("invoiceId").GetGuid(); return await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }

    private async Task<int> NextAttempt(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) => await db.InvoiceSubmissionAttempts.CountAsync(x => x.TenantId == tenantId && x.InvoiceId == invoiceId, cancellationToken) + 1;

    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotencyKey, IntegrationOperation operation = IntegrationOperation.Manual) => new(tenantId, connectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: operation);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
