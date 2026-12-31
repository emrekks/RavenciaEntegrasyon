using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// Saving a connection's keys is one step (owner, 5 Dec 2026: "Kaydet her şeyi yapmalı"). The new keys are stored and
// checked with the same connection test Bağlantıyı Test Et runs, in one transaction:
// - the check passes: the keys stay and the connection keeps its state. One that was active is active again in the
//   same request (no Aktifleştir click); one the owner switched off or hid stays so; a new one is verified, and the caller opens it at once
//   (ConnectionOpeningService).
// - the check fails on a connection whose current keys work: nothing is saved (the transaction is rolled back), the
//   store keeps running on its working keys and the marketplace's own answer is returned. A check that could not tell
//   (timeout, marketplace fault, quota) is not a pass either: unknown stays unknown, so nothing is saved then as well.
// - the check fails on a connection without working keys (none yet, or refused already): there is nothing to protect,
//   so the new keys are kept, the connection is not active (DRAFT, or its switched-off/hidden state) and the answer
//   says why.
// Settings (external writes, invoice creation, flows) are never touched here; RotateCredentialAsync keeps them.
// The check is recorded as a job of the connection, written outside this transaction (ARC-007 F3; ConnectionTestInlineRunner).
public sealed class ConnectionCredentialSave(AppDbContext db, IMarketplaceConnectionService connections, IMarketplaceJobProcessor marketplaceProcessor, IInvoicingJobProcessor invoicingProcessor, IServiceScopeFactory scopes)
{
    public const string CheckRefusedCode = "CREDENTIAL_CHECK_REFUSED";
    public const string CheckUnknownCode = "CREDENTIAL_CHECK_UNKNOWN";
    public const string SavedUnverifiedCode = "CREDENTIAL_SAVED_UNVERIFIED";

    public async Task<ServiceResult<ConnectionView>> SaveAsync(Guid tenantId, Guid id, long expectedVersion, CredentialCommand command, string correlationId, CancellationToken cancellationToken)
    {
        var before = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED")
            .Select(x => new { x.PlatformCode, x.Status, x.LastSuccessAt, x.LastErrorClass })
            .SingleOrDefaultAsync(cancellationToken);
        // Not found, out of scope and the like: the rotation gives its own answer and changes nothing.
        if (before is null || !ActiveIntegrationScope.Contains(before.PlatformCode))
            return await connections.RotateCredentialAsync(tenantId, id, expectedVersion, command, cancellationToken);
        // Working keys: ones a test has accepted and nothing has refused since (a gateway block or a timeout says
        // nothing against the keys).
        var hadCredential = await db.PlatformCredentials.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.RevokedAt == null, cancellationToken);
        var working = hadCredential && before.LastSuccessAt is not null && before.LastErrorClass != nameof(AdapterErrorClass.Authentication);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var saved = await connections.RotateCredentialAsync(tenantId, id, expectedVersion, command, cancellationToken);
        if (!saved.Succeeded)
        {
            await RollbackAsync(transaction);
            return saved;
        }

