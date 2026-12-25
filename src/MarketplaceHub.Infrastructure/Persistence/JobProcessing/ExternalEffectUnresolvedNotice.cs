using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// An action whose outcome no read could tell. Its check waits for review in İşlem Takibi (never "Başarılı"), and the bell
// tells the action once, under the same key and rules as one found not applied (ExternalEffectNotAppliedNotice); the job
// alerts leave the check out (JobFailureAlerts). Nothing is sent again.
internal static class ExternalEffectUnresolvedNotice
{
    public const string Title = "İşlem Sonucu Doğrulanamadı";
    public const string Summary = "Pazaryerine gönderilen işlemin sonucu tekrarlanan doğrulamada kesinleşmedi; pazaryeri panelinden kontrol edin.";

    public static string Message(string? action) =>
        $"{ExternalEffectNotAppliedNotice.What(action)} yanıtsız kalmıştı; sonucu doğrulanamadı, uygulanıp uygulanmadığı bilinmiyor. Pazaryeri panelinden kontrol edin.";

    // A record without its action belongs to a queued write (a product, a label, a price, a split) whose own job stopped with
    // an unclear answer and rang then: no second bell when the record is closed a week later.
    public static Task RaiseAsync(AppDbContext db, ExternalEffectRecord effect, DateTimeOffset now, CancellationToken cancellationToken) =>
        effect.Action is null ? Task.CompletedTask : ExternalEffectNotAppliedNotice.WriteAsync(db, effect, Title, Message(effect.Action), now, cancellationToken);

    public static JobExecutionResult Review() => JobExecutionResult.ManualReview(ReturnPendingStockPolicy.UnresolvedCode, Summary);

    // The check run again (the owner's "Manuel Yeniden Dene", or a run cut off after its save) on a record already closed: it
    // still waits for review while the record's problem is open (or closed for its age alone), and is done once that closed or the
    // action was confirmed.
    public static async Task<JobExecutionResult> AgainAsync(AppDbContext db, ExternalEffectRecord effect, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = ExternalEffectIssues.Key(effect);
        if (effect.Outcome != ExternalEffectReconcilePolicy.UnresolvedOutcome
            || !await db.OperationalIssues.AsNoTracking().AnyAsync(x => x.TenantId == effect.TenantId && x.DedupeKey == key
                && (x.Status != IssueStatus.Resolved || x.ResolutionKind == OperationalIssueKinds.ResolvedStale), cancellationToken))
            return JobExecutionResult.Success();
        await RaiseAsync(db, effect, now, cancellationToken);
        return Review();
    }
}
