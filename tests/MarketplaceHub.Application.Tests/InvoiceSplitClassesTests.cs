using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The classes InvoicingBillingService was split into (Dec 2026), each tested on its own, without PostgreSQL. The
// expectations are the behaviour the facade had and its own tests pin; nothing here is new behaviour.
public sealed class InvoiceDeliveryPoliciesTests
{
    [Theory]
    [InlineData(InvoiceStatus.ManualReview, "MARKETPLACE_INVOICE_PRECHECK_FAILED", null, true)]
    [InlineData(InvoiceStatus.ManualReview, "MARKETPLACE_INVOICE_PRECHECK_FAILED", "EXT-1", false)]
    [InlineData(InvoiceStatus.ManualReview, InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode, null, true)]
    [InlineData(InvoiceStatus.Rejected, "EFATURAM_FISCAL_PAYLOAD_INVALID", null, true)]
    [InlineData(InvoiceStatus.Rejected, InvoiceSubmissionOutcomePolicy.InsufficientCreditCode, null, true)]
    [InlineData(InvoiceStatus.Submitting, "EFATURAM_RATE_LIMITED", null, true)]
    [InlineData(InvoiceStatus.Submitting, "A_CODE_NO_RULE_NAMES", null, false)]
    [InlineData(InvoiceStatus.Submitting, null, null, false)]
    [InlineData(InvoiceStatus.Ready, null, null, false)]
    public void A_retry_before_the_provider_is_allowed_only_for_the_listed_refusals(InvoiceStatus status, string? code, string? reference, bool expected) =>
        Assert.Equal(expected, InvoiceDeliveryPolicies.CanRetryPreProviderFailure(status, code, reference));

    [Theory]
    [InlineData(InvoiceStatus.Submitting, "EFATURAM_GATEWAY_BLOCKED", null, true)]
    [InlineData(InvoiceStatus.Submitting, MarketplaceInvoiceCreationPolicy.DisabledErrorCode, null, true)]
    [InlineData(InvoiceStatus.Submitting, "EFATURAM_GATEWAY_BLOCKED", "EXT-1", false)]
    [InlineData(InvoiceStatus.UnknownResult, "EFATURAM_RATE_LIMITED", null, false)]
    [InlineData(InvoiceStatus.Submitting, "LEASE_EXPIRED", null, false)]
    public void Stopped_before_the_provider_means_submitting_with_a_proving_code_and_no_reference(InvoiceStatus status, string? code, string? reference, bool expected) =>
        Assert.Equal(expected, InvoiceDeliveryPolicies.IsStoppedBeforeProvider(status, code, reference));

    [Theory]
    [InlineData(InvoiceStatus.Submitted, "EXT-1", true)]
    [InlineData(InvoiceStatus.CancellationPending, "EXT-1", true)]
    [InlineData(InvoiceStatus.Submitted, null, false)]
    [InlineData(InvoiceStatus.Ready, "EXT-1", false)]
    public void Reconcile_needs_a_provider_reference(InvoiceStatus status, string? reference, bool expected) =>
        Assert.Equal(expected, InvoiceDeliveryPolicies.CanReconcileWithProvider(status, reference));

    [Fact]
    public void A_frozen_delivery_package_is_read_back_and_judged()
    {
        Assert.Null(InvoiceDeliveryPolicies.ReadFiscalDeliveryPackage(JsonDocument.Parse("{}").RootElement));
        var package = InvoiceDeliveryPolicies.ReadFiscalDeliveryPackage(JsonDocument.Parse(
            """{"FiscalDeliveryPackage":{"ExternalPackageId":"P-1","CargoProviderExternalId":null,"StatusOccurredAt":"2026-12-01T10:00:00+00:00"}}""").RootElement);
        Assert.NotNull(package);
        Assert.Equal("P-1", package.ExternalPackageId);
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T10:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture), package.StatusOccurredAt);
        Assert.False(InvoiceDeliveryPolicies.IsValidFiscalDeliveryPackage(package));
        Assert.False(InvoiceDeliveryPolicies.IsValidFiscalDeliveryPackage(null));
    }
}

public sealed class InvoiceBillingRulesTests
{
    [Fact]
    public void Hash_is_the_upper_case_sha256_of_the_utf8_text() =>
        Assert.Equal("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", InvoiceBillingRules.Hash("abc"));

    [Theory]
    [InlineData("trendyol:package:42", 42L)]
    [InlineData("event:9", 9L)]
    [InlineData("no-sequence", 0L)]
    [InlineData("ends-with:", 0L)]
    public void The_event_sequence_is_the_number_after_the_last_colon(string sourceEventId, long expected) =>
        Assert.Equal(expected, InvoiceBillingRules.EventSequence(sourceEventId));

