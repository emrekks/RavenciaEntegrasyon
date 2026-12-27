using System.Data;
using System.Security.Cryptography;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.SalesResults;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class ReturnDecisionService
{
    public async Task<ServiceResult<ReturnDetailView>> MarkReturnReceivedAsync(Guid tenantId, Guid userId, Guid claimId, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var claim = await db.ReturnClaims.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == claimId
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")), cancellationToken);
        if (claim is null) return NotFound<ReturnDetailView>();
        if (claim.Version != expectedVersion) return Precondition<ReturnDetailView>(claim.Version);
        if (claim.Status is not (ReturnClaimStatus.Requested or ReturnClaimStatus.InTransit)) return ServiceResult<ReturnDetailView>
            .Fail("RETURN_RECEIPT_NOT_ALLOWED", "Teslim alındı işlemi yalnız talep oluşturulan veya kargodaki iadeler için kullanılabilir.", 409);
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == claim.ConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (!ReturnReceiptAllowed(platformCode)) return ServiceResult<ReturnDetailView>
            .Fail("RETURN_RECEIPT_NOT_ALLOWED",
                "Bu pazaryerinde iade kararı, pazaryeri iadeyi aksiyon bekliyor durumuna aldığında açılır; teslim alındı işareti kullanılmaz.", 409);
        if (!ReturnClaimStateMachine.CanTransition(claim.Status, ReturnClaimStatus.ActionRequired)) return ServiceResult<ReturnDetailView>.Fail("RETURN_STATE_CONFLICT", "İade durumu aksiyon bekliyor durumuna geçirilemedi.", 409);

        var now = timeProvider.GetUtcNow();
        claim.Status = ReturnClaimStatus.ActionRequired;
        claim.RawStatus = "RECEIVED_BY_SELLER";
        claim.UpdatedAt = now;
        claim.BumpVersion();
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = "RETURN_RECEIVED_BY_SELLER",
            TargetType = "ReturnClaim",
            TargetId = claimId.ToString("D"),
            Reason = "Kargo fiziksel olarak teslim alındı; iade inceleme aksiyonları açıldı.",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return await ReturnAsync(tenantId, claimId, cancellationToken);
    }

    public async Task<ServiceResult<ReturnDetailView>> ProcessReturnActionInstantAsync(Guid tenantId, Guid userId, Guid claimId,
        long expectedVersion, ReturnDecisionCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var normalizedKey = idempotencyKey.Trim();
        if (await PriorInstantDecisionAnswerAsync(tenantId, claimId, command, normalizedKey, cancellationToken) is { } priorAnswer) return priorAnswer;
        var checkedDecision = await CheckInstantDecisionAsync(tenantId, claimId, expectedVersion, command, correlationId, cancellationToken);
        if (checkedDecision.Stops) return checkedDecision.Answer;
        var facts = checkedDecision.Value;
        var (_, _, isHepsiburada, _, _, action, _, _, _, returnLineIds, _, finalizedWith) = facts;
        var plannedStock = await PlanInstantDecisionStockAsync(tenantId, claimId, command, action, returnLineIds, cancellationToken);
        if (plannedStock.Stops) return plannedStock.Answer;
        var (stockTargets, stockPlan) = plannedStock.Value;

        var now = timeProvider.GetUtcNow();
        var decision = new ReturnDecision
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ClaimId = claimId,
            Action = action,
            ReasonCode = isHepsiburada && action == "APPROVE" ? finalizedWith : string.IsNullOrWhiteSpace(command.ReasonCode) ? null : command.ReasonCode.Trim(),
            Explanation = string.IsNullOrWhiteSpace(command.Explanation) ? null : command.Explanation.Trim(),
            IdempotencyKey = normalizedKey,
            Status = "PENDING",
            ActorUserId = userId,
            CreatedAt = now,
            ReturnLineIds = returnLineIds
        };
        // The stock choice is kept with the decision before anything is sent, so an approval whose answer is unclear
        // keeps it until a later read of the claim settles it (ReturnPendingStock).
        if (stockTargets.Count > 0)
        {
            decision.StockLinesJson = ReturnPendingStock.Serialize(stockTargets.Select(target => new ReturnPendingStockLine(target.Line.Id, stockPlan[target.Line.Id])).ToList());
            decision.StockStatus = ReturnPendingStockPolicy.Pending;
        }
        db.ReturnDecisions.Add(decision);

        var evidence = await ReadInstantDecisionEvidenceAsync(tenantId, claimId, command, decision, now, cancellationToken);
        if (evidence.Stops) return evidence.Answer;
        var sent = await SendInstantDecisionAsync(tenantId, claimId, normalizedKey, correlationId, command, facts, decision, evidence.Value, now, cancellationToken);
        if (sent.Stops) return sent.Answer;
        var (effect, result, lineIds) = sent.Value;
        if (await SettleInstantDecisionAsync(tenantId, claimId, correlationId, facts, decision, result, effect, stockTargets, cancellationToken) is { } unsettledAnswer) return unsettledAnswer;
        return await ReadBackInstantDecisionAsync(tenantId, claimId, normalizedKey, correlationId, facts, decision, lineIds, cancellationToken);
    }

    // Where a stage of an instant decision leaves it (StageOutcome). Stop(answer) ends the decision with that answer: a refusal,
    // but also an OK one on purpose (the earlier decision read back when the same Idempotency-Key was reserved first, or the
    // "verifying" answer of an unclear send). Continue(value) goes on with the stage's value. Both are named, so a stage never
    // stops or goes on by an implicit conversion of whatever it returns.
    private static StageStop<ServiceResult<ReturnDetailView>> Stop(ServiceResult<ReturnDetailView> answer) => StageOutcome.Stop(answer);
    private static StageContinue<T> Continue<T>(T value) => StageOutcome.Continue(value);

    private sealed record ReturnLineState(Guid Id, string? RawStatus);

    // What the checks of an instant decision settled: the claim, its marketplace, the action and the lines it covers.
    private sealed record InstantReturnFacts(ReturnClaim Claim, string PlatformCode, bool IsHepsiburada, bool IsN11, string EffectType, string Action, bool PreApprovalConfirm,
        List<ReturnLineState> ClaimLines, List<Guid> ActionableLineIds, Guid[] ReturnLineIds, bool PartialLineDecision, string? FinalizedWith);

    // The same Idempotency-Key again: the earlier decision answers, when it is this very decision. Null when the key is new.
    private async Task<ServiceResult<ReturnDetailView>?> PriorInstantDecisionAnswerAsync(Guid tenantId, Guid claimId, ReturnDecisionCommand command, string normalizedKey, CancellationToken cancellationToken)
    {
        var prior = await db.ReturnDecisions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == normalizedKey, cancellationToken);
        if (prior is not null)
        {
            if (!await SameDecisionAsync(prior, claimId, command, cancellationToken)) return KeyConflict<ReturnDetailView>(prior.ClaimId == claimId ? "iade kararı" : "iade");
            if (prior.Status is "SUCCEEDED" or "SUBMITTED") return await ReturnAsync(tenantId, claimId, cancellationToken);
            if (prior.Status is "PENDING" or "MANUAL_REVIEW") return ServiceResult<ReturnDetailView>.Fail("RETURN_DECISION_IN_PROGRESS", "Bu iade kararının sonucu henüz kesinleşmedi.", 409);
            return ServiceResult<ReturnDetailView>.Fail(prior.ErrorCode ?? "RETURN_ACTION_FAILED", "Bu Idempotency-Key ile başlatılan iade kararı başarısız oldu; yeni bir anahtar ile tekrar deneyin.", 409);
        }
        return null;
    }

    private static readonly string[] InstantReturnEffectTypes = ["HEPSIBURADA_INSTANT_RETURN_ACTION", "TRENDYOL_INSTANT_RETURN_ACTION"];

    // Whether the decision a key holds is the one asked for. Its effect keeps the request itself, so a line the marketplace had
    // already closed (left out of the decision's own lines) is told from a line that was never asked for. Without it (a refused
    // send, an effect the retention removed, a decision from before the request was kept) the decision's own fields are compared, and a
    // request that names any other lines than the decided ones is refused.
    private async Task<bool> SameDecisionAsync(ReturnDecision held, Guid claimId, ReturnDecisionCommand command, CancellationToken cancellationToken)
    {
        if (held.ClaimId != claimId) return false;
        var asked = await db.ExternalEffectRecords.AsNoTracking().Where(x => x.TenantId == held.TenantId && InstantReturnEffectTypes.Contains(x.EffectType) && x.IdempotencyKey == held.IdempotencyKey)
            .Select(x => x.ExpectedValue).FirstOrDefaultAsync(cancellationToken);
        return asked is null ? SameDecidedFields(held, command) : asked == RequestKeyMatches.ReturnDecisionOf(command);
    }

    private static bool SameDecidedFields(ReturnDecision held, ReturnDecisionCommand command)
    {
        static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var stock = RequestedStock(command, held.ReturnLineIds ?? []);
        return held.Action == command.Action.Trim().ToUpperInvariant() && held.ReasonCode == (Text(command.FinalizedWith) ?? Text(command.ReasonCode))
            && held.Explanation == Text(command.Explanation)
            && (command.ReturnLineIds is null || held.ReturnLineIds is null || held.ReturnLineIds.ToHashSet().SetEquals(command.ReturnLineIds))
            && ReturnPendingStock.Read(held.StockLinesJson).ToDictionary(line => line.ReturnLineId, line => line.Quantity) is var kept
            && kept.Count == stock.Count && kept.All(line => stock.TryGetValue(line.Key, out var quantity) && quantity == line.Value);
    }

    // Stock is chosen per product (null: the whole line); the older all-or-nothing flag still means every approved line.
    private static Dictionary<Guid, decimal?> RequestedStock(ReturnDecisionCommand command, Guid[] returnLineIds)
    {
        var plan = new Dictionary<Guid, decimal?>();
        foreach (var requested in command.StockLines ?? []) plan[requested.ReturnLineId] = requested.Quantity;
        foreach (var wholeLineId in command.StockLineIds ?? (command.AddToStock ? returnLineIds : [])) plan.TryAdd(wholeLineId, null);
        return plan;
    }

    // The claim, the command, the lines it covers and the write gates, in the order the panel answers them.
    private async Task<StageOutcome<ServiceResult<ReturnDetailView>, InstantReturnFacts>> CheckInstantDecisionAsync(Guid tenantId, Guid claimId, long expectedVersion, ReturnDecisionCommand command,
        string correlationId, CancellationToken cancellationToken)
    {
        var claim = await db.ReturnClaims.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == claimId
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")), cancellationToken);
        if (claim is null) return Stop(NotFound<ReturnDetailView>());
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == claim.ConnectionId).Select(x => x.PlatformCode).SingleAsync(cancellationToken);
        var isHepsiburada = string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase);
        var effectType = isHepsiburada ? "HEPSIBURADA_INSTANT_RETURN_ACTION" : "TRENDYOL_INSTANT_RETURN_ACTION";
        if (claim.Version != expectedVersion) return Stop(Precondition<ReturnDetailView>(claim.Version));
        var action = command.Action.Trim().ToUpperInvariant();
        var preApprovalConfirm = action == "PREAPPROVAL_CONFIRM";
        var awaitingPreApproval = isHepsiburada && HepsiburadaReturnActionPolicy.IsAwaitingPreApproval(claim.RawStatus);
        if (action is not ("APPROVE" or "REJECT") && !preApprovalConfirm) return Stop(Invalid<ReturnDetailView>("action", "İade aksiyonu APPROVE, PREAPPROVAL_CONFIRM veya REJECT olmalıdır."));
        if (action == "APPROVE" && ReturnCustomerRequestPolicy.ApprovalBlocked(platformCode, claim.CustomerRequest))
            return Stop(ServiceResult<ReturnDetailView>.Fail(ReturnCustomerRequestPolicy.TrendyolExchangeApproveBlockedCode, ReturnCustomerRequestPolicy.TrendyolExchangeApproveBlockedMessage, 409));
        var isN11 = IsN11(platformCode);
        var wholeClaim = ReturnDecisionScope.IsWholeClaim(platformCode);
        if (action == "REJECT" && isN11 && N11ReturnDenyRule.Problem(command.ReasonCode, command.Explanation, command.ReturnShipment?.ShipmentCompanyId, command.ReturnShipment?.TrackingNumber) is { } denyProblem)
            return Stop(Invalid<ReturnDetailView>("returnShipment", denyProblem));
        if (action == "REJECT" && isN11 && command.EvidenceAssetIds is { Count: > 0 }) return Stop(Invalid<ReturnDetailView>("evidenceAssetIds", "N11 reddi kanıt dosyası almaz."));
        if (command.ReturnShipment is not null && !(action == "REJECT" && isN11)) return Stop(Invalid<ReturnDetailView>("returnShipment", "Geri gönderim bilgisi yalnız N11 iadesi reddedilirken gönderilir."));
        if (preApprovalConfirm && !awaitingPreApproval)
            return Stop(ServiceResult<ReturnDetailView>.Fail("HEPSIBURADA_PREAPPROVAL_ACTION_NOT_ALLOWED", "İnceleme için geri gönderim yalnız Hepsiburada AwaitingPreApproval durumunda kullanılabilir.", 409));
        if (claim.Status != ReturnClaimStatus.ActionRequired
            && !(awaitingPreApproval && claim.Status == ReturnClaimStatus.Requested)) return Stop(ServiceResult<ReturnDetailView>
            .Fail("RETURN_ACTION_NOT_ALLOWED", "İade aksiyonu yalnız sağlayıcının aksiyon beklediği durumda kullanılabilir.", 409));

        var claimLines = await db.ReturnLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClaimId == claimId).Select(x => new ReturnLineState(x.Id, x.RawStatus)).ToListAsync(cancellationToken);
        var claimLineIds = claimLines.Select(x => x.Id).ToList();
        if (claimLineIds.Count == 0) return Stop(Invalid<ReturnDetailView>("returnLineIds", "İade işleminde en az bir ürün satırı bulunmalıdır."));
        // Lines the marketplace already settled (for example one accepted on Trendyol) are not sent again.
        var actionableLineIds = isHepsiburada ? claimLineIds : claimLines.Where(x => ReturnLineStatusPolicy.IsActionable(x.RawStatus)).Select(x => x.Id).ToList();
        if (actionableLineIds.Count == 0) return Stop(ServiceResult<ReturnDetailView>.Fail("RETURN_ACTION_NOT_ALLOWED", "Bu iadenin işlem bekleyen ürün satırı kalmadı.", 409));
        // Only an open decision on the same lines holds this one back; the claim's other lines take their own decision.
        var openDecisionLines = await OpenReturnDecisions(tenantId, claimId, isHepsiburada).Select(x => x.ReturnLineIds).ToListAsync(cancellationToken);
        // Without a selection the decision takes the waiting lines that no open decision covers yet.
        var freeLineIds = isHepsiburada ? actionableLineIds : actionableLineIds.Where(lineId => !openDecisionLines.Any(lineIds => ReturnDecisionLinePolicy.Overlaps(lineIds, [lineId]))).ToList();
        var returnLineIds = command.ReturnLineIds?.Distinct().ToArray() ?? (freeLineIds.Count > 0 ? freeLineIds : actionableLineIds).ToArray();
        if (returnLineIds.Length == 0 || returnLineIds.Except(claimLineIds).Any()) return Stop(Invalid<ReturnDetailView>("returnLineIds", "İşlem yapılacak ürün satırları bu iadeye ait olmalıdır."));
        returnLineIds = returnLineIds.Intersect(actionableLineIds).ToArray();
        if (returnLineIds.Length == 0) return Stop(ServiceResult<ReturnDetailView>.Fail("RETURN_ACTION_NOT_ALLOWED", "Seçilen ürün satırları pazaryerinde zaten sonuçlanmış.", 409));
        // Hepsiburada and Shopify decide the whole claim (ReturnDecisionScope): a choice of some lines would be sent as
        // the whole claim's decision, so it is refused instead of being recorded as a partial one.
        if (wholeClaim && returnLineIds.Length != actionableLineIds.Count) return Stop(Invalid<ReturnDetailView>("returnLineIds",
            $"{(isHepsiburada ? "Hepsiburada" : "Shopify")} talep kabul/red işlemi talebin tüm ürün satırlarına uygulanır; kısmi satır seçimi desteklenmez."));
        var partialLineDecision = returnLineIds.Length < actionableLineIds.Count;
        var finalizedWith = command.FinalizedWith?.Trim();
        if (isHepsiburada && action == "APPROVE" && finalizedWith is not ("Refund" or "Change")) return Stop(Invalid<ReturnDetailView>("finalizedWith", "Hepsiburada talep kabulünde iade veya ürün değişimi seçilmelidir."));
        if (isHepsiburada && action == "APPROVE" && ReturnCustomerRequestPolicy.ExchangeApprovalRefused(claim.CustomerRequest, finalizedWith))
            return Stop(ServiceResult<ReturnDetailView>.Fail(ReturnCustomerRequestPolicy.ExchangeNotRequestedCode, ReturnCustomerRequestPolicy.ExchangeNotRequestedMessage, 409));
        if ((!isHepsiburada || action != "APPROVE") && !string.IsNullOrWhiteSpace(finalizedWith)) return Stop(Invalid<ReturnDetailView>("finalizedWith", "Kabul türü yalnız Hepsiburada talebini kabul ederken gönderilebilir."));
        if (isHepsiburada && action == "APPROVE"
            && string.Equals(claim.ReasonCode, "MissingInvoice", StringComparison.OrdinalIgnoreCase)) return Stop(ServiceResult<ReturnDetailView>
            .Fail("HEPSIBURADA_MISSING_INVOICE_MANUAL", "Eksik fatura taleplerinin kabul işlemi Hepsiburada panelinden yapılmalıdır.", 409));
        if (openDecisionLines.Any(lineIds => ReturnDecisionLinePolicy.Overlaps(lineIds, returnLineIds))) return Stop(ServiceResult<ReturnDetailView>
            .Fail("RETURN_DECISION_IN_PROGRESS", "Bu iade kararı pazaryerine gönderildi; sonuç kesinleşene kadar yeni bir karar gönderilemez.", 409));
        if (action == "REJECT"
            && (string.IsNullOrWhiteSpace(command.ReasonCode) || string.IsNullOrWhiteSpace(command.Explanation)
                || command.Explanation.Trim().Length > 500)) return Stop(Invalid<ReturnDetailView>("explanation",
            "REJECT için reasonCode ve en fazla 500 karakter açıklama gerekir."));
        if (action == "REJECT" && !isHepsiburada && !isN11 && (command.EvidenceAssetIds is null || command.EvidenceAssetIds.Count == 0)
            && RejectEvidenceRequired(command.ReasonCode, await CachedIssueReasonsAsync(tenantId, claim.ConnectionId, correlationId, cancellationToken), platformCode))
            return Stop(Invalid<ReturnDetailView>("evidenceAssetIds", "Seçilen ret nedeni için en az bir kanıt dosyası gerekir."));
        if (preApprovalConfirm
            && (!string.IsNullOrWhiteSpace(command.FinalizedWith) || !string.IsNullOrWhiteSpace(command.ReasonCode)
                || !string.IsNullOrWhiteSpace(command.Explanation)
                || command.EvidenceAssetIds is { Count: > 0 })) return Stop(Invalid<ReturnDetailView>("action",
            "Hepsiburada ön onay incelemesi ek kabul, ret veya kanıt alanı almaz."));

        var stage = await IsStageConnection(tenantId, claim.ConnectionId, cancellationToken);
        if (!stage && !await IsProductionConnection(tenantId, claim.ConnectionId, cancellationToken))
            return Stop(ServiceResult<ReturnDetailView>.Fail("ENVIRONMENT_INVALID", "İade işlemi yalnız test ya da canlı mağaza bağlantısında yapılabilir.", 422));
        if (!await WritesEnabled(tenantId, claim.ConnectionId, cancellationToken)) return Stop(ServiceResult<ReturnDetailView>.Fail("EXTERNAL_WRITES_DISABLED", "Global veya connection dış yazma anahtarı kapalı.", 422));
        if (isHepsiburada && !stage
            && !await Supported(tenantId, claim.ConnectionId, MarketplaceCapabilities.ReturnWrite,
                cancellationToken)) return Stop(ServiceResult<ReturnDetailView>
            .Fail("CAPABILITY_EVIDENCE_REQUIRED", "Hepsiburada iade talebine yanıt bu mağaza için henüz doğrulanmadı; yanıt gönderilmedi.", 422));
        if (!await ExternalWritePolicyEnabledAsync(tenantId, claim.ConnectionId, MarketplaceExternalWritePolicies.Return,
            cancellationToken)) return Stop(ServiceResult<ReturnDetailView>
            .Fail("EXTERNAL_WRITE_POLICY_DISABLED", "İade dış yazma akışı kapalı.", 422));
        return Continue(new InstantReturnFacts(claim, platformCode, isHepsiburada, isN11, effectType, action, preApprovalConfirm, claimLines, actionableLineIds, returnLineIds, partialLineDecision, finalizedWith));
    }

    // "Stoğa ekle": every approved line must already map to a local variant with a MAIN inventory item,
    // otherwise nothing is sent to the marketplace and nothing is half-done.
    private async Task<StageOutcome<ServiceResult<ReturnDetailView>, (List<(ReturnLine Line, InventoryItem Item)> Targets, Dictionary<Guid, decimal?> Plan)>> PlanInstantDecisionStockAsync(Guid tenantId, Guid claimId,
        ReturnDecisionCommand command, string action, Guid[] returnLineIds, CancellationToken cancellationToken)
    {
        var stockTargets = new List<(ReturnLine Line, InventoryItem Item)>();
        if ((command.StockLines ?? []).Any(requested => requested.Quantity <= 0)) return Stop(Invalid<ReturnDetailView>("stockLines", "Stoğa eklenecek adet sıfırdan büyük olmalıdır."));
        var stockPlan = RequestedStock(command, returnLineIds);
        var stockLineIds = stockPlan.Keys.ToArray();
        if (stockLineIds.Length > 0)
        {
            if (action != "APPROVE") return Stop(Invalid<ReturnDetailView>("addToStock", "Stoğa ekleme yalnız iade kabulünde seçilebilir."));
            if (stockLineIds.Except(returnLineIds).Any()) return Stop(Invalid<ReturnDetailView>("stockLineIds", "Stoğa eklenecek ürünler onaylanan ürünler arasında olmalıdır."));
            var approvedLines = await db.ReturnLines.Where(x => x.TenantId == tenantId && x.ClaimId == claimId && stockLineIds.Contains(x.Id)).ToListAsync(cancellationToken);
            foreach (var approvedLine in approvedLines)
            {
                var variantId = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == approvedLine.OrderLineId).Select(x => x.VariantId).SingleOrDefaultAsync(cancellationToken);
                // Only checked here, not tracked: the restock after the marketplace call reads the stock row afresh, so a sale
                // meanwhile is not a stale version (SIPARIS-STOK-5).
                var inventoryItem = variantId is null ? null : await db.InventoryItems.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.VariantId == variantId && x.LocationCode == "MAIN", cancellationToken);
                if (inventoryItem is null) return Stop(ServiceResult<ReturnDetailView>.Fail("INVENTORY_MAPPING_REQUIRED", "Seçilen ürünlerden biri yerel varyant ve stok kaydıyla eşleşmiyor; stoğa eklenemez.", 422));
                if (stockPlan[approvedLine.Id] is { } wantedUnits && wantedUnits > approvedLine.Quantity) return Stop(Invalid<ReturnDetailView>("stockLines", "Stoğa eklenecek adet iade satırı adedini aşamaz."));
                // Whole pieces only, as the detail's own stock decision asks; a line's whole quantity is taken as it is.
                if (stockPlan[approvedLine.Id] is { } pieces && pieces != decimal.Truncate(pieces) && pieces != approvedLine.Quantity)
                    return Stop(Invalid<ReturnDetailView>("stockLines", "Stoğa eklenecek adet tam sayı olmalıdır."));
                stockTargets.Add((approvedLine, inventoryItem));
            }
        }
        return Continue((stockTargets, stockPlan));
    }

    // The evidence files of a rejection, checked and read, each recorded with the decision.
    private async Task<StageOutcome<ServiceResult<ReturnDetailView>, List<ReturnEvidenceFile>>> ReadInstantDecisionEvidenceAsync(Guid tenantId, Guid claimId, ReturnDecisionCommand command, ReturnDecision decision,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var evidenceFiles = new List<ReturnEvidenceFile>(); long totalBytes = 0;
        if (command.EvidenceAssetIds is not null) foreach (var assetId in command.EvidenceAssetIds.Distinct())
        {
            var asset = await db.FileAssets.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == assetId && x.ArchivedAt == null && x.Status == "ACTIVE", cancellationToken);
            if (asset is null) return Stop(ServiceResult<ReturnDetailView>.Fail("EVIDENCE_NOT_FOUND", "İade kanıt dosyası bulunamadı; dosyayı yeniden yükleyin.", 422));
            if (asset.Classification != "RETURN_EVIDENCE" || asset.SizeBytes is <= 0 or > 10 * 1024 * 1024
                || totalBytes + asset.SizeBytes > 25 * 1024 * 1024
                || asset.MimeType is not ("application/pdf" or "image/jpeg" or "image/png")) return Stop(ServiceResult<ReturnDetailView>
                .Fail("EVIDENCE_INVALID", "İade kanıtları PDF/JPEG/PNG olmalı, dosya başına 10 MiB ve toplamda 25 MiB sınırını aşmamalıdır.", 422));
            await using var source = await files.OpenReadAsync(tenantId, asset.RelativePath, cancellationToken);
            await using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, cancellationToken);
            if (buffer.Length != asset.SizeBytes) return Stop(ServiceResult<ReturnDetailView>.Fail("RETURN_EVIDENCE_SIZE_MISMATCH", "İade kanıt dosyasının kayıtlı boyutu ile okunan içerik eşleşmedi.", 422));
            var bytes = buffer.ToArray();
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), asset.Sha256,
                StringComparison.OrdinalIgnoreCase)) return Stop(ServiceResult<ReturnDetailView>
                .Fail("RETURN_EVIDENCE_CHECKSUM_MISMATCH", "İade kanıt dosyasının checksum doğrulaması başarısız oldu.", 422));
            db.ReturnEvidence.Add(new ReturnEvidence
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ClaimId = claimId,
                DecisionId = decision.Id,
                FileAssetId = asset.Id,
                EvidenceKind = asset.Classification,
                Checksum = asset.Sha256,
                CreatedAt = now
            });
            evidenceFiles.Add(new(asset.OriginalNameSafe ?? $"evidence-{asset.Id:N}", asset.MimeType, bytes));
            totalBytes += bytes.LongLength;
        }
        return Continue(evidenceFiles);
    }

    // The reserved decision sent through the effect guard; an accepted write is recorded on its own before anything else.
    private async Task<StageOutcome<ServiceResult<ReturnDetailView>, (ExternalEffectRecord Effect, AdapterResult<ReturnActionResult> Result, List<string> LineIds)>> SendInstantDecisionAsync(Guid tenantId, Guid claimId,
        string normalizedKey, string correlationId, ReturnDecisionCommand command, InstantReturnFacts facts, ReturnDecision decision, List<ReturnEvidenceFile> evidenceFiles,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (claim, _, isHepsiburada, isN11, effectType, action, _, _, _, returnLineIds, _, finalizedWith) = facts;
        // ISLEYICI-10/6: the marketplace line ids are read before the record is saved (with the reservation), so nothing
        // but the request runs between that save and the send; the guard sends and sorts the answer.
        var lineIds = await db.ReturnLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClaimId == claimId && returnLineIds.Contains(x.Id)).OrderBy(x => x.Id).Select(x => x.ExternalLineId).ToListAsync(cancellationToken);
        using var write = await TenantGate.BeginWriteAsync(db, tenantId, cancellationToken);
        var effects = new ExternalEffectGuard(db, timeProvider);
        var effect = effects.New(tenantId, effectType, normalizedKey, claim.ConnectionId, claim.Id, $"RETURN_{action}", RequestKeyMatches.ReturnDecisionOf(command), now);
        db.ExternalEffectRecords.Add(effect);
        if (await ReserveReturnDecisionAsync(tenantId, claimId, command, decision, isHepsiburada, cancellationToken) is { } reservationError) return Stop(reservationError);

        var context = new AdapterContext(tenantId, claim.ConnectionId, correlationId, normalizedKey, now.AddSeconds(30));
        ExternalEffectSend<ReturnActionResult> sent;
        try
        {
            // The reservation saved the record with the decision: it is sent as stored.
            sent = await effects.SendAsync(effect,
                () =>
                    returns.ExecuteAsync(context,
                        new(claim.ExternalClaimId, lineIds, action, action == "APPROVE" && isHepsiburada ? null : decision.ReasonCode,
                            decision.Explanation, evidenceFiles, isHepsiburada ? finalizedWith : null,
                action == "REJECT" && isN11 ? command.ReturnShipment : null), cancellationToken), cancellationToken, saveBeforeSend: false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The call may or may not have reached the marketplace: the reserved decision is not left PENDING but
            // waits for the effect check, like an unclear answer, and the claim stays held until it settles.
            decision.Status = "MANUAL_REVIEW";
            decision.ErrorCode = "EXTERNAL_EFFECT_VERIFYING";
            decision.CompletedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(CancellationToken.None);
            return Stop(await VerifyLaterAsync<ReturnDetailView>(effect, CancellationToken.None));
        }
        if (!sent.Accepted)
        {
            var error = sent.Error;
            decision.ErrorCode = error.Code;
            decision.ExternalOperationId ??= error.RemoteRequestId;
            decision.CompletedAt = timeProvider.GetUtcNow();
            if (sent.Outcome == ExternalEffectSendOutcome.Uncertain)
            {
                // The outcome is settled by the effect check or the next claim
                // read; the code marks it as waiting for that, not as a conflict.
                decision.Status = "MANUAL_REVIEW";
                decision.ErrorCode = "EXTERNAL_EFFECT_VERIFYING";
                await db.SaveChangesAsync(cancellationToken);
                return Stop(await VerifyLaterAsync<ReturnDetailView>(effect, cancellationToken));
            }
            // Not applied (a refusal, a quota answer or the panel's own circuit): the record goes; the instant decision fails.
            effects.Release(effect);
            decision.Status = "FAILED";
            ReturnPendingStock.Drop(decision, decision.CompletedAt.Value);
            await db.SaveChangesAsync(cancellationToken);
            return Stop(ServiceResult<ReturnDetailView>.Fail(error.Code, error.InlineMessage(), error.HttpStatus is >= 400 and <= 599 ? error.HttpStatus.Value : 502));
        }

        var result = sent.Result;
        decision.Status = "SUBMITTED";
        decision.ExternalOperationId = result.Value?.ExternalOperationId;
        decision.ErrorCode = null;
        // The accepted write is recorded first, on its own: a conflict in the claim or stock save below must not turn a
        // decision the marketplace already took into a server error (SIPARIS-STOK-5).
        await db.SaveChangesAsync(cancellationToken);
        return Continue((effect, result, lineIds));
    }

    // The claim and the restock written on fresh values after an accepted write. Null when settled; otherwise the claim,
    // told that the next read adds the stock.
    private async Task<ServiceResult<ReturnDetailView>?> SettleInstantDecisionAsync(Guid tenantId, Guid claimId, string correlationId, InstantReturnFacts facts, ReturnDecision decision,
        AdapterResult<ReturnActionResult> result, ExternalEffectRecord effect, List<(ReturnLine Line, InventoryItem Item)> stockTargets, CancellationToken cancellationToken)
    {
        var (claim, _, isHepsiburada, _, _, action, _, claimLines, actionableLineIds, returnLineIds, partialLineDecision, _) = facts;
        var completedAt = effect.CompletedAt!.Value;
        // The claim and the restock are written on fresh values; a sale or a claim read that changes the same rows in
        // between runs the attempt again. When it keeps colliding, the decision stays SUBMITTED with its pending stock
        // choice, which the next read of the claim settles (ReturnPendingStock.SettleClaimAsync).
        var settled = await SerializableWriteRetry.RunAsync(db, async token =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            await db.Entry(claim).ReloadAsync(token);
            await db.Entry(decision).ReloadAsync(token);
            // The claim's lines decided before this one count: rejecting the last waiting lines of a claim whose other lines
            // were approved leaves it approved in part ("Kısmen Onaylandı"), so those lines still reach the invoice.
            claim.Status = ReturnClaimDecisionPolicy.StatusAfterLineDecision(claim.Status, action, returnLineIds.Length, actionableLineIds.Count,
                claimLines.Where(line => !returnLineIds.Contains(line.Id)).Select(line => line.RawStatus).ToList());
            if (!isHepsiburada && action is "APPROVE" or "REJECT")
            {
                var settledStatus = action == "APPROVE" ? "Accepted" : "Rejected";
                foreach (var settledLine in await db.ReturnLines.Where(x => x.TenantId == tenantId && x.ClaimId == claimId && returnLineIds.Contains(x.Id)).ToListAsync(token)) settledLine.RawStatus = settledStatus;
            }
            claim.RawStatus = partialLineDecision ? "PARTIAL_LINE_DECISION_PENDING" : result.Value?.Status ?? (action switch
            {
                "APPROVE" => "ACCEPTED",
                "REJECT" => "REJECTED",
                _ => "PREAPPROVAL_CONFIRM_SUBMITTED"
            });
            // The marketplace accepted the approval: the chosen lines go back to stock now, once.
            claim.UpdatedAt = completedAt;
            claim.BumpVersion();
            await ReturnPendingStock.SettleAsync(db, decision, force: action == "APPROVE", correlationId, completedAt, token);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return true;
        }, () => false, cancellationToken);
        if (!settled)
        {
            db.ChangeTracker.Clear();
            var answer = await ReturnAsync(tenantId, claimId, cancellationToken);
            // SIPARIS-STOK-5: an approval with a stock choice whose stock could not be written now: the panel says the next
            // read of the claim adds it (ReturnPendingStock.SettleClaimAsync).
            return action == "APPROVE" && stockTargets.Count > 0 && answer.Value is { } view
                ? ServiceResult<ReturnDetailView>.Ok(view with { StockPendingNextSync = true })
                : answer;
        }
        return null;
    }

    // The read-back after the write: refines the claim and the decision, or keeps a claim the marketplace cancelled.
    private async Task<ServiceResult<ReturnDetailView>> ReadBackInstantDecisionAsync(Guid tenantId, Guid claimId, string normalizedKey, string correlationId, InstantReturnFacts facts,
        ReturnDecision decision, List<string> lineIds, CancellationToken cancellationToken)
    {
        var (claim, _, _, _, _, action, preApprovalConfirm, _, _, _, partialLineDecision, _) = facts;
        // The action itself is already complete. Read-back is best-effort and
        // only refines the local status; it must not put the user action in a
        // background queue or hide the provider response from the panel.
        var readback = await returns.GetAsync(new AdapterContext(tenantId, claim.ConnectionId, correlationId, $"{normalizedKey}:readback", timeProvider.GetUtcNow().AddSeconds(30)), claim.ExternalClaimId, cancellationToken);
        if (readback.IsSuccess && readback.Value is not null)
        {
            var remoteStatus = MarketplaceReturnStatus.Canonicalize(readback.Value.RawStatus, readback.Value.CargoTrackingLink);
            if (!ReturnClaimStoragePolicy.ShouldPersist(remoteStatus))
            {
                // The decision just made is history: the claim is kept as
                // cancelled with it instead of being deleted.
                if (await CancelledReturnClaimCleanup.RemoveOrRetainAsync(db, tenantId, claimId, readback.Value.RawStatus, readback.Value.LastModifiedAt, timeProvider.GetUtcNow(), cancellationToken))
                {
                    decision.Status = "MANUAL_REVIEW";
                    decision.ErrorCode = "RETURN_ACTION_READBACK_CONFLICT";
                    decision.CompletedAt = timeProvider.GetUtcNow();
                    await db.SaveChangesAsync(cancellationToken);
                    return ServiceResult<ReturnDetailView>.Fail("RETURN_CLAIM_CANCELLED", "Pazaryerindeki iade talebi iptal edilmiş; iade, verilen kararla birlikte iptal olarak saklandı.", 409);
                }
                db.ChangeTracker.Clear();
                return ServiceResult<ReturnDetailView>.Fail("RETURN_CLAIM_CANCELLED", "Pazaryerindeki iade talebi iptal edilmiş; iptal kaydı saklanmadı.", 409);
            }
            // The lines decide a claim decided both ways (approved in part), as on the scheduled read (UpsertReturn).
            var remoteClaimStatus = ReturnLineStatusPolicy.Resolve(remoteStatus, readback.Value.Lines.Select(remoteLine => remoteLine.RawStatus).ToList());
            if (!partialLineDecision && ReturnClaimStateMachine.CanTransition(claim.Status, remoteClaimStatus)) claim.Status = remoteClaimStatus;
            claim.RawStatus = partialLineDecision ? "PARTIAL_LINE_DECISION_PENDING" : readback.Value.RawStatus;
            claim.CargoProviderName = readback.Value.CargoProviderName ?? claim.CargoProviderName;
            claim.CargoTrackingNumber = readback.Value.CargoTrackingNumber ?? claim.CargoTrackingNumber;
            claim.ReasonCode = readback.Value.ReasonCode;
            claim.ReasonText = readback.Value.ReasonText;
            claim.ActionDueAt = readback.Value.ActionDueAt;
            claim.LastRemoteModifiedAt = readback.Value.LastModifiedAt ?? claim.LastRemoteModifiedAt;
            claim.UpdatedAt = timeProvider.GetUtcNow();
            claim.BumpVersion();
            // The decision is judged by its own lines: Trendyol's claim status is the first item's, which may be a line
            // this decision did not cover and that still waits for its own decision.
            var decisionStatus = ReturnDecisionLinePolicy.Outcome(remoteStatus,
                lineIds.Select(lineId => readback.Value.Lines.FirstOrDefault(remoteLine => remoteLine.ExternalLineId == lineId)?.RawStatus).ToList());
            var confirmed = action == "APPROVE" && decisionStatus is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed
                || action == "REJECT" && decisionStatus is ReturnClaimStatus.Rejected or ReturnClaimStatus.Disputed
                || preApprovalConfirm && (decisionStatus is ReturnClaimStatus.AwaitingShipment or ReturnClaimStatus.InTransit
                    || decisionStatus == ReturnClaimStatus.ActionRequired && !HepsiburadaReturnActionPolicy.IsAwaitingPreApproval(readback.Value.RawStatus));
            var conflicting = action == "APPROVE" && decisionStatus is ReturnClaimStatus.Rejected or ReturnClaimStatus.Cancelled
                || action == "REJECT" && decisionStatus is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed
                || preApprovalConfirm && decisionStatus is ReturnClaimStatus.Approved or ReturnClaimStatus.Rejected or ReturnClaimStatus.Cancelled;
            if (confirmed) { decision.Status = "SUCCEEDED"; decision.CompletedAt = claim.UpdatedAt; }
            else if (conflicting) { decision.Status = "MANUAL_REVIEW"; decision.ErrorCode = "RETURN_ACTION_READBACK_CONFLICT"; decision.CompletedAt = claim.UpdatedAt; }
        }
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The read-back only refines a decision already recorded; a claim read that saved meanwhile keeps its own.
            db.ChangeTracker.Clear();
        }
        return await ReturnAsync(tenantId, claimId, cancellationToken);
    }

    // Reserves a return decision before the marketplace is called (RET-02). In one short transaction the claim's
    // version moves on only while it is still the one this request read (Version is the claim's concurrency token, so
    // the UPDATE is conditional and holds the row), the open decisions are read again under that lock, and the PENDING
    // decision commits with its effect record. Of two requests that read the same claim only one is reserved; the other
    // calls nothing and gets a conflict. Null when reserved.
    private async Task<ServiceResult<ReturnDetailView>?> ReserveReturnDecisionAsync(Guid tenantId, Guid claimId, ReturnDecisionCommand command, ReturnDecision decision, bool sentDecisionHoldsClaim, CancellationToken cancellationToken)
    {
        var claim = db.ReturnClaims.Local.Single(x => x.TenantId == tenantId && x.Id == claimId);
        var lineIds = decision.ReturnLineIds ?? [];
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                claim.BumpVersion();
                claim.UpdatedAt = decision.CreatedAt;
                await db.SaveChangesAsync(cancellationToken);
                var openLines = await OpenReturnDecisions(tenantId, claimId, sentDecisionHoldsClaim).Where(x => x.Id != decision.Id).Select(x => x.ReturnLineIds).ToListAsync(cancellationToken);
                if (!openLines.Any(open => ReturnDecisionLinePolicy.Overlaps(open, lineIds)))
                {
                    await transaction.CommitAsync(cancellationToken);
                    return null;
                }
            }
            catch (DbUpdateException)
            {
                // Another request moved the claim on first (or reserved the same Idempotency-Key): answered below.
            }
            await transaction.RollbackAsync(CancellationToken.None);
        }
        db.ChangeTracker.Clear();
        var prior = await db.ReturnDecisions.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == decision.IdempotencyKey, cancellationToken);
        if (prior is not null && !await SameDecisionAsync(prior, claimId, command, cancellationToken)) return KeyConflict<ReturnDetailView>(prior.ClaimId == claimId ? "iade kararı" : "iade");
        if (prior?.Status is "SUCCEEDED" or "SUBMITTED") return await ReturnAsync(tenantId, claimId, cancellationToken);
        var stillOpen = await OpenReturnDecisions(tenantId, claimId, sentDecisionHoldsClaim).Select(x => x.ReturnLineIds).ToListAsync(cancellationToken);
        if (prior is not null || stillOpen.Any(open => ReturnDecisionLinePolicy.Overlaps(open, lineIds)))
            return ServiceResult<ReturnDetailView>.Fail("RETURN_DECISION_IN_PROGRESS", "Bu iade için başka bir karar az önce pazaryerine gönderildi; sonuç kesinleşene kadar yeni bir karar gönderilemez.", 409);
        var currentVersion = await db.ReturnClaims.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == claimId).Select(x => x.Version).FirstOrDefaultAsync(cancellationToken);
        return ServiceResult<ReturnDetailView>.Fail("CONCURRENCY_CONFLICT", "İade siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 409);
    }

    internal static readonly IReadOnlyList<string> ReturnActions = ["APPROVE", "REJECT"];

    // Return decisions whose outcome is still open: waiting to be sent or verified, or sent while the request's effect
    // is not settled. A sent decision on line-level marketplaces is closed once the marketplace accepted it (the
    // decided lines are no longer actionable); Hepsiburada decides the whole claim and its sent decision holds the
    // claim until the claim read confirms it, as before.
    internal IQueryable<ReturnDecision> OpenReturnDecisions(Guid tenantId, Guid claimId, bool sentDecisionHoldsClaim) => OpenReturnDecisions(db, tenantId, claimId, sentDecisionHoldsClaim);

    // Also read by the return detail (ReturnQueryService).
    internal static IQueryable<ReturnDecision> OpenReturnDecisions(AppDbContext db, Guid tenantId, Guid claimId, bool sentDecisionHoldsClaim) => db.ReturnDecisions.AsNoTracking()
        .Where(x => x.TenantId == tenantId && x.ClaimId == claimId
            && (x.Status == "PENDING" || x.Status == "RETRY_SCHEDULED" || x.Status == "MANUAL_REVIEW"
                || x.Status == "SUBMITTED" && db.ExternalEffectRecords.Any(effect => effect.TenantId == x.TenantId && effect.IdempotencyKey == x.IdempotencyKey && (sentDecisionHoldsClaim || effect.CompletedAt == null))));

    // Scan row L47-2: the decision last sent for a line that still waits, when its outcome was closed as unresolved or it only
    // looked not applied two minutes after it went (the approval may still show, ReturnPendingStockPolicy.NotAppliedCode). It no
    // longer holds the claim (Onayla/Reddet are open), so the return itself says it: the marketplace may have taken it. A
    // decision that clearly failed was never taken and does not cover it; a later one for the same line does.
    internal static async Task<ReturnUnresolvedDecisionView?> UnresolvedDecisionAsync(AppDbContext db, ReturnClaim claim, IReadOnlyCollection<Guid> waitingLineIds, CancellationToken cancellationToken)
    {
        if (claim.Status is not (ReturnClaimStatus.ActionRequired or ReturnClaimStatus.Requested)) return null;
        var sent = await db.ReturnDecisions.AsNoTracking()
            .Where(x => x.TenantId == claim.TenantId && x.ClaimId == claim.Id
                && (x.Status != "FAILED" || x.ErrorCode == ReturnPendingStockPolicy.UnresolvedCode || x.ErrorCode == ReturnPendingStockPolicy.NotAppliedCode))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Select(x => new { x.Action, x.Status, x.ReturnLineIds, x.CreatedAt })
            .ToListAsync(cancellationToken);
        var unresolved = waitingLineIds.Select(lineId => sent.Find(x => ReturnDecisionLinePolicy.Overlaps(x.ReturnLineIds, [lineId]))).FirstOrDefault(x => x?.Status == "FAILED");
        return unresolved is null ? null : new(unresolved.Action, unresolved.CreatedAt);
    }
}
