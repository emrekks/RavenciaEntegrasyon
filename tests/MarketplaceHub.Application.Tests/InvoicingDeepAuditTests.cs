using System.Text.Json;
using MarketplaceHub.Api.Invoicing;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Invoicing findings of the 20 Oct 2026 deep audit that need no database.
public sealed class InvoicingDeepAuditTests
{
    // G1: a delivery never starts for an invoice that is being cancelled, was cancelled, refused or must be adjusted.
    [Theory]
    [InlineData(InvoiceStatus.Cancelled)]
    [InlineData(InvoiceStatus.CancellationPending)]
    [InlineData(InvoiceStatus.AdjustmentRequired)]
    [InlineData(InvoiceStatus.CancelledLocal)]
    [InlineData(InvoiceStatus.Rejected)]
    public void Delivery_is_refused_for_an_invoice_outside_delivery(InvoiceStatus status)
    {
        Assert.True(InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(status));
        Assert.Null(InvoiceDeliveryGuardPolicy.OutcomeStatus(status, allTargetsConfirmed: true, issuedAtProvider: true));
    }

    [Theory]
    [InlineData(InvoiceStatus.Accepted)]
    [InlineData(InvoiceStatus.MarketplacePending)]
    [InlineData(InvoiceStatus.MarketplaceFailed)]
    [InlineData(InvoiceStatus.ManualReview)]
    [InlineData(InvoiceStatus.Completed)]
    public void Delivery_runs_for_an_issued_invoice_on_its_way(InvoiceStatus status) =>
        Assert.False(InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(status));

    [Theory]
    [InlineData("REVOCATION_REQUIRED", true)]
    [InlineData("REVOCATION_STARTED", true)]
    [InlineData("REVOCATION_UNKNOWN", true)]
    [InlineData("LINK_REMOVED", true)]
    [InlineData("REVOKED", false)]
    [InlineData("UNKNOWN", false)]
    [InlineData(null, false)]
    public void A_link_in_removal_is_never_sent_again(string? deliveryStatus, bool blocked) =>
        Assert.Equal(blocked, InvoiceDeliveryGuardPolicy.StateBlocksDelivery(deliveryStatus));

    [Fact]
    public void Delivery_outcome_follows_the_state_machine()
    {
        Assert.Equal(InvoiceStatus.Completed, InvoiceDeliveryGuardPolicy.OutcomeStatus(InvoiceStatus.MarketplacePending, true, true));
        Assert.Equal(InvoiceStatus.MarketplacePending, InvoiceDeliveryGuardPolicy.OutcomeStatus(InvoiceStatus.Accepted, false, true));
        // A failed delivery that a later read-back confirms goes through MarketplacePending.
        Assert.Equal(InvoiceStatus.Completed, InvoiceDeliveryGuardPolicy.OutcomeStatus(InvoiceStatus.MarketplaceFailed, true, true));
        // T2-D25 (5 Nov 2026): ManualReview is the owner's; no read-back takes an invoice out of it, issued or not.
        Assert.Null(InvoiceDeliveryGuardPolicy.OutcomeStatus(InvoiceStatus.ManualReview, true, true));
        Assert.Null(InvoiceDeliveryGuardPolicy.OutcomeStatus(InvoiceStatus.ManualReview, false, true));
        Assert.Null(InvoiceDeliveryGuardPolicy.OutcomeStatus(InvoiceStatus.ManualReview, true, false));
        Assert.Null(InvoiceDeliveryGuardPolicy.OutcomeStatus(InvoiceStatus.Draft, true, false));
    }

    [Theory]
    [InlineData(InvoiceStatus.ManualReview, InvoiceStatus.MarketplacePending, false)]
    [InlineData(InvoiceStatus.ManualReview, InvoiceStatus.Completed, false)]
    [InlineData(InvoiceStatus.ManualReview, InvoiceStatus.Accepted, false)]
    [InlineData(InvoiceStatus.ManualReview, InvoiceStatus.ManualReview, true)]
    [InlineData(InvoiceStatus.Accepted, InvoiceStatus.MarketplacePending, true)]
    [InlineData(InvoiceStatus.MarketplaceFailed, InvoiceStatus.MarketplacePending, true)]
    [InlineData(InvoiceStatus.MarketplaceFailed, InvoiceStatus.Completed, true)]
    [InlineData(InvoiceStatus.Completed, InvoiceStatus.MarketplacePending, false)]
    [InlineData(InvoiceStatus.AdjustmentRequired, InvoiceStatus.MarketplacePending, false)]
    public void A_background_job_follows_the_state_machine_and_never_leaves_manual_review(InvoiceStatus current, InvoiceStatus next, bool allowed) =>
        Assert.Equal(allowed, InvoiceDeliveryGuardPolicy.BackgroundMayMove(current, next));

