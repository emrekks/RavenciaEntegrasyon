using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Invoicing;

public static partial class InvoicingEndpoints
{
    public static IEndpointRouteBuilder MapInvoicingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1").WithArgumentErrorsAnswered().WithGates(ApiGate.SignedIn, ApiGate.Working);
        MapPublicInvoiceDocuments(api);
        MapInvoiceListAndWorkspace(api);
        MapInvoices(api);
        return endpoints;
    }

    // The public, token-bound invoice document links the marketplaces open.
    private static void MapPublicInvoiceDocuments(RouteGroupBuilder api)
    {
        // The same document-bound link with a .pdf file name, for marketplaces (n11) that only accept
        // invoice links ending in a document extension. The stored link stays the /content form.
        api.MapGet("/public/invoice-documents/{token}/" + InvoiceDocumentLink.PdfFileName, (string token, HttpContext http, IDataProtectionProvider protection, IServiceScopeFactory scopes) =>
            OpenPublicInvoiceDocumentAsync(token, http, protection, scopes)).RequireGate(ApiGate.Open).ProducesFile("application/pdf", "image/jpeg", "image/png");
        api.MapGet("/public/invoice-documents/{token}/content", (string token, HttpContext http, IDataProtectionProvider protection, IServiceScopeFactory scopes) =>
            OpenPublicInvoiceDocumentAsync(token, http, protection, scopes)).RequireGate(ApiGate.Open).ProducesFile("application/pdf", "image/jpeg", "image/png");
        static async Task<IResult> OpenPublicInvoiceDocumentAsync(string token, HttpContext http, IDataProtectionProvider protection, IServiceScopeFactory scopes)
        {
            if (!InvoiceDocumentLink.TryRead(protection, token, out var tenantId, out var invoiceId, out var documentId)) return Results.NotFound();
            // Read in a scope of the link's own tenant: a person signed into another workspace opens it as the buyer does.
            await using var scope = scopes.CreateTenantScope(tenantId);
            var documents = scope.ServiceProvider.GetRequiredService<InvoiceDocumentReadService>();
            var expectedPath = $"/api/v1/public/invoice-documents/{token}/content";
            var permanentUrl = await documents.PermanentUrlAsync(tenantId, invoiceId, documentId, http.RequestAborted);
            if (!Uri.TryCreate(permanentUrl, UriKind.Absolute, out var uri) || uri.AbsolutePath != expectedPath) return Results.NotFound();
            if (await documents.IsWithdrawnAsync(tenantId, invoiceId, http.RequestAborted)) return Results.NotFound();
            LogPublicInvoiceDocumentOpened(http, "invoice", tenantId, documentId);
            try { return Stream(await documents.OpenPublicAsync(tenantId, invoiceId, documentId, http.RequestAborted), http); }
            catch (FileNotFoundException) { return Results.NotFound(); }
        }
        api.MapGet("/public/manual-invoice-documents/{token}/content", OpenPublicManualOrderInvoiceDocumentAsync).RequireGate(ApiGate.Open).ProducesFile("application/pdf");
        // The same manual document under a .pdf file name, for n11, Pazarama and PTT AVM, which take only links that end
        // in a document extension (ManualOrderInvoiceDocumentLink.PdfAlias). The stored link stays the /content form.
        api.MapGet("/public/manual-invoice-documents/{token}/" + InvoiceDocumentLink.PdfFileName, OpenPublicManualOrderInvoiceDocumentAsync).RequireGate(ApiGate.Open).ProducesFile("application/pdf");
    }

    // The invoice list and the Faturalar workspace: its page, marks, moves, manual documents, preview and confirm.
    private static void MapInvoiceListAndWorkspace(RouteGroupBuilder api)
    {
        api.MapGet("/invoices",
            async (HttpContext http, IInvoicingBillingService service, int? limit, string? after, string? status) => Tenant(http) is { } tenant
            ? Results.Ok(await service.ListAsync(tenant.TenantId, PageSize(limit), after, status, http.RequestAborted)) : Unauthorized(http))
            .Produces<PageResult<InvoiceListView>>();
        api.MapGet("/invoice-workspace/summary", async (HttpContext http, IInvoicingBillingService service) => Tenant(http) is { } tenant
            ? Results.Ok(await service.WorkspaceSummaryAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http))
            .Produces<InvoiceWorkspaceSummaryView>();
        // Unified paging (PagingContract): limit wins over pageSize (read the same way: 20, 50, 100 or 200) and after, the
        // nextCursor of the previous page, over pageNumber. Every sort ends on the package id, so the order is total.
        // PRF-006: the page is polled every 30 s and mostly unchanged (live, Dec 2026: ~80 KB median, up to ~430 KB). It is not
        // compressed (its rows carry bearer invoice links next to buyer-written text, the BREACH rule of the Caddyfile), so
        // an unchanged page is answered 304 without its body instead (RevalidatedJson, as the bell).
        api.MapGet("/invoice-workspace/page",
            async (HttpContext http, IInvoicingBillingService service,
                Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json, int? pageNumber, int? pageSize, string? tab,
                string? search, string? platformCodes, string? shipmentStatus, string? cargoProviderName, string? invoiceStatus,
                string? invoiceAction, DateTimeOffset? from, DateTimeOffset? to, bool? providerHasCredential, string? sort, int? limit,
                string? after, string? platforms, DateTimeOffset? dateFrom, DateTimeOffset? dateTo) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var size = limit ?? pageSize ?? 20;
            var cursorPage = OffsetCursor.PageIndex(after, size is 20 or 50 or 100 or 200 ? size : 20);
            var filter = new InvoiceWorkspacePageQuery(
                cursorPage is { } index ? index + 1 : pageNumber ?? 1,
                size,
                tab ?? "UNINVOICED",
                search,
                Unified(platforms, platformCodes)?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                shipmentStatus,
                cargoProviderName,
                invoiceStatus,
                invoiceAction,
                Unified(dateFrom, from),
                Unified(dateTo, to),
                providerHasCredential ?? false,
                sort,
                // SEC-009: READONLY searches no buyer name.
                SearchPersonalData: MarketplaceHub.Api.Security.PersonalDataVisibility.CanSee(tenant.Role));
            var page = MarketplaceHub.Api.Security.PersonalDataVisibility.ForRole(MarketplaceHub.Api.Security.InvoiceLinkVisibility.ForRole(await service.WorkspacePageAsync(tenant.TenantId, filter, http.RequestAborted), tenant.Role), tenant.Role);
            return RevalidatedJson.Answer(http, page with { HasMore = page.PageNumber < page.TotalPages, NextCursor = page.PageNumber < page.TotalPages ? OffsetCursor.Encode(page.PageNumber * page.PageSize) : null }, json.Value.SerializerOptions);
        }).Produces<InvoiceWorkspacePageView>();
        api.MapPut("/invoice-workspace/manual-status", UpdateInvoiceWorkspaceManualStatusAsync).RequireIdempotencyKey().Produces<InvoiceWorkspaceManualStatusView>();
        api.MapPost("/invoice-workspace/orders/{orderId:guid}/reconcile-jobs", async (Guid orderId, HttpContext http, IInvoicingBillingService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } failure) return failure;
            var result = await service.EnqueueOrderInvoiceReconciliationAsync(tenant.TenantId, orderId,
                http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted);
            return result.Succeeded ? Results.Accepted(value: new { jobId = result.Value }) : Problem(http, result.Error!);
        }).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        api.MapPost("/invoice-workspace/manual-documents", CreateManualOrderInvoiceDocumentAsync).DisableAntiforgery().RequireIdempotencyKey().Produces<ManualInvoiceDocumentView>();
        // 202 with the queued deliveries; 200 when every package already confirmed the document and nothing was queued.
        api.MapPost("/invoice-workspace/manual-documents/{id:guid}/delivery-jobs", QueueManualOrderInvoiceDeliveryAsync).RequireGate(ApiGate.Elevated).RequireIdempotencyKey()
            .Produces<ManualInvoiceDeliveryConfirmedView>().Produces<ManualInvoiceDeliveryQueuedView>(StatusCodes.Status202Accepted);
        api.MapGet("/invoice-workspace/manual-documents/{id:guid}/content", OpenManualOrderInvoiceDocumentAsync).RequireGate(ApiGate.Working).ProducesFile("application/pdf");
        api.MapPost("/invoice-workspace/orders/{orderId:guid}/confirm-no-remote-invoice", ConfirmNoRemoteInvoiceAsync).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<InvoiceConfirmedView>();
        api.MapGet("/invoice-workspace/orders/{orderId:guid}/old-invoice", CompareOldInvoiceAsync).RequireGate(ApiGate.Elevated).Produces<OldInvoiceComparisonView>();
        api.MapPost("/invoice-workspace/orders/{orderId:guid}/use-old-invoice", UseOldInvoiceAsync).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<OldInvoiceUsedView>();
        api.MapPost("/invoice-workspace/orders/{orderId:guid}/confirm-marketplace-delivered", async (Guid orderId, HttpContext http, IInvoicingBillingService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            var result = await service.ConfirmMarketplaceDeliveredAsync(tenant.TenantId, orderId, http.TraceIdentifier, http.RequestAborted);
            return result.Succeeded ? Results.Ok(new { confirmed = true }) : Problem(http, result.Error!);
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<InvoiceConfirmedView>();
        // Faturalar › İncelenecekler: "Çözüldü Olarak İşaretle" and "İşareti Kaldır" (InvoiceReviewPolicy). Only a mark: the
        // invoice, its retries and anything sent to E-Faturam or a marketplace stay as they are. The owner and administrators.
        api.MapPost("/invoice-workspace/review-marks", async (HttpContext http, IInvoicingBillingService service, InvoiceReviewMarkCommand command) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            var result = await service.MarkReviewedAsync(tenant.TenantId, tenant.UserId, command, http.TraceIdentifier, http.RequestAborted);
            return result.Succeeded ? Results.Ok(result.Value) : Problem(http, result.Error!);
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<InvoiceReviewMarkResult>();
        // Faturalar › İadeler: "İadeler'e Taşı" and "Geri Al" (a list placement only, audited).
        api.MapPost("/invoice-workspace/return-moves", async (HttpContext http, IInvoicingBillingService service, InvoiceReturnMoveCommand command) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            var result = await service.MoveToReturnsAsync(tenant.TenantId, tenant.UserId, command, undo: false, http.TraceIdentifier, http.RequestAborted);
            return result.Succeeded ? Results.Ok(result.Value) : Problem(http, result.Error!);
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<InvoiceReturnMoveResult>();
        api.MapPost("/invoice-workspace/return-moves/undo", async (HttpContext http, IInvoicingBillingService service, InvoiceReturnMoveCommand command) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            var result = await service.MoveToReturnsAsync(tenant.TenantId, tenant.UserId, command, undo: true, http.TraceIdentifier, http.RequestAborted);
            return result.Succeeded ? Results.Ok(result.Value) : Problem(http, result.Error!);
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<InvoiceReturnMoveResult>();
        api.MapPost("/invoice-workspace/review-marks/clear", async (HttpContext http, IInvoicingBillingService service, InvoiceReviewClearCommand command) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            var result = await service.ClearReviewMarksAsync(tenant.TenantId, tenant.UserId, command, http.TraceIdentifier, http.RequestAborted);
            return result.Succeeded ? Results.Ok(result.Value) : Problem(http, result.Error!);
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<InvoiceReviewClearResult>();
        api.MapPost("/invoice-workspace/orders/{orderId:guid}/replace-cancelled-invoice", async (Guid orderId, HttpContext http, IInvoicingBillingService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            var result = await service.ReplaceCancelledInvoiceAsync(tenant.TenantId, orderId, http.TraceIdentifier, http.RequestAborted);
            return result.Succeeded ? Results.Ok(new { replaced = true }) : Problem(http, result.Error!);
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<InvoiceReplacedView>();
        api.MapPost("/invoice-workspace/preview", async (InvoiceWorkspacePreviewRequest request, HttpContext http, IInvoicingBillingService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var result = await service.PreviewWorkspaceInvoicesAsync(tenant.TenantId, request, http.RequestAborted);
            return result.Succeeded ? Results.Ok(result.Value) : Problem(http, result.Error!);
        }).Produces<IReadOnlyList<InvoiceWorkspacePreviewItem>>().Idempotent(WriteReasons.ReadOnly);
        // It keeps a budget of its own around the runs (ConfirmWorkspaceAsync); the mark says that a person waits for it.
        api.MapPost("/invoice-workspace/confirm", ConfirmWorkspaceAsync).WithMetadata(new ServerBudget()).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<InvoiceWorkspaceConfirmResult>();
    }

    // One invoice: create, read, validate, its jobs, the link revocation, its documents and the Shopify status.
    private static void MapInvoices(RouteGroupBuilder api)
    {
        api.MapPost("/invoices",
            async (CreateInvoiceCommand command, HttpContext http, IInvoicingBillingService service) => Tenant(http) is { } tenant
            && RequireIdempotency(http) is null
            ? Created(await service.CreateDraftAsync(tenant.TenantId, command, http.Request.Headers["Idempotency-Key"].ToString(),
                http.RequestAborted),
                "/api/v1/invoices")
            : MissingContext(http))
            .RequireIdempotencyKey().Produces<InvoiceDetailView>(StatusCodes.Status201Created);
        api.MapGet("/invoices/{id:guid}", async (Guid id, HttpContext http, IInvoicingBillingService service) => Tenant(http) is { } tenant
            ? WithEtag(http, await service.GetAsync(tenant.TenantId, id, http.RequestAborted), x => x.Version) : Unauthorized(http))
            .Produces<InvoiceDetailView>();
        api.MapPost("/invoices/{id:guid}/validate", async (Guid id, HttpContext http, IInvoicingBillingService service) => Tenant(http) is { } tenant
            ? TryIfMatch(http, out var version, out var failure)
            ? WithEtag(http, await service.ValidateAsync(tenant.TenantId, id, version, http.RequestAborted), x => x.Version) : failure!
            : Unauthorized(http))
            .Produces<InvoiceDetailView>().IfMatch().Idempotent(WriteReasons.VersionGuarded);
        api.MapPost("/invoices/{id:guid}/submit-jobs",
            async (Guid id, ConfirmedAction command, HttpContext http, IInvoicingBillingService service, InvoiceDocumentReadService documents) =>
                await EnqueueProtected(id, command, http, documents,
                    (tenant, version, key) => FollowedAsync(http, id, false, service.EnqueueSubmitAsync(tenant, id, version, key, http.TraceIdentifier, http.RequestAborted)),
                    requireSensitiveConfirmation: false))
            .RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        api.MapPost("/invoices/{id:guid}/stage-capability-probe-jobs",
            async (Guid id, HttpContext http, IInvoicingBillingService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null
            ? TryIfMatch(http, out var version, out var failure)
            ? Accepted(await service.EnqueueStageCapabilityProbeAsync(tenant.TenantId, id, version,
                http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted))
            : failure! : MissingContext(http))
            .RequireGate(ApiGate.Elevated).RequireHostWorkspace().RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted).IfMatch();
        api.MapPost("/invoices/{id:guid}/reconcile-jobs",
            async (Guid id, HttpContext http, IInvoicingBillingService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null
            ? Accepted(await service.EnqueueReconcileAsync(tenant.TenantId, id, http.Request.Headers["Idempotency-Key"].ToString(),
                http.TraceIdentifier, http.RequestAborted))
            : MissingContext(http))
            .RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        api.MapPost("/invoices/{id:guid}/marketplace-delivery-jobs",
            async (Guid id, ConfirmedAction command, HttpContext http, IInvoicingBillingService service, InvoiceDocumentReadService documents) =>
                await EnqueueProtected(id, command, http, documents,
                    (tenant, _, key) => FollowedAsync(http, id, true, service.EnqueueDeliveryAsync(tenant, id, key, http.TraceIdentifier, http.RequestAborted)), false))
            .RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        // "Tekrar Dene": the document fetch (when missing) and the delivery of the invoice already issued; no new invoice.
        api.MapPost("/invoices/{id:guid}/delivery-retry-jobs",
            async (Guid id, ConfirmedAction command, HttpContext http, IInvoicingBillingService service, InvoiceDocumentReadService documents) =>
                await EnqueueProtected(id, command, http, documents,
                    (tenant, _, key) => FollowedAsync(http, id, true, service.RetryDeliveryAsync(tenant, id, key, http.TraceIdentifier, http.RequestAborted)), false))
            .RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        // Operator-only: removes (Trendyol) or confirms the removal of (Hepsiburada) the link a cancelled invoice left on one package.
        // It takes an explicit confirmation (no password: a signed-in session with the role is enough) and runs under the
        // server's budget, so a closed tab does not leave the state "being removed".
        api.MapPost("/invoices/{id:guid}/marketplace-link-revocations/{stateId:guid}", async (Guid id, Guid stateId, LinkRevocationRequest request, HttpContext http, IInvoicingBillingService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            if (request is not { Confirmed: true }) return Problem(http, new("EXPLICIT_CONFIRMATION_REQUIRED", "Fatura linkini kaldırmak için açık onay gerekir.", 422));
            var result = await service.RevokeMarketplaceLinkAsync(tenant.TenantId, id, stateId, http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted);
            return result.Succeeded ? Results.Ok(result.Value) : Problem(http, result.Error!);
        }).WithServerBudget().RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<MarketplaceLinkRevocationView>();
        api.MapPost("/invoices/{id:guid}/cancellation-jobs",
            async (Guid id, ConfirmedAction command, HttpContext http, IInvoicingBillingService service, InvoiceDocumentReadService documents) =>
                await EnqueueProtected(id, command, http, documents,
                    (tenant, version, key) => service.EnqueueCancellationAsync(tenant, id, version, key, http.TraceIdentifier, http.RequestAborted)))
            .RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        api.MapPost("/invoices/{id:guid}/documents/manual", UploadManualInvoiceDocumentAsync).DisableAntiforgery().RequireIdempotencyKey()
            .Produces<InvoiceDocumentUploadView>(StatusCodes.Status201Created).Produces<InvoiceDocumentUploadView>();
        api.MapPut("/invoices/{id:guid}/shopify-status", UpdateShopifyInvoiceStatusAsync).RequireIdempotencyKey().Produces<ShopifyInvoiceStatusView>();
        api.MapGet("/invoices/{invoiceId:guid}/documents/latest/content", async (Guid invoiceId, HttpContext http, InvoiceDocumentReadService documents, IInvoicingBillingService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var documentId = await documents.LatestDocumentIdAsync(tenant.TenantId, invoiceId, http.RequestAborted);
            return documentId is { } id ? Stream(await service.OpenDocumentAsync(tenant.TenantId, invoiceId, id, http.RequestAborted), http) : Problem(http, new("INVOICE_PDF_NOT_READY", "Faturanın PDF belgesi henüz arşivlenmedi.", 404));
        }).RequireGate(ApiGate.Working).ProducesFile("application/pdf", "image/jpeg", "image/png");
        api.MapGet("/invoices/{invoiceId:guid}/documents/{documentId:guid}/content",
            async (Guid invoiceId, Guid documentId, HttpContext http, IInvoicingBillingService service) => Tenant(http) is { } tenant
            ? Stream(await service.OpenDocumentAsync(tenant.TenantId, invoiceId, documentId, http.RequestAborted), http) : Unauthorized(http))
            .RequireGate(ApiGate.Working).ProducesFile("application/pdf", "image/jpeg", "image/png");
    }

    internal sealed record ShopifyInvoiceStatusCommand(string Status);
    private sealed record LinkRevocationRequest(bool Confirmed);

    // Confirms the workspace selection. Queuing the batch is bounded by the server's lifetime only: not by the
    // browser (a closed tab must not stop it midway) and not by the inline budget (a large batch may take longer
    // than it). The budget starts afterwards and bounds only the inline runs (see InlineExecutionBudget).
    internal static async Task<IResult> ConfirmWorkspaceAsync(InvoiceWorkspacePreviewConfirmRequest request, HttpContext http, IInvoicingBillingService service, IInvoiceInlineRunner inline)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } failure) return failure;
        var lifetime = http.RequestServices.GetRequiredService<IHostApplicationLifetime>();
        ServiceResult<InvoiceWorkspaceConfirmResult> result;
        try
        {
            result = await service.ConfirmWorkspaceInvoicesAsync(tenant.TenantId, request,
                http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, lifetime.ApplicationStopping);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return Problem(http, new("INLINE_BUDGET_EXHAUSTED", "Sunucu yeniden başlatılırken işlem yarıda kaldı; sonucu iş listesinden kontrol edin.", 503));
        }
        if (!result.Succeeded) return Problem(http, result.Error!);
        // Followed in Çalışanlar from here to the end of the last one, and told once in the bell. It never holds up the issuing.
        var runs = http.RequestServices.GetService<IInvoiceRunService>();
        var runId = runs is null ? null : await runs.StartAsync(tenant.TenantId, tenant.UserId, [.. result.Value!.Items
            .Where(item => item.Status == "QUEUED" && item.JobId is not null && item.InvoiceId is not null)
            .Select(item => new InvoiceRunStart(item.InvoiceId!.Value, item.JobId!.Value, item.Action == "DELIVERY_ONLY"))]);
        using var budget = new InlineExecutionBudget(lifetime, http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System);
        // These are immediate writes: the first queued jobs run now and are answered with their real outcome;
        // the rest stay QUEUED with their job ids for the worker.
        var items = await budget.RunAsync(result.Value!.Items,
            item => item.Status == "QUEUED" && item.JobId is not null && item.InvoiceId is not null,
            async (item, cancellationToken) =>
            {
                var outcome = await inline.RunAsync(tenant.TenantId, item.InvoiceId!.Value, item.JobId!.Value, budget.Deadline, cancellationToken);
                return item with { Status = outcome.Status == "IN_PROGRESS" ? "QUEUED" : outcome.Status, Message = outcome.Message, ErrorCode = outcome.ErrorCode };
            });
        if (runId is { } run) await runs!.SettleAsync(tenant.TenantId, run);
        return Results.Ok(new InvoiceWorkspaceConfirmResult(items, runId));
    }

    internal sealed record InvoiceWorkspaceManualStatusCommand(IReadOnlyList<Guid> PackageIds, string Status);

    // The owner's resend of one invoice is followed in Çalışanlar like a confirmed one (InvoiceRunPolicy).
    private static async Task<ServiceResult<Guid>> FollowedAsync(HttpContext http, Guid invoiceId, bool deliveryOnly, Task<ServiceResult<Guid>> enqueue)
    {
        var result = await enqueue;
        if (result.Succeeded && Tenant(http) is { } tenant && http.RequestServices.GetService<IInvoiceRunService>() is { } runs)
            await runs.StartAsync(tenant.TenantId, tenant.UserId, [new(invoiceId, result.Value, deliveryOnly)]);
        return result;
    }

    private static async Task<IResult> EnqueueProtected(Guid invoiceId, ConfirmedAction command, HttpContext http, InvoiceDocumentReadService documents, Func<Guid, long,
        string, Task<ServiceResult<Guid>>> enqueue, bool requireVersion = true, bool requireSensitiveConfirmation = true)
    {
        var tenant = Tenant(http); if (tenant is null) return Unauthorized(http);
        var missingKey = RequireIdempotency(http); if (missingKey is not null) return missingKey;
        var connection = await documents.ProviderConnectionOfInvoiceAsync(tenant.TenantId, invoiceId, http.RequestAborted);
        if (connection is null) return Problem(http, new("RESOURCE_NOT_FOUND", "Fatura kaydı bulunamadı.", 404));
        if (!requireSensitiveConfirmation || !IntegrationRuntimePolicy.RequiresSensitiveConfirmation(connection))
        {
            long stageVersion = 0;
            if (requireVersion && !TryIfMatch(http, out stageVersion, out var stageFailure)) return stageFailure!;
            return Accepted(await enqueue(tenant.TenantId, stageVersion, http.Request.Headers["Idempotency-Key"].ToString()));
        }
        // A live provider connection takes an explicit confirmation; no password: the signed-in session with the role is enough.
        if (!command.Confirmed) return Problem(http, new("EXPLICIT_CONFIRMATION_REQUIRED", "Dış mali işlem için açık onay zorunludur.", 422));
        long version = 0;
        if (requireVersion && !TryIfMatch(http, out version, out var failure)) return failure!;
        return Accepted(await enqueue(tenant.TenantId, version, http.Request.Headers["Idempotency-Key"].ToString()));
    }

    private static IResult Stream(ServiceResult<(Stream Content, string MimeType, string FileName)> result,
        HttpContext http)
    {
        if (!result.Succeeded) return Problem(http,
            result.Error!); http.Response.Headers.CacheControl = "private, no-store"; return Results.File(result.Value.Content,
            result.Value.MimeType, result.Value.FileName, enableRangeProcessing: false);
    }
    public sealed record ConfirmedAction(bool Confirmed);

    // The owner's "Sağlayıcıda Fatura Yok" (K2-6, 23 Dec 2026): Confirmed is the box he ticked ("E-Faturam'da baktım, bu fatura
    // kesilmemiş"); without it nothing is stated. SearchedByOrderNumber: he searched the portal by the order number (D-2).
    public sealed record NoRemoteInvoiceStatement(bool Confirmed, bool SearchedByOrderNumber = false);

    public static async Task<IResult> ConfirmNoRemoteInvoiceAsync(Guid orderId, NoRemoteInvoiceStatement? statement, HttpContext http, IInvoicingBillingService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } missingKey) return missingKey;
        if (statement is not { Confirmed: true })
            return Problem(http, new("NO_REMOTE_INVOICE_CONFIRMATION_REQUIRED", "E-Faturam portalında bakıp faturanın kesilmediğini onaylamanız gerekir.", 400));
        var result = await service.ConfirmNoRemoteInvoiceAsync(tenant.TenantId, orderId, http.TraceIdentifier, http.RequestAborted, statement.SearchedByOrderNumber, tenant.UserId);
        return result.Succeeded ? Results.Ok(new { confirmed = true }) : Problem(http, result.Error!);
    }

    // "Eski Faturayı Kullan": the difference the owner reads (it names the buyer: the owner and administrators only), then his decision.
    // Confirmed is the box he ticked; the two ids are those of the comparison he saw, so another pair is refused.
    // OldInvoiceNumber is what he read in the portal; needed only when the comparison has none.
    public sealed record OldInvoiceDecision(bool Confirmed, Guid OldInvoiceId, Guid NewInvoiceId, string? OldInvoiceNumber = null);

    public static async Task<IResult> CompareOldInvoiceAsync(Guid orderId, HttpContext http, IInvoicingBillingService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var result = await service.CompareOldInvoiceAsync(tenant.TenantId, orderId, http.RequestAborted);
        return result.Succeeded ? Results.Ok(result.Value) : Problem(http, result.Error!);
    }

    public static async Task<IResult> UseOldInvoiceAsync(Guid orderId, OldInvoiceDecision? decision, HttpContext http, IInvoicingBillingService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } missingKey) return missingKey;
        if (decision is not { Confirmed: true })
            return Problem(http, new("OLD_INVOICE_CONFIRMATION_REQUIRED", "Eski faturanın bu siparişin faturası olmasını onaylamanız gerekir.", 400));
        var result = await service.UseOldInvoiceAsync(tenant.TenantId, tenant.UserId, orderId, decision.OldInvoiceId, decision.NewInvoiceId, decision.OldInvoiceNumber, http.TraceIdentifier, http.RequestAborted);
        return result.Succeeded ? Results.Ok(result.Value) : Problem(http, result.Error!);
    }
}
