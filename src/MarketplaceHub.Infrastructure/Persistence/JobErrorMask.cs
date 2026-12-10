using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one way the error text of a finished job reaches the queue's rows (the job's LastErrorSummary, its attempt's ErrorSummary and what is
// derived from them): the saved keys of the job's connection, in every form a marketplace's refusal can quote them (InlineRunSecrets), are
// replaced by a mask. An adapter's message can quote what it was sent; the worker's own runs (scheduled reads, the automatic connection
// test, the sends) used to write it as it came.
//
// The saved credential is read only when there is an error text and a connection: a run that ended without a summary, or a job without a
// connection, reads none, so a healthy queue costs nothing. Nothing is cached: a decrypted key lives only as long as the one call. When the
// keys cannot be read (the lookup fails, or the saved credential exists but cannot be decrypted) they are unknown, so the text is not written
// as it came: it is replaced by a fixed sentence, the error code stays, and one warning per connection and minute says so (never the
// exception's message). A connection with no saved credential at all has nothing to mask and its text is written as it is.
public sealed class JobErrorMask(IDataProtectionProvider protection, ILogger<JobErrorMask> logger)
{
    internal const string Hidden = "Hata metni gizlendi: kayıtlı kimlik okunamadığı için pazaryeri yanıtı saklanmadı.";

    public async Task<string?> MaskedAsync(AppDbContext db, Guid tenantId, Guid? connectionId, string? summary, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(summary) || connectionId is not { } id) return summary;
        try
        {
            var secrets = await InlineRunSecrets.ForRunAsync(db, protection, logger, tenantId, id, null, cancellationToken);
            // A saved credential that exists but could not be read gives the fixed sentence here too (its keys are unknown).
            return InlineRunSecrets.Masked(summary, secrets);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            InlineRunSecrets.Warn(logger, id, exception);
            return Hidden;
        }
    }
}