        JobExecutionResult check;
        try
        {
            // ARC-007 F3: the check is a job of the connection (İşlem Takibi shows it), like Bağlantıyı Test Et. Its row is written
            // through a context and a connection of its own, outside this transaction, so that rolling the keys back does not take
            // the record of the check away. The processor still runs on this context and reads the new keys inside the transaction.
            // The job carries no key (its payload is "{}"); a server that dies mid-save loses the uncommitted keys with the
            // transaction, and the worker then tests the keys that are saved, which is what a lost check should do.
            var marketplace = ActiveIntegrationScope.IsMarketplace(before.PlatformCode);
            await using var jobScope = scopes.CreateAsyncScope();
            var runner = new ConnectionTestInlineRunner(jobScope.ServiceProvider.GetRequiredService<AppDbContext>(), jobScope.ServiceProvider.GetRequiredService<IJobLeaseService>(),
                marketplaceProcessor, invoicingProcessor, jobScope.ServiceProvider.GetRequiredService<TimeProvider>(), jobScope.ServiceProvider.GetRequiredService<IDataProtectionProvider>(),
                jobScope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ConnectionTestInlineRunner>>());
            // The keys just typed (not saved yet) and the saved ones are masked in the error text the job keeps: a marketplace's
            // refusal can quote what it was sent. The answer to the caller below is the text as it came.
            check = await runner.RunAsync(tenantId, id, marketplace ? MarketplaceJobTypes.ForPlatform(before.PlatformCode, MarketplaceJobTypes.ConnectionTest) : InvoicingJobTypes.ConnectionTest,
                marketplace, correlationId, command, cancellationToken);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or TenantClosedException))
        {
            // The check broke off midway: its writes may be half done, so nothing of this save is kept.
            await RollbackAsync(transaction);
            return ServiceResult<ConnectionView>.Fail(CheckUnknownCode, Message(before.PlatformCode, refused: false, saved: false, null), 422);
        }

        // The tenant was closed meanwhile: says nothing about the keys, and nothing of this save is kept (the transaction ends uncommitted).
        if (check.ErrorCode == TenantGate.ClosedCode) throw new TenantClosedException(tenantId);

        // The processor may have dropped what it tracked; the connection is read again inside the transaction.
        db.ChangeTracker.Clear();
        var connection = await db.PlatformConnections.SingleAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (check.Succeeded)
        {
            var status = before.Status switch
            {
                "ACTIVE" => "ACTIVE",
                "DISABLED" or "HIDDEN" => before.Status,
                _ => connection.Status
            };
            if (connection.Status != status)
            {
                connection.Status = status;
                connection.BumpVersion();
            }
            // Back as it was: it waits for no opening.
            if (status == ConnectionStatus.Active) connection.OpeningState = null;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return await connections.GetAsync(tenantId, id, cancellationToken);
        }

        // The boxes to correct (ConnectionCheckFields), read before the test's own writes are taken back.
        var fields = ConnectionCheckFields.For(before.PlatformCode, connection.LastErrorCode, connection.LastErrorClass).ToDictionary(field => field, _ => new[] { check.ErrorSummary?.WithoutRetryPromise() ?? "Bu bilgiyi kontrol edin." });
        var refused = check.Kind is JobCompletionKind.Blocked or JobCompletionKind.Dead;
        // Another job held the connection: the marketplace was not asked at all.
        var busy = check.ErrorCode == "CONNECTION_OPERATION_BUSY";
        // The marketplace took the keys; the panel does not take the store.
        var usedElsewhere = check.ErrorCode == StoreClaims.UsedElsewhereCode;
        if (working)
        {
            await RollbackAsync(transaction);
            return ServiceResult<ConnectionView>.Fail(refused ? CheckRefusedCode : CheckUnknownCode, Message(before.PlatformCode, refused, saved: false, check.ErrorSummary, busy, usedElsewhere), 422, fields);
        }

        // Nothing worked before: the new keys are kept, the connection is not active.
        var keptStatus = before.Status is "DISABLED" or "HIDDEN" ? before.Status : "DRAFT";
        if (connection.Status != keptStatus)
        {
            connection.Status = keptStatus;
            connection.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult<ConnectionView>.Fail(SavedUnverifiedCode, Message(before.PlatformCode, refused, saved: true, check.ErrorSummary, busy, usedElsewhere, retries: keptStatus == ConnectionStatus.Draft), 422, fields);
    }

    private async Task RollbackAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        await transaction.RollbackAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
    }

    internal static string Message(string platformCode, bool refused, bool saved, string? reason, bool busy = false, bool usedElsewhere = false, bool retries = true)
    {
        var platform = PlatformName(platformCode);
        if (busy)
            return saved
                ? $"Kimlik bilgileri kaydedildi ama denenmedi: bu bağlantıda başka bir işlem sürdüğü için {platform} tarafına sorulmadı. Bağlantı doğrulanana kadar aktif değil.{(retries ? " Panel birazdan kendisi dener." : "")}"
                : $"Yeni kimlik bilgileri kaydedilmedi: bu bağlantıda başka bir işlem sürdüğü için {platform} tarafına sorulmadı. Bağlantı mevcut bilgilerle çalışmaya devam ediyor. Süren işlem bitince yeniden kaydedin.";
        if (usedElsewhere)
            return $"{StoreClaims.UsedElsewhereMessage} {(saved ? "Kimlik bilgileri kaydedildi, bağlantı aktif değil." : "Yeni kimlik bilgileri kaydedilmedi, bağlantı mevcut bilgilerle çalışmaya devam ediyor.")}";
        // Where the sentence itself says to save again, the answer's own "try again" is left out.
        if (saved == refused) reason = reason?.WithoutRetryPromise();
        var answer = string.IsNullOrWhiteSpace(reason) ? "" : $" Pazaryerinin yanıtı: {reason.Trim().TrimEnd('.')}.";
        if (saved)
            return refused
                ? $"Kimlik bilgileri kaydedildi ama {platform} kabul etmedi; bağlantı aktif değil.{answer} Bilgileri kontrol edip yeniden kaydedin."
                : $"Kimlik bilgileri kaydedildi ama {platform} şu an doğrulanamadı; bağlantı doğrulanana kadar aktif değil.{answer}";
        return refused
            ? $"{platform} yeni kimlik bilgilerini kabul etmedi; bilgiler kaydedilmedi, bağlantı mevcut bilgilerle çalışmaya devam ediyor.{answer}"
            : $"{platform} yeni kimlik bilgilerini şu an doğrulayamadı; bilgiler kaydedilmedi, bağlantı mevcut bilgilerle çalışmaya devam ediyor. Biraz sonra yeniden kaydedin.{answer}";
    }

    private static string PlatformName(string platformCode) => platformCode switch
    {
        MarketplaceDisplayNames.EFaturamCode => "Trendyol E-Faturam",
        _ => MarketplaceDisplayNames.Of(platformCode, "Pazaryeri")
    };
}
