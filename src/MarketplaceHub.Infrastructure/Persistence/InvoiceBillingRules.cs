using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal static class InvoiceBillingRules
{
    // An attempt that may have created the invoice under its UUID: its result was never read (UNKNOWN, STARTED), the owner
    // only stated the provider shows none (a statement, not a provider answer), or the provider refused it for lack of
    // credit, a 409 the documentation lists without saying whether an invoice was created (B14A-04). Such an attempt keeps
    // the invoice's UUID (no redraft without the owner's own statement, InvoiceWorkspaceConfirmedIssue) and its issue date (B14A-06, InvoiceIssueDatePolicy).
    internal static readonly Expression<Func<InvoiceSubmissionAttempt, bool>> MayHaveIssued = x =>
        x.Outcome != "FAILED" || x.ErrorCode == InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode || x.ErrorCode == InvoiceSubmissionOutcomePolicy.InsufficientCreditCode;

    // The same rule over attempts already read.
    internal static readonly Func<InvoiceSubmissionAttempt, bool> AttemptMayHaveIssued = MayHaveIssued.Compile();

    // Whether the provider holds, or may hold, the invoice from what is stored of it and its attempts: such an invoice is drafted again only after the owner's "Sağlayıcıda Fatura Yok".
    internal static async Task<bool> MayBeAtProviderAsync(AppDbContext db, Invoice invoice, CancellationToken cancellationToken) =>
        !string.IsNullOrWhiteSpace(invoice.ExternalReference) || !string.IsNullOrWhiteSpace(invoice.EttnUuid) || !string.IsNullOrWhiteSpace(invoice.InvoiceNumber)
        || await db.InvoiceSubmissionAttempts.AsNoTracking().Where(x => x.TenantId == invoice.TenantId && x.InvoiceId == invoice.Id).AnyAsync(MayHaveIssued, cancellationToken);

    // D-2: E-Faturam keeps its own reference on this connection (seen on an earlier invoice), so "not found" by our UUID proves nothing.
    internal static Task<bool> ProviderKeepsOwnIdAsync(AppDbContext db, Guid tenantId, Guid providerConnectionId, CancellationToken cancellationToken) =>
        db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == tenantId && issue.DedupeKey == InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(providerConnectionId), cancellationToken);

    // Sign-in, authorization, capability, quota and the marketplace's invoice creation switch: each is answered before
    // the provider creates anything (TrendyolEFaturamErrorMapper, InvoiceSubmissionOutcomePolicy, Submit's creation gate).
    internal static readonly IReadOnlySet<string> PreProviderRefusalCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        InvoiceSubmissionOutcomePolicy.SignInUnavailableCode,
        // Cancelled while it waited in the queue.
        InvoiceSubmissionOutcomePolicy.WithdrawnCode,
        "EFATURAM_SIGNIN_SCOPE_MISSING",
        "EFATURAM_AUTHENTICATION_FAILED",
        "EFATURAM_ACCESS_TOKEN_REJECTED",
        "EFATURAM_ACCESS_TOKEN_EXPIRED",
        "EFATURAM_ACCESS_TOKEN_NOT_ACTIVE",
        "EFATURAM_OPERATION_FORBIDDEN",
        "EFATURAM_CONFIGURATION_UNAVAILABLE",
        "EFATURAM_RATE_LIMITED",
        // D11: the gateway turned the request away (403 HTML page): it never reached E-Faturam.
        "EFATURAM_GATEWAY_BLOCKED",
        "CAPABILITY_NOT_VERIFIED",
        MarketplaceInvoiceCreationPolicy.DisabledErrorCode
    };

    internal static bool Unapproved(string value) => value is "UNKNOWN" or "UNAPPROVED";

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static long EventSequence(string sourceEventId) => long.TryParse(sourceEventId[(sourceEventId.LastIndexOf(':') + 1)..], out var value) ? value : 0;
}