    [Theory]
    [InlineData("UNKNOWN", true)]
    [InlineData("UNAPPROVED", true)]
    [InlineData("LINE_HALF_AWAY_FROM_ZERO", false)]
    public void Only_unknown_or_unapproved_rules_are_unapproved(string value, bool expected) =>
        Assert.Equal(expected, InvoiceBillingRules.Unapproved(value));

    [Theory]
    [InlineData("STARTED", null, true)]
    [InlineData("UNKNOWN", null, true)]
    [InlineData("FAILED", "EFATURAM_REQUEST_REJECTED", false)]
    [InlineData("FAILED", InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode, true)]
    [InlineData("FAILED", InvoiceSubmissionOutcomePolicy.InsufficientCreditCode, true)]
    public void An_attempt_may_have_issued_unless_it_failed_with_a_proving_code(string outcome, string? code, bool expected) =>
        Assert.Equal(expected, InvoiceBillingRules.MayHaveIssued.Compile()(new InvoiceSubmissionAttempt { RequestHash = "h", Outcome = outcome, ErrorCode = code }));

    [Fact]
    public void The_pre_provider_refusals_are_the_thirteen_listed_codes()
    {
        // The thirteenth (owner, 1 Jan 2027): a submission cancelled while it waited, which WithdrawnInvoiceSubmits proves never left.
        Assert.Contains(InvoiceSubmissionOutcomePolicy.WithdrawnCode, InvoiceBillingRules.PreProviderRefusalCodes);
        Assert.Equal(13, InvoiceBillingRules.PreProviderRefusalCodes.Count);
        Assert.Contains("EFATURAM_GATEWAY_BLOCKED", InvoiceBillingRules.PreProviderRefusalCodes);
        Assert.Contains(MarketplaceInvoiceCreationPolicy.DisabledErrorCode, InvoiceBillingRules.PreProviderRefusalCodes);
        Assert.DoesNotContain("EFATURAM_REQUEST_REJECTED", InvoiceBillingRules.PreProviderRefusalCodes);
    }
}

public sealed class InvoicingResultsTests
{
    [Fact]
    public void Each_result_carries_its_code_and_status()
    {
        Assert.Equal(("RESOURCE_NOT_FOUND", 404), Pair(InvoicingResults.NotFound<int>()));
        Assert.Equal(("CONCURRENCY_CONFLICT", 412), Pair(InvoicingResults.Precondition<int>(3)));
        Assert.Equal(("EXTERNAL_WRITE_NOT_ENABLED", 422), Pair(InvoicingResults.CapabilityUnknown<int>("INVOICE_SUBMIT")));
        Assert.Equal((InvoiceProblemNoticePolicy.BuyerRejectedRefusalCode, 409), Pair(InvoicingResults.BuyerRejected<int>()));
        Assert.Equal(("X_REFUSED", 422), Pair(InvoicingResults.Refuse<int>(new InvoiceIssueRefusal("X_REFUSED", "m"))));
        var invalid = InvoicingResults.Invalid<int>("packageId", "Paket yok.");
        Assert.Equal(("VALIDATION_FAILED", 422), Pair(invalid));
        Assert.Equal(["Paket yok."], invalid.Error!.FieldErrors!["packageId"]);
    }

    private static (string, int) Pair<T>(ServiceResult<T> result) => (result.Error!.Code, result.Error.Status);
}

public sealed class InvoiceWorkspaceLabelsTests
{
    [Theory]
    [InlineData(InvoiceStatus.UnknownResult, null, "FATURA_BELIRSIZ")]
    [InlineData(InvoiceStatus.Submitting, "EFATURAM_RATE_LIMITED", "FATURA_REDDEDILDI")]
    [InlineData(InvoiceStatus.Submitting, null, "FATURA_ISLENIYOR")]
    [InlineData(InvoiceStatus.AdjustmentRequired, null, "FATURA_DUZELTME_GEREKLI")]
    [InlineData(InvoiceStatus.Accepted, null, null)]
    public void The_shared_fiscal_label_of_each_state(InvoiceStatus status, string? code, string? expected) =>
        Assert.Equal(expected, InvoiceWorkspaceLabels.SharedFiscalLabel(status, code, null));

