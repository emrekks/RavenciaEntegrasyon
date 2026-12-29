using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// "Eski Faturayı Kullan" (owner, 23 Dec 2026): his "Sağlayıcıda Fatura Yok" was wrong, the order's old invoice turned up at E-Faturam
/// (InvoiceReplacedDraftRead.FoundCode) and stopped the new draft. He sees what differs between the two and makes the old one the
/// order's invoice again. The old one is read at the provider once more and must be valid now; the new draft, never sent, is closed for
/// good; the old record takes the order's one sale slot and goes on as every issued invoice does (status read, document, marketplace
/// link by MarketplaceInvoiceLinkPolicy). Nothing here creates an invoice. A repeated call changes nothing.
/// </summary>
internal sealed class InvoiceOldInvoiceAdoption(
    AppDbContext db,
    TimeProvider timeProvider,
    IInvoiceProviderPort invoiceProvider,
    [FromKeyedServices(InvoicingBillingService.PartySnapshotProtectorPurpose)] IDataProtector partyProtector,
    InvoiceJobCommands jobCommands)
{
    internal const string AuditAction = "INVOICE_OLD_INVOICE_USED";
    // The code of the new draft closed for the old invoice: no watch and no pre-send read looks at it (it was never at the provider).
    internal const string ClosedDraftCode = "INVOICE_CLOSED_FOR_OLD_INVOICE";
    private const string NotOfferedCode = "OLD_INVOICE_NOT_AVAILABLE";
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private sealed record Pair(Invoice Old, Invoice Draft);

    public async Task<ServiceResult<OldInvoiceComparisonView>> CompareAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken)
    {
        var found = await FindPairAsync(db.Invoices.AsNoTracking(), tenantId, orderId, cancellationToken);
        return found.Succeeded ? await CompareAsync(found.Value!, cancellationToken) : ServiceResult<OldInvoiceComparisonView>.Fail(found.Error!.Code, found.Error.Message, found.Error.Status);
    }

    public async Task<ServiceResult<OldInvoiceUsedView>> UseAsync(Guid tenantId, Guid actorUserId, Guid orderId, Guid oldInvoiceId, Guid newInvoiceId, string? typedNumber, string correlationId, CancellationToken cancellationToken)
    {
        if (await AlreadyUsedAsync(tenantId, orderId, oldInvoiceId, newInvoiceId, cancellationToken) is { } done) return done;
        var found = await FindPairAsync(db.Invoices.AsNoTracking(), tenantId, orderId, cancellationToken);
        // The pair is read in two steps: another tab may have used the old invoice between them, and then it is the order's already.
        if (!found.Succeeded)
            return await AlreadyUsedAsync(tenantId, orderId, oldInvoiceId, newInvoiceId, cancellationToken) ?? Fail(found.Error!.Code, found.Error.Message, found.Error.Status);
        var seen = found.Value!;
        if (seen.Old.Id != oldInvoiceId || seen.Draft.Id != newInvoiceId) return Changed();
        // What he approved is worked out again from the two frozen records, never taken from the request.
        var comparison = await CompareAsync(seen, cancellationToken);
        if (!comparison.Succeeded) return Fail(comparison.Error!.Code, comparison.Error.Message, comparison.Error.Status);
        var typed = string.IsNullOrWhiteSpace(typedNumber) ? null : typedNumber.Trim().ToUpperInvariant();
        if (typed is null && comparison.Value!.OldInvoiceNumber is null)
            return Fail("OLD_INVOICE_NUMBER_REQUIRED", "Eski faturanın numarası panelde yok. E-Faturam portalındaki fatura numarasını yazın; hiçbir şey değişmedi.", 422);
        if (typed is not null && !InvoiceIssuePolicy.IsGibInvoiceNumber(typed))
            return Fail("OLD_INVOICE_NUMBER_INVALID", "Fatura numarası 16 karakter olmalı: 3 harf ya da rakam, ardından 13 rakam (örnek: ABC2026000000001). Hiçbir şey değişmedi.", 422);
        // The typed number may be the only one there is, and it goes to the marketplace: its year must at least be the invoice's own.
        if (typed is not null && comparison.Value is { IssueDateCertain: true, OldIssuedAt: { } issuedAt } && issuedAt.ToOffset(TurkeyClock.Offset) is var day
            && typed[3..7] != day.Year.ToString("0000", CultureInfo.InvariantCulture))
            return Fail("OLD_INVOICE_NUMBER_YEAR", $"Yazdığınız numaradaki yıl {typed[3..7]}, eski faturanın tarihi ise {day:dd.MM.yyyy}; hiçbir şey değişmedi. Numarayı E-Faturam portalından yeniden kopyalayın.", 422);
        var (refusal, readNumber) = await ReadAtProviderAsync(seen.Old, correlationId, cancellationToken);
        if (refusal is not null) return refusal;
        // E-Faturam's own number stands before the stored and the typed one; any two that differ stop it: it may be another invoice.
        string?[] known = [readNumber, comparison.Value!.OldInvoiceNumber, typed];
        var numbers = known.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (numbers.Length > 1)
            return Fail("OLD_INVOICE_NUMBER_DIFFERS", $"Eski faturanın numarası {(readNumber is null ? "panelde" : "E-Faturam'da")} {numbers[0]}, "
                + $"{(typed is null ? "panelde" : "yazdığınız ise")} {numbers[^1]}; hiçbir şey değişmedi. Numarayı E-Faturam portalında kontrol edin.", 409);
        return await SerializableWriteRetry.RunAsync(db, token => SwapAsync(tenantId, actorUserId, orderId, seen, comparison.Value!, numbers[0], correlationId, token), Changed, cancellationToken);
    }

    // The 16-character number a marketplace takes; anything else is no number the panel can use.
    private static string? NumberOf(string? number) => InvoiceIssuePolicy.IsGibInvoiceNumber(number) ? number!.Trim().ToUpperInvariant() : null;

    private static ServiceResult<OldInvoiceUsedView> Fail(string code, string message, int status) => ServiceResult<OldInvoiceUsedView>.Fail(code, message, status);

    private static ServiceResult<OldInvoiceUsedView> Changed() =>
        Fail("OLD_INVOICE_CHANGED", "Siparişin faturası bu pencere açıldıktan sonra değişti; hiçbir şey yapılmadı. Listeyi yenileyip yeniden bakın.", 409);

    // Pressed twice, or in two tabs: the old invoice already is the order's invoice and the draft is closed for it.
    private async Task<ServiceResult<OldInvoiceUsedView>?> AlreadyUsedAsync(Guid tenantId, Guid orderId, Guid oldInvoiceId, Guid newInvoiceId, CancellationToken cancellationToken) =>
        await db.Invoices.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.OrderId == orderId && x.Id == oldInvoiceId && x.SequencePurpose == "SALE", cancellationToken)
        && await db.Invoices.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.OrderId == orderId && x.Id == newInvoiceId && x.SequencePurpose == "REPLACED" && x.LastErrorCode == ClosedDraftCode, cancellationToken)
            ? ServiceResult<OldInvoiceUsedView>.Ok(new(true, "Eski fatura zaten bu siparişin faturası."))
            : null;

    // The order's new draft that stopped because of the old invoice, and that one old invoice. The draft never reached the provider.
    private async Task<ServiceResult<Pair>> FindPairAsync(IQueryable<Invoice> invoices, Guid tenantId, Guid orderId, CancellationToken cancellationToken)
    {
        var draft = await invoices.Where(x => x.TenantId == tenantId && x.OrderId == orderId && x.OriginalInvoiceId == null && x.SequencePurpose == "SALE")
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (draft is null || !StoppedForOldInvoice(draft.Status, draft.LastErrorCode, draft.ExternalReference))
            return ServiceResult<Pair>.Fail(NotOfferedCode, "Bu siparişte, eski faturası bulunduğu için duran bir yeni fatura yok.", 409);
        if (await InvoiceBillingRules.MayBeAtProviderAsync(db, draft, cancellationToken))
            return ServiceResult<Pair>.Fail("OLD_INVOICE_NEW_ALSO_SENT", "Yeni fatura da gönderilmiş olabilir; önce onu portalda netleştirin.", 409);
        var olds = (await invoices.Where(x => x.TenantId == tenantId && x.OrderId == orderId && x.OriginalInvoiceId == null && x.SequencePurpose == "REPLACED" && x.Status == InvoiceStatus.ManualReview)
            .ToListAsync(cancellationToken)).Where(InvoiceReplacedDraftRead.SeenValid).ToList();
        if (olds.Count > 1)
            return ServiceResult<Pair>.Fail("OLD_INVOICE_AMBIGUOUS", "E-Faturam'da bu siparişin birden fazla eski faturası görünüyor; panel birini kendiliğinden seçmez. Portalda fazla olanı iptal edin.", 409);
        return olds is [{ LastErrorCode: InvoiceReplacedDraftRead.FoundCode } old] && !string.IsNullOrWhiteSpace(old.ExternalReference)
            ? ServiceResult<Pair>.Ok(new(old, draft))
            : ServiceResult<Pair>.Fail(NotOfferedCode, "Bu siparişin E-Faturam'da bulunmuş bir eski faturası yok.", 409);
    }

    // The row's own rule for the button (InvoiceWorkspaceItemView.CanUseOldInvoice): the stored fields of the order's sale invoice.
    internal static bool StoppedForOldInvoice(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        status == InvoiceStatus.ManualReview && lastErrorCode == InvoiceReplacedDraftRead.FoundCode && string.IsNullOrWhiteSpace(externalReference);

    // Read now, by the reference it was found under: only an invoice E-Faturam calls valid is used; anything else changes nothing.
    private async Task<(ServiceResult<OldInvoiceUsedView>? Refusal, string? Number)> ReadAtProviderAsync(Invoice old, string correlationId, CancellationToken cancellationToken)
    {
        const string code = "OLD_INVOICE_NOT_VALID_AT_PROVIDER", unread = "OLD_INVOICE_UNREAD";
        if (!await jobCommands.ReadGate(old.TenantId, old.ProviderConnectionId, InvoicingCapabilities.InvoiceStatusRead, cancellationToken))
            return (Fail(unread, "E-Faturam bağlantısı durum sorgusuna uygun değil; eski fatura okunamadığı için hiçbir şey değişmedi.", 409), null);
        var read = await invoiceProvider.QueryStatusAsync(
            new AdapterContext(old.TenantId, old.ProviderConnectionId, correlationId, $"use-old-invoice:{old.Id:N}", timeProvider.GetUtcNow().AddMinutes(1)),
            new ExternalInvoiceReference(old.ExternalReference!, old.EttnUuid ?? InvoiceProviderIdentityPolicy.UuidToRead(old.ExternalReference), old.InvoiceType), cancellationToken);
        if (!read.IsSuccess)
            return (read.Error!.Code == InvoiceProviderIdentityPolicy.NotFoundAtProviderCode
                ? Fail(code, "E-Faturam eski faturayı şimdi bulamadı; hiçbir şey değişmedi. E-Faturam portalında kontrol edin.", 409)
                : Fail(unread, "Eski fatura E-Faturam'dan okunamadı; hiçbir şey değişmedi. Birkaç dakika sonra yeniden deneyin.", 409), null);
        return (read.Value!.CanonicalStatus switch
        {
            "ACCEPTED" => null,
            "CANCELLED" => Fail(code, "Eski fatura E-Faturam'da iptal edilmiş; kullanılamaz ve hiçbir şey değişmedi. Yeni fatura için Tekrar Dene'yi seçin.", 409),
            "REJECTED" => Fail(code, "E-Faturam eski faturayı hatalı ya da reddedilmiş gösteriyor; kullanılamaz ve hiçbir şey değişmedi. E-Faturam portalında kontrol edin.", 409),
            "PENDING" => Fail(code, "E-Faturam eski faturayı henüz işliyor; hiçbir şey değişmedi. Birkaç dakika sonra yeniden deneyin.", 409),
            _ => Fail(code, "E-Faturam eski faturanın durumunu panelin tanımadığı bir değerle bildirdi; hiçbir şey değişmedi. E-Faturam portalında kontrol edin.", 409)
        }, NumberOf(read.Value.InvoiceNumber));
    }

    // Under the order's invoice lock, in one transaction: the draft leaves the sale slot first, then the old invoice takes it (the
    // order's one sale invoice is a unique index). A record that moved since it was read stops the whole change.
    private async Task<ServiceResult<OldInvoiceUsedView>> SwapAsync(Guid tenantId, Guid actorUserId, Guid orderId, Pair seen, OldInvoiceComparisonView comparison, string number, string correlationId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!await InvoiceOrderMutationLock.AcquireAsync(db, tenantId, orderId, cancellationToken)) return InvoicingResults.NotFound<OldInvoiceUsedView>();
        if (await AlreadyUsedAsync(tenantId, orderId, seen.Old.Id, seen.Draft.Id, cancellationToken) is { } done) return done;
        var found = await FindPairAsync(db.Invoices, tenantId, orderId, cancellationToken);
        if (!found.Succeeded || found.Value is not { } pair || (pair.Old.Id, pair.Old.Version, pair.Draft.Id) != (seen.Old.Id, seen.Old.Version, seen.Draft.Id)) return Changed();
        var (old, draft) = (pair.Old, pair.Draft);
        var now = timeProvider.GetUtcNow();
        // The stopped ones too: the draft's stop is settled here, so its job is no open problem and rings no bell a day later (OpenJobFailures).
        var jobs = await db.IntegrationJobs.Where(job => job.TenantId == tenantId && job.PayloadJson.Contains(draft.Id.ToString())
            && job.Status != JobStatus.Succeeded && job.Status != JobStatus.Cancelled).ToListAsync(cancellationToken);
        if (jobs.Any(job => job.Status == JobStatus.Leased))
            return Fail("INVOICE_JOB_STILL_RUNNING", "Bu fatura için işlem hâlâ sürüyor. Birkaç dakika bekleyip tekrar deneyin.", 409);
        foreach (var job in jobs)
            Jobs.JobStateMachine.Cancel(db, job, now, ClosedDraftCode, "Siparişin eski faturası kullanıldığı için yeni taslağın gönderimi durduruldu.", Jobs.JobEvent.Publish);

        var (saleKey, guarded) = (draft.IdempotencyKey, draft.OrderFiscalGuarded);
        draft.SequencePurpose = "REPLACED";
        draft.IdempotencyKey = $"replaced:{draft.Id:N}";
        draft.OrderFiscalGuarded = false;
        InvoiceStatusTransition.Move(draft, InvoiceStatus.CancelledLocal, ClosedDraftCode);
        draft.UpdatedAt = now;
        draft.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);

        old.SequencePurpose = "SALE";
        old.IdempotencyKey = saleKey;
        old.OrderFiscalGuarded = guarded;
        old.InvoiceNumber = number;
        old.EttnUuid ??= InvoiceProviderIdentityPolicy.UuidToRead(old.ExternalReference);
        var held = await HeldForOwnerAsync(old, comparison.IssueDateCertain, cancellationToken);
        if (comparison.IssueDateCertain) old.IssuedAt = comparison.OldIssuedAt;
        if (held is null) InvoiceStatusTransition.Move(old, InvoiceStatus.Submitted, null);
        else InvoiceStatusTransition.Move(old, InvoiceStatus.ManualReview, held);
        old.UpdatedAt = now;
        old.BumpVersion();
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = AuditAction,
            TargetType = "Invoice",
            TargetId = old.Id.ToString("D"),
            // Which fields differed, never what they held.
            Reason = $"closed-draft:{draft.Id:D}; farklar: {(comparison.Differences.Count == 0 ? "yok" : string.Join(", ", comparison.Differences.Select(difference => difference.Label).Distinct()))}",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { ConstraintName: InvoiceProviderIdentityConflict.InvoiceNumberIndex })
        {
            // Rolled back whole; nothing of it may be saved with the request's own record.
            foreach (var entry in db.ChangeTracker.Entries().Where(entry => entry.State is EntityState.Added or EntityState.Modified).ToList()) entry.State = EntityState.Detached;
            return Fail("OLD_INVOICE_NUMBER_TAKEN", "Bu fatura numarası başka bir faturada kayıtlı; hiçbir şey değişmedi. Numarayı E-Faturam portalında kontrol edin.", 409);
        }
        // The path of every invoice whose result is read: accepted, then its document, then the marketplace link (InvoiceReconcileJob).
        // One that waits for the owner gets its document only: a document in review starts no delivery (InvoiceDocumentFetchJob).
        await jobCommands.AddJob(old, held is null ? InvoicingJobTypes.InvoiceReconcile : InvoicingJobTypes.InvoiceDocumentFetch, $"old-invoice-used:{draft.Id:N}", correlationId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await CloseNoticesAsync(old, draft, held);
        return ServiceResult<OldInvoiceUsedView>.Ok(new(true, held switch
        {
            null => "Eski fatura siparişin faturası oldu; yeni taslak kapatıldı. Belgesi okununca pazaryerine gönderilmesi denenir; sonucu satırda görünür.",
            InvoiceIssueDatePolicy.IssueDateUnverifiedCode => "Eski fatura siparişin faturası oldu; yeni taslak kapatıldı. Fatura tarihi doğrulanamadığı için pazaryerine kendiliğinden gönderilmez; satırdaki açıklamayı izleyin.",
            _ => "Eski fatura siparişin faturası oldu; yeni taslak kapatıldı. Siparişte elle eklenmiş bir fatura olduğu için pazaryerine kendiliğinden gönderilmez; satırdaki açıklamayı izleyin."
        }));
    }

    // Why the old invoice waits for the owner instead of going on to the marketplace: the rules an invoice found by a read has anyway.
    private async Task<string?> HeldForOwnerAsync(Invoice old, bool issueDateCertain, CancellationToken cancellationToken)
    {
        if (!issueDateCertain) return InvoiceIssueDatePolicy.IssueDateUnverifiedCode;
        var uploadedByHand = await db.ManualOrderInvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == old.TenantId && x.OrderId == old.OrderId && x.Status == "ACTIVE", cancellationToken)
            || (await db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == old.TenantId && x.OrderId == old.OrderId).Select(x => x.ManualInvoiceStatus).ToListAsync(cancellationToken))
                .Any(MarketplaceInvoiceStatePolicy.IsManuallyUploaded);
        return uploadedByHand ? InvoiceDeliveryRecoveryRules.ManualDocumentPresentCode : null;
    }

    // Both notices end: the old invoice's "incelemenizi bekliyor" (raised again with its own reason when it is held) and the draft's.
    private Task CloseNoticesAsync(Invoice old, Invoice draft, string? held)
    {
        var closing = new InvoiceProblemNoticePolicy.Closing("Eski Fatura Kullanıldı", "Siparişin E-Faturam'daki eski faturasını kullandınız; yeni taslak gönderilmeden kapatıldı.", PanelNotificationSeverities.Success);
        return InvoiceProblemNotices.RecordAsync(db,
        [
            new InvoiceProblemNotices.Change(draft.TenantId, draft.Id, draft.OrderId, null, draft.Status, draft.LastErrorCode, draft.ExternalReference, [(InvoiceProblemNoticePolicy.State.ResultUnknown, closing)]),
            new InvoiceProblemNotices.Change(old.TenantId, old.Id, old.OrderId, held is null ? null : InvoiceProblemNoticePolicy.State.ReviewRequired, old.Status, old.LastErrorCode, old.ExternalReference,
                [(InvoiceProblemNoticePolicy.State.ReviewRequired, closing)], EnteredProblem: held is not null)
        ]);
    }

    // What the two frozen records say differently. A receiver that cannot be read is never guessed: the old invoice is then not used.
    private async Task<ServiceResult<OldInvoiceComparisonView>> CompareAsync(Pair pair, CancellationToken cancellationToken)
    {
        var (old, draft) = (pair.Old, pair.Draft);
        var (oldReceiver, newReceiver) = (await ReceiverAsync(old, cancellationToken), await ReceiverAsync(draft, cancellationToken));
        if (oldReceiver is null || newReceiver is null)
            return ServiceResult<OldInvoiceComparisonView>.Fail("OLD_INVOICE_RECEIVER_UNREADABLE",
                "Eski ya da yeni faturanın alıcı bilgisi panelde okunamadı; fark gösterilemediği için eski fatura buradan kullanılamaz. E-Faturam portalında kontrol edin.", 409);
        List<OldInvoiceDifferenceView> differences = [];
        void Add(string label, string? was, string? now)
        {
            if (!string.Equals(was ?? "", now ?? "", StringComparison.Ordinal)) differences.Add(new(label, was, now));
        }
        Add("Fatura Türü", TypeName(old.InvoiceType), TypeName(draft.InvoiceType));
        Add("Alıcı Türü", oldReceiver.IsCorporate ? "Kurumsal" : "Bireysel", newReceiver.IsCorporate ? "Kurumsal" : "Bireysel");
        var (was, now) = (oldReceiver.Recipient, newReceiver.Recipient);
        Add("Alıcı Adı", Joined(" ", was.Name, was.Surname), Joined(" ", now.Name, now.Surname));
        Add("Vergi ya da T.C. Kimlik No", was.TaxId, now.TaxId);
        Add("Vergi Dairesi", was.TaxOffice, now.TaxOffice);
        Add("Adres", Joined(", ", was.Address, was.District, was.City, was.PostalCode, was.CountryCode), Joined(", ", now.Address, now.District, now.City, now.PostalCode, now.CountryCode));
        Add("E-posta", was.Email, now.Email);
        Add("Telefon", was.Phone, now.Phone);
        Add("Fatura Tutarı", Money(old.PayableTotal, old), Money(draft.PayableTotal, draft));
        Add("KDV Tutarı", Money(old.TaxTotal, old), Money(draft.TaxTotal, draft));
        Add("İndirim", Money(old.DiscountTotal, old), Money(draft.DiscountTotal, draft));
        differences.AddRange(await LineDifferencesAsync(old, draft, cancellationToken));
        var (issuedAt, certain) = await IssueDateAsync(old, cancellationToken);
        var hold = await HeldForOwnerAsync(old, certain, cancellationToken) switch
        {
            null => null,
            InvoiceIssueDatePolicy.IssueDateUnverifiedCode => OldInvoiceDeliveryHolds.IssueDateUnverified,
            _ => OldInvoiceDeliveryHolds.ManualDocument
        };
        return ServiceResult<OldInvoiceComparisonView>.Ok(new(old.Id, draft.Id, NumberOf(old.InvoiceNumber), issuedAt, certain, Joined(" ", was.Name, was.Surname), Money(old.PayableTotal, old), differences, hold));
    }

    private async Task<EfaturamRecipientReading?> ReceiverAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        var content = await db.InvoicePartySnapshots.AsNoTracking().Where(x => x.TenantId == invoice.TenantId && x.InvoiceId == invoice.Id && x.Role == "RECEIVER")
            .Select(x => x.ProtectedContent).SingleOrDefaultAsync(cancellationToken);
        if (content is null) return null;
        try
        {
            using var snapshot = JsonDocument.Parse(partyProtector.Unprotect(content));
            var customer = InvoiceDeliveryPolicies.SnapshotString(snapshot.RootElement, "CustomerSnapshotJson");
            var address = InvoiceDeliveryPolicies.SnapshotString(snapshot.RootElement, "InvoiceAddressSnapshotJson");
            return string.IsNullOrWhiteSpace(customer) || string.IsNullOrWhiteSpace(address) ? null : TrendyolEFaturamRecipientReader.ReadRecipient(customer, address, invoice.InvoiceType);
        }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
    }

    // Paired by order line, as the last check before issuing pairs them (InvoicePreIssueCheck.Describe).
    private async Task<IEnumerable<OldInvoiceDifferenceView>> LineDifferencesAsync(Invoice old, Invoice draft, CancellationToken cancellationToken)
    {
        var lines = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == old.TenantId && (x.InvoiceId == old.Id || x.InvoiceId == draft.Id)).OrderBy(x => x.LineSequence).ToListAsync(cancellationToken);
        return lines.GroupBy(line => line.OrderLineId ?? line.Id)
            .Select(group => new OldInvoiceDifferenceView("Ürün Satırı", LineText(group.Where(line => line.InvoiceId == old.Id), old), LineText(group.Where(line => line.InvoiceId == draft.Id), draft)))
            .Where(difference => difference.Old != difference.New);
    }

    private static string? LineText(IEnumerable<InvoiceLine> lines, Invoice invoice) =>
        Joined("; ", [.. lines.Select(line => string.Create(Turkish, $"{line.DescriptionSnapshot}, {line.Quantity:0.##} adet, {Money(line.LineTotal, invoice)}, indirim {Money(line.DiscountAmount, invoice)}, KDV %{line.VatRate:0.##}"))]);

    // The day the old invoice carries. Its stamp may have been cleared by the owner's statement (another day): the one Istanbul day of every
    // send that may have issued it says it then; sends of several days leave it open (InvoiceIssueDatePolicy).
    private async Task<(DateTimeOffset? IssuedAt, bool Certain)> IssueDateAsync(Invoice old, CancellationToken cancellationToken)
    {
        var sends = await db.InvoiceSubmissionAttempts.AsNoTracking().Where(x => x.TenantId == old.TenantId && x.InvoiceId == old.Id)
            .Where(InvoiceBillingRules.MayHaveIssued).OrderBy(x => x.StartedAt).Select(x => x.StartedAt).ToListAsync(cancellationToken);
        if (sends.Count == 0) return (null, false);
        var stamp = old.IssuedAt ?? sends[0];
        return sends.All(send => InvoiceIssueDatePolicy.SameDay(send, stamp)) ? (stamp, true) : (null, false);
    }

    private static string TypeName(string invoiceType) => invoiceType == "EARSIVFATURA" ? "e-Arşiv" : "e-Fatura";

    private static string Money(decimal amount, Invoice invoice) => string.Create(Turkish, $"{amount:N2} {(invoice.Currency == "TRY" ? "TL" : invoice.Currency)}");

    private static string? Joined(string separator, params string?[] parts) =>
        string.Join(separator, parts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim())) is { Length: > 0 } text ? text : null;
}