    [Fact]
    public void A_marketplace_read_never_moves_an_invoice_out_of_manual_review()
    {
        var invoice = new Invoice { InvoiceType = "EARSIVFATURA", SequencePurpose = "SALE", Currency = "TRY", Note = "", IdempotencyKey = "k", Status = InvoiceStatus.ManualReview, LastErrorCode = InvoiceDeliveryRecoveryPolicy.MarketplaceInvoiceIdentityMismatchErrorCode, Version = 7 };
        Assert.False(OrderIngestionService.SetInvoiceDeliveryState(invoice, InvoiceStatus.MarketplaceFailed, InvoiceDeliveryRecoveryPolicy.MarketplaceInvoiceNotPresentErrorCode, DateTimeOffset.UnixEpoch));
        Assert.False(OrderIngestionService.SetInvoiceDeliveryState(invoice, InvoiceStatus.Completed, null, DateTimeOffset.UnixEpoch));
        Assert.Equal(InvoiceStatus.ManualReview, invoice.Status);
        Assert.Equal(InvoiceDeliveryRecoveryPolicy.MarketplaceInvoiceIdentityMismatchErrorCode, invoice.LastErrorCode);
        Assert.Equal(7, invoice.Version);
        // The read no longer marks a reviewed invoice "not present" (that queued a redelivery of it).
        Assert.False(InvoiceDeliveryRecoveryPolicy.ShouldMarkMarketplaceInvoiceNotPresent(InvoiceStatus.ManualReview,
            InvoiceDeliveryRecoveryPolicy.MarketplaceInvoiceIdentityMismatchErrorCode, MarketplaceInvoiceStatus.NotInvoiced));
    }

    // 16 Dec 2026: nor out of a waiting or finished cancellation, whose job and status read decide it (PostgreSqlInvoicingDeepAuditTests.CancellationOrderRead).
    // A refused cancellation is not one: see A_marketplace_read_still_moves_an_invoice_whose_cancellation_was_refused.
    [Theory]
    [InlineData(InvoiceStatus.CancellationPending)]
    [InlineData(InvoiceStatus.Cancelled)]
    public void A_marketplace_read_never_moves_an_invoice_out_of_its_cancellation(InvoiceStatus status)
    {
        var invoice = new Invoice { InvoiceType = "EARSIVFATURA", SequencePurpose = "SALE", Currency = "TRY", Note = "", IdempotencyKey = "k", Status = status, Version = 7 };
        Assert.False(OrderIngestionService.SetInvoiceDeliveryState(invoice, InvoiceStatus.MarketplaceFailed, InvoiceDeliveryRecoveryPolicy.MarketplaceInvoiceNotPresentErrorCode, DateTimeOffset.UnixEpoch));
        Assert.False(OrderIngestionService.SetInvoiceDeliveryState(invoice, InvoiceStatus.Completed, null, DateTimeOffset.UnixEpoch));
        Assert.Equal((status, null, 7L), (invoice.Status, invoice.LastErrorCode, invoice.Version));
    }