    [Theory]
    [InlineData("LOCAL-1", "TY-1", "TY-1", "LOCAL-1")]
    [InlineData(null, "TY-1", "TY-1", "TY-1")]
    [InlineData("LOCAL-1", " ", "LOCAL-1", "LOCAL-1")]
    [InlineData(null, null, null, null)]
    public void The_list_prefers_the_marketplace_number_and_the_detail_its_own(string? own, string? marketplace, string? listed, string? detailed)
    {
        Assert.Equal(listed, InvoiceWorkspaceLabels.ResolveInvoiceNumber(own, marketplace));
        Assert.Equal(detailed, InvoiceWorkspaceLabels.DetailInvoiceNumber(own, marketplace));
    }

    [Fact]
    public void The_issue_deadline_counts_from_the_first_delivered_package()
    {
        var first = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        Assert.Null(InvoiceWorkspaceLabels.InvoiceIssueDueAt([(ShipmentPackageStatus.Shipped, first)]));
        Assert.Equal(first.AddDays(DashboardMetricPolicy.InvoiceDueDays), InvoiceWorkspaceLabels.InvoiceIssueDueAt(
            [(ShipmentPackageStatus.Delivered, first.AddDays(2)), (ShipmentPackageStatus.Delivered, first), (ShipmentPackageStatus.Shipped, first.AddDays(-1))]));
    }
}

public sealed class InvoiceLineResolverTests
{
    private static readonly Guid PackageA = Guid.NewGuid();
    private static readonly Guid PackageB = Guid.NewGuid();

    private static OrderLine Line(decimal ordered, decimal cancelled = 0) => new()
    {
        Id = Guid.NewGuid(),
        ExternalLineId = "L",
        Sku = "S",
        TitleSnapshot = "T",
        RawStatus = "Created",
        OrderedQuantity = ordered,
        CancelledQuantity = cancelled
    };

    private static PackageLineAllocation Allocation(Guid packageId, OrderLine line, decimal quantity, string sourceEventId) => new()
    {
        PackageId = packageId,
        OrderLineId = line.Id,
        AllocatedQuantity = quantity,
        SourceEventId = sourceEventId
    };

    [Fact]
    public void The_latest_allocation_is_the_highest_numeric_event_sequence()
    {
        var line = Line(5);
        var latest = InvoiceLineResolver.LatestAllocations([Allocation(PackageA, line, 1, "e:9"), Allocation(PackageA, line, 3, "e:10"), Allocation(PackageA, line, 2, "e:2")]);
        Assert.Equal(3, Assert.Single(latest).AllocatedQuantity);
    }

    [Fact]
    public void A_single_package_order_invoices_every_line_with_quantity_left()
    {
        var open = Line(2);
        var cancelled = Line(1, 1);
        Assert.True(InvoiceLineResolver.TryResolveWholeOrderInvoiceLines([open, cancelled], [], [PackageA], out var lines, out var error));
        Assert.Null(error);
        Assert.Equal([open], lines);
    }

    [Fact]
    public void A_cancelled_quantity_above_the_ordered_one_stops_the_invoice()
    {
        Assert.False(InvoiceLineResolver.TryResolveWholeOrderInvoiceLines([Line(1, 2)], [], [PackageA], out var lines, out var error));
        Assert.Empty(lines);
        Assert.StartsWith("Sipariş satırındaki iptal miktarı", error);
    }

    [Fact]
    public void A_multi_package_order_needs_allocations_that_cover_every_line()
    {
        var line = Line(2);
        Assert.False(InvoiceLineResolver.TryResolveWholeOrderInvoiceLines([line], [Allocation(PackageA, line, 1, "e:1")], [PackageA, PackageB], out _, out var error));
        Assert.StartsWith("Çok paketli siparişte", error);
        Assert.True(InvoiceLineResolver.TryResolveWholeOrderInvoiceLines([line], [Allocation(PackageA, line, 1, "e:1"), Allocation(PackageB, line, 1, "e:2")], [PackageA, PackageB], out var lines, out _));
        Assert.Equal([line], lines);
    }

    [Fact]
    public void A_package_invoice_takes_the_package_quantities()
    {
        var inPackage = Line(2);
        var elsewhere = Line(1);
        Assert.True(InvoiceLineResolver.TryResolvePackageInvoiceLines([inPackage, elsewhere],
            [Allocation(PackageA, inPackage, 2, "e:1"), Allocation(PackageB, elsewhere, 1, "e:2")], PackageA, 2, out var lines, out var quantities, out var error));
        Assert.Null(error);
        Assert.Equal([inPackage], lines);
        Assert.Equal(2, quantities![inPackage.Id]);
    }
}

