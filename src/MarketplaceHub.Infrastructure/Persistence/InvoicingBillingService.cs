using System.Data;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService(
    AppDbContext db,
    CursorCodec cursors,
    IDataProtectionProvider dataProtection,
    IPrivateFileStorage files,
    IConfiguration configuration,
    TimeProvider timeProvider,
    IInvoiceProviderPort invoiceProvider,
    IInvoiceMarketplacePort? marketplace = null) : IInvoicingBillingService
{
    private const int WorkspaceCandidateScanBatchSize = 100_000;

    private readonly IDataProtector _taxProtector = dataProtection.CreateProtector("MarketplaceHub.InvoiceTaxIdentity.v1");

    private readonly IDataProtector _partyProtector = dataProtection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1");

    // The menu counters of Faturalar (every open panel page asks, ~3,150 times a day on live in Nov 2026). The full scan
    // reads every candidate package with its order, invoice, delivery and return state, so its result is kept per tenant
    // while nothing it reads changed (WorkspaceSummaryStampAsync), at most WorkspaceSummaryCacheLifetime. What is kept
    // does not depend on the clock: the uninvoiced count and the delivery times of the packages still waiting for an
    // invoice, from which the due-soon count is taken at each request, so it moves with time exactly as before.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, WorkspaceSummaryCacheEntry> WorkspaceSummaryCache = new();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> WorkspaceSummaryGates = new();

    internal static readonly TimeSpan WorkspaceSummaryCacheLifetime = TimeSpan.FromMinutes(5);

    // An attempt that may have created the invoice under its UUID: its result was never read (UNKNOWN, STARTED), the owner
    // only stated the provider shows none (a statement, not a provider answer), or the provider refused it for lack of
    // credit, a 409 the documentation lists without saying whether an invoice was created (B14A-04). Such an attempt keeps
    // the invoice's UUID (no redraft, ProviderRefusedEveryAttemptAsync) and its issue date (B14A-06, InvoiceIssueDatePolicy).
    internal static readonly Expression<Func<InvoiceSubmissionAttempt, bool>> MayHaveIssued = x =>
        x.Outcome != "FAILED" || x.ErrorCode == OperatorConfirmedNoRemoteInvoiceCode || x.ErrorCode == InvoiceSubmissionOutcomePolicy.InsufficientCreditCode;

    // Sign-in, authorization, capability, quota and the marketplace's invoice creation switch: each is answered before
    // the provider creates anything (TrendyolEFaturamErrorMapper, InvoiceSubmissionOutcomePolicy, Submit's creation gate).
    internal static readonly IReadOnlySet<string> PreProviderRefusalCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        InvoiceSubmissionOutcomePolicy.SignInUnavailableCode,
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

    public async Task<PageResult<InvoiceListView>> ListAsync(Guid tenantId, int limit, string? after, string? status, CancellationToken cancellationToken)
    {
        var afterId = Decode(after); var query = db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId
            && db.Orders.Any(order => order.TenantId == tenantId && order.Id == x.OrderId
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == order.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")));
        if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<InvoiceStatus>(status, true, out var parsed)) query = query.Where(x => x.Status == parsed);
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken); var orderIds = rows.Select(x => x.OrderId).Distinct().ToList();
        var numbers = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && orderIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.OrderNumber, cancellationToken);
        var packageIds = rows.Where(x => x.PackageId.HasValue).Select(x => x.PackageId!.Value).Distinct().ToArray();
        var marketplaceNumbers = packageIds.Length == 0
            ? new Dictionary<Guid, string?>()
            : await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == tenantId && packageIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.MarketplaceInvoiceNumber, cancellationToken);
        var hasMore = rows.Count > limit; var items = rows.Take(limit).Select(x => new InvoiceListView(x.Id, numbers.GetValueOrDefault(x.OrderId, "—"), x.InvoiceType, Status(x.Status), x.Currency, x.PayableTotal, ResolveInvoiceNumber(x.InvoiceNumber, x.PackageId is { } packageId ? marketplaceNumbers.GetValueOrDefault(packageId) : null), x.DueAt, x.CreatedAt, x.Version)).ToList();
        return new(items, hasMore ? cursors.Encode(rows[limit - 1].Id) : null, hasMore);
    }

    private InvoicePartySnapshot Snapshot(Invoice invoice, string role, string content, DateTimeOffset now) => new() { Id = Guid.CreateVersion7(), TenantId = invoice.TenantId, InvoiceId = invoice.Id, Role = role, ProtectedContent = _partyProtector.Protect(content), ContentHash = Hash(content), CreatedAt = now };

    private Guid Decode(string? cursor) => cursors.TryDecode(cursor, out var id) ? id : throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(cursor));

    private static bool Unapproved(string value) => value is "UNKNOWN" or "UNAPPROVED";

    private static string Status(InvoiceStatus value) => value.ToString().ToUpperInvariant();

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static long EventSequence(string sourceEventId) => long.TryParse(sourceEventId[(sourceEventId.LastIndexOf(':') + 1)..], out var value) ? value : 0;

    private static ServiceResult<T> Invalid<T>(string field, string message) => ServiceResult<T>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });

    private static ServiceResult<T> Refuse<T>(InvoiceIssueRefusal refusal) => ServiceResult<T>.Fail(refusal.Code, refusal.Message, 422);

    private static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);

    private static ServiceResult<T> BuyerRejected<T>() => ServiceResult<T>.Fail(InvoiceProblemNoticePolicy.BuyerRejectedRefusalCode, InvoiceProblemNoticePolicy.BuyerRejectedRefusalMessage, 409);

    private static ServiceResult<T> Precondition<T>(long version) => ServiceResult<T>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);

    private static ServiceResult<T> CapabilityUnknown<T>(string capability) => ServiceResult<T>.Fail("EXTERNAL_WRITE_NOT_ENABLED", "Bu bağlantıda dış yazma işlemi etkin değil.", 422);
}

internal sealed record InvoiceFiscalDeliveryPackageSnapshot(string? ExternalPackageId, string? CargoProviderExternalId, DateTimeOffset? StatusOccurredAt);