    // A refused cancellation leaves the invoice valid: the read moves it as it moves any delivered invoice (as before 0120b8823).
    [Fact]
    public void A_marketplace_read_still_moves_an_invoice_whose_cancellation_was_refused()
    {
        var notPresent = new Invoice { InvoiceType = "EARSIVFATURA", SequencePurpose = "SALE", Currency = "TRY", Note = "", IdempotencyKey = "k", Status = InvoiceStatus.CancellationRejected, LastErrorCode = "EFATURAM_REQUEST_REJECTED", Version = 7 };
        Assert.True(OrderIngestionService.SetInvoiceDeliveryState(notPresent, InvoiceStatus.MarketplaceFailed, InvoiceDeliveryRecoveryPolicy.MarketplaceInvoiceNotPresentErrorCode, DateTimeOffset.UnixEpoch));
        Assert.Equal((InvoiceStatus.MarketplaceFailed, InvoiceDeliveryRecoveryPolicy.MarketplaceInvoiceNotPresentErrorCode, 8L), (notPresent.Status, notPresent.LastErrorCode, notPresent.Version));

        var shown = new Invoice { InvoiceType = "EARSIVFATURA", SequencePurpose = "SALE", Currency = "TRY", Note = "", IdempotencyKey = "k", Status = InvoiceStatus.CancellationRejected, LastErrorCode = "EFATURAM_REQUEST_REJECTED", Version = 7 };
        Assert.True(OrderIngestionService.SetInvoiceDeliveryState(shown, InvoiceStatus.Completed, null, DateTimeOffset.UnixEpoch));
        Assert.Equal((InvoiceStatus.Completed, null, 8L), (shown.Status, shown.LastErrorCode, shown.Version));
    }

    // G28: a package whose link or number names another invoice is never cleared.
    [Fact]
    public void Link_removal_requires_both_the_link_and_the_number_to_be_ours_when_present()
    {
        var command = new InvoiceLinkRevocationCommand(new("1"), ["https://panel.example.test/invoice/a"], "GIB2026000000001");
        Assert.True(TrendyolHttpClient.HoldsThisInvoice(new("Invoiced", "GIB2026000000001", "https://panel.example.test/invoice/a/", null), command));
        Assert.True(TrendyolHttpClient.HoldsThisInvoice(new("Invoiced", null, "https://panel.example.test/invoice/a", null), command));
        Assert.True(TrendyolHttpClient.HoldsThisInvoice(new("Invoiced", "GIB2026000000001", null, null), command));
        Assert.False(TrendyolHttpClient.HoldsThisInvoice(new("Invoiced", "GIB2026000000001", "https://other.example.test/live.pdf", null), command));
        Assert.False(TrendyolHttpClient.HoldsThisInvoice(new("Invoiced", "GIB2026000000099", "https://panel.example.test/invoice/a", null), command));
        Assert.False(TrendyolHttpClient.HoldsThisInvoice(new("Invoiced", null, null, null), command));
    }