public sealed class InvoiceJobCommandsTests
{
    [Theory]
    // A single user request runs at -3, a bulk or automatic one at -2 (JobPriorityPolicy.UserAction / BulkUserAction).
    [InlineData(InvoicingJobTypes.InvoiceSubmit, false, -3)]
    [InlineData(InvoicingJobTypes.InvoiceSubmit, true, -2)]
    [InlineData(InvoicingJobTypes.MarketplaceDelivery, false, -3)]
    [InlineData(InvoicingJobTypes.MarketplaceDelivery, true, -2)]
    public void Submission_and_delivery_run_in_the_user_lane(string jobType, bool bulk, int expected) =>
        Assert.Equal(expected, InvoiceJobCommands.InvoiceJobPriority(jobType, bulk));

    [Fact]
    public void Other_invoice_jobs_keep_the_default_priority() =>
        Assert.Equal(0, InvoiceJobCommands.InvoiceJobPriority(InvoicingJobTypes.InvoiceReconcile, bulk: true));
}

public sealed class InvoiceLinkRevocationServiceTests
{
    [Fact]
    public void A_concurrent_write_is_a_concurrency_conflict_or_a_unique_violation()
    {
        Assert.True(InvoiceLinkRevocationService.IsConcurrentRevocationWrite(new DbUpdateConcurrencyException()));
        Assert.True(InvoiceLinkRevocationService.IsConcurrentRevocationWrite(
            new DbUpdateException("save", new PostgresException("duplicate", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation))));
        Assert.False(InvoiceLinkRevocationService.IsConcurrentRevocationWrite(
            new DbUpdateException("save", new PostgresException("fk", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation))));
        Assert.False(InvoiceLinkRevocationService.IsConcurrentRevocationWrite(new DbUpdateException("save")));
    }
}

// The selection checks answer before anything is read, so a model-only context (no server) is enough.
public sealed class InvoiceReviewAndReturnMoveServiceTests
{
    private static AppDbContext ModelOnly() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").Options);

    private static Task<IReadOnlyList<WorkspaceCandidate>> NoRead(Guid tenantId, IReadOnlyCollection<Guid> packageIds, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The selection check must answer before the workspace is read.");

    [Fact]
    public async Task A_review_mark_needs_a_selection_and_a_short_note()
    {
        using var db = ModelOnly();
        var service = new InvoiceReviewMarkService(db, TimeProvider.System, NoRead);
        var empty = await service.MarkReviewedAsync(Guid.NewGuid(), Guid.NewGuid(), new InvoiceReviewMarkCommand([], null), "c", CancellationToken.None);
        Assert.Equal(("INVOICE_REVIEW_SELECTION_INVALID", 400), (empty.Error!.Code, empty.Error.Status));
        var longNote = await service.MarkReviewedAsync(Guid.NewGuid(), Guid.NewGuid(),
            new InvoiceReviewMarkCommand([new InvoiceReviewMarkTarget(Guid.NewGuid(), "k")], new string('n', InvoiceReviewPolicy.MaximumNoteLength + 1)), "c", CancellationToken.None);
        Assert.Equal(("INVOICE_REVIEW_NOTE_TOO_LONG", 400), (longNote.Error!.Code, longNote.Error.Status));
        var clear = await service.ClearReviewMarksAsync(Guid.NewGuid(), Guid.NewGuid(), new InvoiceReviewClearCommand(null), "c", CancellationToken.None);
        Assert.Equal(("INVOICE_REVIEW_SELECTION_INVALID", 400), (clear.Error!.Code, clear.Error.Status));
    }

    [Fact]
    public async Task A_return_move_takes_one_to_two_hundred_orders()
    {
        using var db = ModelOnly();
        var service = new InvoiceReturnMoveService(db, TimeProvider.System);
        var empty = await service.MoveToReturnsAsync(Guid.NewGuid(), Guid.NewGuid(), new InvoiceReturnMoveCommand(null), undo: false, "c", CancellationToken.None);
        Assert.Equal(("INVOICE_RETURN_MOVE_SELECTION_INVALID", 400), (empty.Error!.Code, empty.Error.Status));
        var tooMany = Enumerable.Range(0, InvoiceReturnMoveService.MaximumReturnMoveBatch + 1).Select(_ => Guid.NewGuid()).ToArray();
        var over = await service.MoveToReturnsAsync(Guid.NewGuid(), Guid.NewGuid(), new InvoiceReturnMoveCommand(tooMany), undo: true, "c", CancellationToken.None);
        Assert.Equal(("INVOICE_RETURN_MOVE_SELECTION_INVALID", 400), (over.Error!.Code, over.Error.Status));
    }
}