    // C24: the documented send-invoice-link body.
    [Fact]
    public void Trendyol_invoice_link_body_sends_the_package_as_a_number_and_drops_panel_fields()
    {
        using var payload = JsonDocument.Parse("""{"shipmentPackageId":"3360000001","invoiceLink":"https://panel.example.test/x/content","invoiceDateTime":1760000000000,"invoiceNumber":"GIB2026000000001","micro":false,"orderNumber":"1"}""");

        var body = TrendyolHttpClient.InvoiceLinkBody(payload.RootElement);

        Assert.NotNull(body);
        var json = JsonSerializer.Serialize(body);
        using var sent = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Number, sent.RootElement.GetProperty("shipmentPackageId").ValueKind);
        Assert.Equal(3360000001L, sent.RootElement.GetProperty("shipmentPackageId").GetInt64());
        Assert.Equal("GIB2026000000001", sent.RootElement.GetProperty("invoiceNumber").GetString());
        Assert.False(sent.RootElement.TryGetProperty("micro", out _));
        Assert.False(sent.RootElement.TryGetProperty("orderNumber", out _));
    }

    [Theory]
    [InlineData("""{"shipmentPackageId":"pkg-1","invoiceLink":"https://x.test/a"}""")]
    [InlineData("""{"shipmentPackageId":"1","invoiceLink":"https://x.test/a","invoiceNumber":"INV-1","micro":true}""")]
    [InlineData("""{"shipmentPackageId":"1","invoiceLink":"https://x.test/a","invoiceNumber":"GIB20260000000","micro":true}""")]
    public void Trendyol_invoice_link_body_refuses_a_package_or_micro_export_invoice_number_that_does_not_fit(string payloadJson)
    {
        using var payload = JsonDocument.Parse(payloadJson);
        Assert.Null(TrendyolHttpClient.InvoiceLinkBody(payload.RootElement));
    }

    // O5: the number is optional for a domestic package; one Trendyol would refuse is left out and the link still goes.
    [Theory]
    [InlineData("2026/0045")]
    [InlineData("GIB20260000000")]
    public void Trendyol_invoice_link_body_drops_a_non_gib_number_of_a_domestic_package(string invoiceNumber)
    {
        using var payload = JsonDocument.Parse($$"""{"shipmentPackageId":"1","invoiceLink":"https://x.test/a","invoiceNumber":"{{invoiceNumber}}","micro":false}""");

        var body = TrendyolHttpClient.InvoiceLinkBody(payload.RootElement);

        Assert.NotNull(body);
        Assert.Equal("https://x.test/a", body["invoiceLink"]);
        Assert.False(body.ContainsKey("invoiceNumber"));
        Assert.True(InvoiceIssuePolicy.IsGibInvoiceNumber("GIB2026000000001"));
        Assert.False(InvoiceIssuePolicy.IsGibInvoiceNumber(invoiceNumber));
    }

    // C22: recipientInfo fits the documented limits and never carries an empty district.
    [Fact]
    public void Recipient_fields_are_normalised_to_the_documented_limits()
    {
        var recipient = new EfaturamRecipient("11111111111", "TR", " İstanbul ", "Şişli", new string('A', 300), "34 380", "+90 (532) 111 22 33", " Ali@Example.TEST ", new string('N', 140), "Veli", null);

        var normalized = EfaturamRecipientNormalizer.Normalize(recipient);

        Assert.Equal("İstanbul", normalized.City);
        Assert.Equal(EfaturamRecipientNormalizer.AddressMaxLength, normalized.Address.Length);
        Assert.Equal(EfaturamRecipientNormalizer.NameMaxLength, normalized.Name!.Length);
        Assert.Equal("34380", normalized.PostalCode);
        Assert.Equal("5321112233", normalized.Phone);
        Assert.Equal("ali@example.test", normalized.Email);
        Assert.Null(EfaturamRecipientNormalizer.PostalCode("3438"));
        Assert.Null(EfaturamRecipientNormalizer.Phone("12345"));
        Assert.Equal("5321112233", EfaturamRecipientNormalizer.Phone("05321112233"));
        Assert.Null(EfaturamRecipientNormalizer.Email("not-an-email"));
    }

    [Theory]
    [InlineData("İstanbul", "", EfaturamRecipientNormalizer.DistrictRequiredCode)]
    [InlineData("İ", "Şişli", EfaturamRecipientNormalizer.CityRequiredCode)]
    public void A_missing_city_or_district_stops_the_request(string city, string district, string code)
    {
        var recipient = new EfaturamRecipient("11111111111", "TR", city, district, "Adres", null, null, null, "Ali", "Veli", null);
        Assert.Equal(code, Assert.Throws<ArgumentException>(() => EfaturamRecipientNormalizer.Normalize(recipient)).Message);
    }

    // C16: the documented outgoing E-Invoice status read is a GET by UUID.
    [Fact]
    public void Status_reads_use_the_documented_uuid_paths()
    {
        Assert.Equal("api/invoice/documents/earchive/status/abc", TrendyolEFaturamEndpoints.Status("EARSIVFATURA", "abc"));
        Assert.Equal("api/invoice/documents/outgoing-einvoice/status/abc", TrendyolEFaturamEndpoints.Status("TEMELFATURA", "abc"));
        Assert.Equal("api/invoice/taxpayers/7330638410?showDeleted=false", TrendyolEFaturamEndpoints.TaxPayers("7330638410"));
    }

    // C5 reverted: Hepsiburada keeps the live-proven invoice body (MIME contentType, no number parts) until SIT says otherwise.
    [Fact]
    public void Hepsiburada_invoice_body_keeps_the_live_proven_mime_content_type()
    {
        Assert.Equal("application/pdf", HepsiburadaInvoiceDeliveryPolicy.DocumentContentType("pdf"));
        Assert.Equal("text/html", HepsiburadaInvoiceDeliveryPolicy.DocumentContentType("TEXT/HTML"));
        Assert.Null(HepsiburadaInvoiceDeliveryPolicy.DocumentContentType("image/png"));

        var body = HepsiburadaInvoiceDeliveryPolicy.Body(new("p", "o", new Uri("https://x.test/a.pdf"), "2026-10-20T09:00:00.0000000+00:00", "application/pdf", "DAP2026000000008"));
        using var document = JsonDocument.Parse(body);
        var invoice = document.RootElement.GetProperty("invoices")[0];
        Assert.Equal("application/pdf", invoice.GetProperty("contentType").GetString());
        Assert.False(invoice.TryGetProperty("serialNumber", out _));
        Assert.False(invoice.TryGetProperty("rowNumber", out _));
    }

    // G36: only codes proven to stop before the provider make a Submitting invoice retryable.
    [Fact]
    public void An_unknown_error_code_keeps_the_submission_in_progress()
    {
        Assert.False(InvoiceDeliveryPolicies.IsStoppedBeforeProvider(InvoiceStatus.Submitting, "LEASE_EXPIRED", null));
        Assert.Equal("FATURA_ISLENIYOR", InvoiceWorkspaceLabels.FiscalSubmissionLabel(InvoiceStatus.Submitting, "LEASE_EXPIRED", null));
        Assert.True(InvoiceDeliveryPolicies.IsStoppedBeforeProvider(InvoiceStatus.Submitting, MarketplaceInvoiceCreationPolicy.DisabledErrorCode, null));
    }

    // G20: the orders page and the invoice workspace label the same fiscal states alike.
    [Theory]
    [InlineData(InvoiceStatus.Submitting, "EFATURAM_OPERATION_FORBIDDEN", "FATURA_REDDEDILDI")]
    [InlineData(InvoiceStatus.Submitting, null, "FATURA_ISLENIYOR")]
    [InlineData(InvoiceStatus.UnknownResult, "INVOICE_SUBMISSION_OUTCOME_UNKNOWN", "FATURA_BELIRSIZ")]
    [InlineData(InvoiceStatus.AdjustmentRequired, "INVOICE_ADJUSTMENT_REQUIRED", "FATURA_DUZELTME_GEREKLI")]
    public void Orders_and_workspace_share_the_fiscal_label(InvoiceStatus status, string? errorCode, string expected)
    {
        var invoice = new Invoice
        {
            Status = status,
            LastErrorCode = errorCode,
            InvoiceNumber = status == InvoiceStatus.AdjustmentRequired ? "GIB2026000000001" : null,
            InvoiceType = "EARSIVFATURA",
            SequencePurpose = "SALE",
            Currency = "TRY",
            Note = string.Empty,
            IdempotencyKey = "label"
        };

        Assert.Equal(expected, InvoiceWorkspaceLabels.SharedFiscalLabel(status, errorCode, null));
        Assert.Equal(expected, InvoiceLabelPolicy.InvoiceLabelForPlatform(invoice, MarketplaceInvoiceStatus.Invoiced, "{}", [], "TRENDYOL"));
    }

    // G17: the inline budget starts after the batch is queued, so a long queue does not use it up. The item answers how its invoice
    // stands (16 Dec 2026): only one that did not leave is QUEUED, never one at E-Faturam or one whose outcome is open.
    [Theory]
    [InlineData("COMPLETED", "COMPLETED")]
    [InlineData("IN_PROGRESS", "QUEUED")]
    [InlineData(InvoiceInlineRunner.SubmittedStatus, "SUBMITTED")]
    [InlineData(InvoiceInlineRunner.UnknownResultStatus, "UNKNOWN_RESULT")]
    public async Task Workspace_confirm_runs_the_first_items_inline_even_after_a_long_queue(string ran, string answered)
    {
        var time = new ManualTime();
        var lifetime = new Lifetime();
        using var client = new CancellationTokenSource();
        var service = new SlowConfirmService(time, client);
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<IHostApplicationLifetime>(lifetime)
                .AddSingleton<TimeProvider>(time)
                .AddSingleton<ITenantContextAccessor>(new TenantAccessor(new(Guid.NewGuid(), Guid.NewGuid(), "OWNER")))
                .BuildServiceProvider(),
            RequestAborted = client.Token
        };
        http.Request.Headers["Idempotency-Key"] = "confirm-1";

        var result = await InvoicingEndpoints.ConfirmWorkspaceAsync(new([], true), http, service, new CompletingRunner(ran));

        var ok = Assert.IsType<Ok<InvoiceWorkspaceConfirmResult>>(result);
        Assert.All(ok.Value!.Items, item => Assert.Equal((answered, "Kesildi"), (item.Status, item.Message)));
        // The browser left while the batch was queued; the server's token was not cancelled.
        Assert.False(service.TokenSeen.IsCancellationRequested);
    }

    // Çalışanlar (owner, 27 Dec 2026): the queued invoices are noted before the first one runs and settled after the last; the answer
    // names the run. When it could not be noted the invoices are issued all the same and the answer names none.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Workspace_confirm_is_followed_as_one_run_and_issues_without_it(bool noted)
    {
        using var client = new CancellationTokenSource();
        var time = new ManualTime();
        var runs = new RecordingRuns(noted ? Guid.NewGuid() : null);
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<IHostApplicationLifetime>(new Lifetime())
                .AddSingleton<TimeProvider>(time)
                .AddSingleton<IInvoiceRunService>(runs)
                .AddSingleton<ITenantContextAccessor>(new TenantAccessor(new(Guid.NewGuid(), Guid.NewGuid(), "OWNER")))
                .BuildServiceProvider()
        };
        http.Request.Headers["Idempotency-Key"] = "confirm-2";

        var result = await InvoicingEndpoints.ConfirmWorkspaceAsync(new([], true), http, new SlowConfirmService(time, client), new CompletingRunner("COMPLETED"));

        var answer = Assert.IsType<Ok<InvoiceWorkspaceConfirmResult>>(result).Value!;
        Assert.All(answer.Items, item => Assert.Equal("COMPLETED", item.Status));
        Assert.Equal(runs.RunId, answer.RunId);
        Assert.Equal(noted ? ["start 2", "settle"] : ["start 2"], runs.Calls);
    }

    private sealed class RecordingRuns(Guid? runId) : IInvoiceRunService
    {
        public Guid? RunId => runId;
        public List<string> Calls { get; } = [];
        public Task<Guid?> StartAsync(Guid tenantId, Guid userId, IReadOnlyList<InvoiceRunStart> invoices) { Calls.Add($"start {invoices.Count}"); return Task.FromResult(runId); }
        public Task SettleAsync(Guid tenantId, Guid settled) { Calls.Add("settle"); return Task.CompletedTask; }
        public Task SettleInvoiceAsync(Guid tenantId, string jobPayloadJson) => throw new NotSupportedException();
    }

    // K2-6: the statement is the box the owner ticks. A request without it (no body, or not confirmed) states nothing.
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_remote_invoice_is_stated_only_with_the_owners_explicit_confirmation(bool? confirmed)
    {
        using var client = new CancellationTokenSource();
        var service = new SlowConfirmService(new ManualTime(), client);
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<ITenantContextAccessor>(new TenantAccessor(new(Guid.NewGuid(), Guid.NewGuid(), "OWNER"))).BuildServiceProvider()
        };
        http.Request.Headers["Idempotency-Key"] = "no-remote-1";
        var orderId = Guid.NewGuid();

        var result = await InvoicingEndpoints.ConfirmNoRemoteInvoiceAsync(orderId, confirmed is { } ticked ? new(ticked, SearchedByOrderNumber: true) : null, http, service);

        Assert.Equal(confirmed is true ? 200 : 400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(confirmed is true ? [(orderId, true)] : [], service.NoRemoteStatements);
    }

    // "Eski Faturayı Kullan": the same explicit box; the two ids are those of the comparison he saw.
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_old_invoice_is_used_only_with_the_owners_explicit_confirmation(bool? confirmed)
    {
        using var client = new CancellationTokenSource();
        var service = new SlowConfirmService(new ManualTime(), client);
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<ITenantContextAccessor>(new TenantAccessor(new(Guid.NewGuid(), Guid.NewGuid(), "OWNER"))).BuildServiceProvider()
        };
        http.Request.Headers["Idempotency-Key"] = "use-old-1";
        var (orderId, old, draft) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        var result = await InvoicingEndpoints.UseOldInvoiceAsync(orderId, confirmed is { } ticked ? new(ticked, old, draft, "ABC2026000000001") : null, http, service);

        Assert.Equal(confirmed is true ? 200 : 400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(confirmed is true ? [(orderId, old, draft, "ABC2026000000001")] : [], service.OldInvoicesUsed);
    }

    private sealed class SlowConfirmService(ManualTime time, CancellationTokenSource client) : IInvoicingBillingService
    {
        public CancellationToken TokenSeen { get; private set; }
        public List<(Guid OrderId, bool SearchedByOrderNumber)> NoRemoteStatements { get; } = [];
        public List<(Guid OrderId, Guid Old, Guid New, string? Number)> OldInvoicesUsed { get; } = [];

        public Task<ServiceResult<InvoiceWorkspaceConfirmResult>> ConfirmWorkspaceInvoicesAsync(Guid tenantId, InvoiceWorkspacePreviewConfirmRequest request, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
        {
            TokenSeen = cancellationToken;
            client.Cancel();
            time.Now += InlineExecutionBudget.Budget + InlineExecutionBudget.Grace;
            return Task.FromResult(ServiceResult<InvoiceWorkspaceConfirmResult>.Ok(new([
                new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "QUEUED", "SUBMIT", "Sırada"),
                new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "QUEUED", "SUBMIT", "Sırada")])));
        }

        public Task<PageResult<InvoiceListView>> ListAsync(Guid tenantId, int limit, string? after, string? status, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InvoiceWorkspaceItemView>> WorkspaceAsync(Guid tenantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InvoiceWorkspacePageView> WorkspacePageAsync(Guid tenantId, InvoiceWorkspacePageQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InvoiceWorkspaceSummaryView> WorkspaceSummaryAsync(Guid tenantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<bool>> ConfirmMarketplaceDeliveredAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<InvoiceReviewMarkResult>> MarkReviewedAsync(Guid tenantId, Guid userId, InvoiceReviewMarkCommand command, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<InvoiceReviewClearResult>> ClearReviewMarksAsync(Guid tenantId, Guid userId, InvoiceReviewClearCommand command, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<InvoiceReturnMoveResult>> MoveToReturnsAsync(Guid tenantId, Guid userId, InvoiceReturnMoveCommand command, bool undo, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<bool>> ReplaceCancelledInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<bool>> ConfirmNoRemoteInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken, bool searchedByOrderNumber = false, Guid? actorUserId = null)
        {
            NoRemoteStatements.Add((orderId, searchedByOrderNumber));
            return Task.FromResult(ServiceResult<bool>.Ok(true));
        }
        public Task<ServiceResult<OldInvoiceComparisonView>> CompareOldInvoiceAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<OldInvoiceUsedView>> UseOldInvoiceAsync(Guid tenantId, Guid actorUserId, Guid orderId, Guid oldInvoiceId, Guid newInvoiceId, string? oldInvoiceNumber, string correlationId, CancellationToken cancellationToken)
        {
            OldInvoicesUsed.Add((orderId, oldInvoiceId, newInvoiceId, oldInvoiceNumber));
            return Task.FromResult(ServiceResult<OldInvoiceUsedView>.Ok(new(true, "ok")));
        }
        public Task<ServiceResult<Guid>> EnqueueOrderInvoiceReconciliationAsync(Guid tenantId, Guid orderId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>> PreviewWorkspaceInvoicesAsync(Guid tenantId, InvoiceWorkspacePreviewRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<InvoiceDetailView>> CreateDraftAsync(Guid tenantId, CreateInvoiceCommand command, string idempotencyKey, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<InvoiceDetailView>> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<InvoiceDetailView>> ValidateAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<Guid>> EnqueueSubmitAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<Guid>> EnqueueStageCapabilityProbeAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<Guid>> EnqueueReconcileAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<Guid>> EnqueueDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<Guid>> RetryDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<Guid>> EnqueueCancellationAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<MarketplaceLinkRevocationView>> RevokeMarketplaceLinkAsync(Guid tenantId, Guid invoiceId, Guid deliveryStateId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<(Stream Content, string MimeType, string FileName)>> OpenDocumentAsync(Guid tenantId, Guid invoiceId, Guid documentId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class CompletingRunner(string status) : IInvoiceInlineRunner
    {
        public Task<InlineInvoiceOutcome> RunAsync(Guid tenantId, Guid invoiceId, Guid firstJobId, DateTimeOffset deadline, CancellationToken cancellationToken) =>
            Task.FromResult(new InlineInvoiceOutcome(status, "Kesildi"));
    }

    private sealed class TenantAccessor(TenantContext context) : ITenantContextAccessor
    {
        public TenantContext? Current => context;
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
    }
}
