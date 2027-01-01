using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Caching.Memory;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Marketplace;

public static partial class MarketplaceEndpoints
{
    public static IEndpointRouteBuilder MapMarketplaceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1").WithArgumentErrorsAnswered().WithGates(ApiGate.SignedIn, ApiGate.Operations);
        MapConnectionEndpoints(api);
        MapConnectionMaintenanceEndpoints(api);
        MapPriceStockMonitorEndpoints(api);
        MapOperationalIssueEndpoints(api);
        MapSyncPolicyEndpoints(api);
        MapOrderEndpoints(api);
        MapOrderJobEndpoints(api);
        MapShipmentEndpoints(api);
        MapReturnEndpoints(api);
        MapInstantNotificationEndpoints(api);
        MapWebhookEndpoints(api);
        return endpoints;
    }

    private static void MapConnectionEndpoints(RouteGroupBuilder api)
    {
        api.MapGet("/connections", async (HttpContext http, IMarketplaceConnectionService service, int? limit, string? after) => Tenant(http) is { } tenant
            ? Results.Ok(await service.ListAsync(tenant.TenantId, PageSize(limit), after, http.RequestAborted)) : Unauthorized(http))
            .Produces<PageResult<ConnectionView>>();
        // The keys sent with a new connection are tested with it, and one that passes is open at once (ConnectionOpeningService).
        api.MapPost("/connections", async (CreateConnectionCommand command, HttpContext http, IMarketplaceConnectionService service, ConnectionOpeningService opening) =>
        {
            if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
            var result = await service.CreateAsync(tenant.TenantId, command, http.RequestAborted);
            if (result is { Succeeded: true, Value: { } created })
            {
                await AuditAsync(http, tenant, "CONNECTION_CREATED", created.Id, $"{created.PlatformCode}:{created.Environment}");
                result = ServiceResult<ConnectionView>.Ok(await opening.CheckCreatedAsync(tenant.TenantId, created, tenant.UserId, http.TraceIdentifier, http.RequestAborted));
            }
            return Created(result, "/api/v1/connections");
        }).WithServerBudget().RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<ConnectionView>(StatusCodes.Status201Created);
        api.MapGet("/connections/{id:guid}", async (Guid id, HttpContext http, IMarketplaceConnectionService service) => Tenant(http) is { } tenant ? WithEtag(http, await service.GetAsync(tenant.TenantId, id, http.RequestAborted), x => x.Version)
            : Unauthorized(http))
            .Produces<ConnectionView>();
        api.MapPatch("/connections/{id:guid}", UpdateConnectionAsync).Produces<ConnectionView>().IfMatch().Idempotent(WriteReasons.VersionGuarded);
        api.MapPut("/connections/{id:guid}/credential", SaveCredentialAsync)
            .WithServerBudget().RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<ConnectionView>().IfMatch();
        // Instant work below runs with the server's budget as http.RequestAborted, not the browser's connection.
        // The test is a job of the connection (queued, leased for this request, closed with its outcome): ConnectionTestInlineRunner.
        api.MapPost("/connections/{id:guid}/test-jobs", async (Guid id, HttpContext http, MarketplaceLookupQueryService lookups, ConnectionOpeningService opening) =>
        {
            if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
            var platform = await lookups.ConnectionPlatformAsync(tenant.TenantId, id, http.RequestAborted);
            if (platform is null) return Problem(http, new("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404));

            return Results.Ok(await opening.TestAndOpenAsync(tenant.TenantId, id, platform, tenant.UserId, http.TraceIdentifier, http.RequestAborted));
        }).WithServerBudget().RequireIdempotencyKey().Produces<JobExecutionResult>();
        // The first automatic price and stock send of a new store: what it changes, and its start before its hour (FirstSendService). It is called
        // off by switching the automatic price and stock sending off.
        api.MapGet("/connections/{id:guid}/first-send", async (Guid id, HttpContext http, IFirstSendService firstSend) =>
            Tenant(http) is { } tenant ? Result(await firstSend.GetAsync(tenant.TenantId, id, http.RequestAborted), Results.Ok) : Unauthorized(http)).Produces<FirstSendView>();
        api.MapPost("/connections/{id:guid}/first-send", async (Guid id, HttpContext http, IFirstSendService firstSend) =>
            Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Result(await firstSend.StartAsync(tenant.TenantId, id, tenant.UserId, http.RequestAborted), Results.Ok) : MissingContext(http))
            .WithServerBudget().RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<FirstSendView>();
    }

    private static void MapConnectionMaintenanceEndpoints(RouteGroupBuilder api)
    {
        // n11 cargo template names from the seller panel, offered as choices for the product create setting.
        api.MapGet("/connections/{id:guid}/n11-shipment-templates", async (Guid id, HttpContext http, MarketplaceLookupQueryService lookups, MarketplaceHub.Infrastructure.Adapters.N11.N11HttpClient n11) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var connection = await lookups.ConnectionStateAsync(tenant.TenantId, id, http.RequestAborted);
            if (connection is null || connection.PlatformCode != PlatformCodes.N11) return Problem(http, new("RESOURCE_NOT_FOUND", "N11 bağlantısı bulunamadı.", 404));
            if (connection.Status is not ("ACTIVE" or "VERIFIED")) return Problem(http, new("N11_CONNECTION_INACTIVE", "Kargo şablonları yalnız aktif veya doğrulanmış N11 bağlantısından okunur.", 409));
            var result = await n11.ShipmentTemplatesAsync(tenant.TenantId, id, http.RequestAborted);
            return result.IsSuccess ? Results.Ok(result.Value) : Problem(http, MarketplaceErrorStatus.ToServiceError(result.Error));
        }).LiveMarketplaceRead().Produces<IReadOnlyList<string>>();
        // "PttAVM REST Okuma Denemesi" (owner, 6 Dec 2026): at most three REST get-by-barcodes reads with the stored credential
        // (PttAvmRestReadProbe). The connection, its status and errors, the catalogue and offers stay untouched; the result is
        // answered and kept as one audit line (PTTAVM_REST_PROBE) and one API log line.
        api.MapPost("/connections/{id:guid}/pttavm-rest-probe", async (Guid id, HttpContext http, MarketplaceLookupQueryService lookups, MarketplaceHub.Infrastructure.Adapters.PttAvm.PttAvmRestReadProbe probe) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var platform = await lookups.ConnectionPlatformAsync(tenant.TenantId, id, http.RequestAborted);
            if (platform != PlatformCodes.PttAvm) return Problem(http, new("RESOURCE_NOT_FOUND", "PttAVM bağlantısı bulunamadı.", 404));
            var result = await probe.RunAsync(tenant.TenantId, id, http.RequestAborted);
            await AuditAsync(http, tenant, "PTTAVM_REST_PROBE", id, result.AuditReason());
            return Results.Ok(result);
        }).WithServerBudget().RequireGate(ApiGate.Elevated).NotIdempotent("each call makes up to three live PttAVM REST reads and records one audit line").Produces<MarketplaceHub.Infrastructure.Adapters.PttAvm.PttAvmRestProbeResult>();
        // "İlan Sayfa Boyutu Denemesi" (owner, 22 Dec 2026): the first 100 Hepsiburada listings read at 10, 50 and 100 a page
        // (HepsiburadaListingPageProbe, at most 13 GET reads). Nothing is written to Hepsiburada, the catalogue or the offers;
        // the result sets the page size of the next listing walks and is kept as one audit line. DELETE puts it back to 10.
        api.MapPost("/connections/{id:guid}/hepsiburada-listing-page-probe", async (Guid id, HttpContext http, HepsiburadaListingPageProbe probe) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var result = await probe.RunAsync(tenant.TenantId, id, http.RequestAborted);
            if (result is null) return Problem(http, new("RESOURCE_NOT_FOUND", "Hepsiburada bağlantısı bulunamadı.", 404));
            await AuditAsync(http, tenant, "HEPSIBURADA_LISTING_PAGE_PROBE", id, result.AuditReason());
            return Results.Ok(result);
        }).WithServerBudget().RequireGate(ApiGate.Elevated).RequireHostWorkspace().NotIdempotent("each call makes up to 13 live Hepsiburada listing reads and records one audit line")
            .Produces<HepsiburadaListingPageProbeResult>();
        api.MapDelete("/connections/{id:guid}/hepsiburada-listing-page-probe", async (Guid id, HttpContext http, HepsiburadaListingPageProbe probe) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (!await probe.ResetAsync(tenant.TenantId, id, http.RequestAborted)) return Problem(http, new("RESOURCE_NOT_FOUND", "Hepsiburada bağlantısı bulunamadı.", 404));
            await AuditAsync(http, tenant, "HEPSIBURADA_LISTING_PAGE_RESET", id, "sayfa 10");
            return Results.NoContent();
        }).RequireGate(ApiGate.Elevated).RequireHostWorkspace().Idempotent("sets the page size back to 10, the same whatever it was").Produces(StatusCodes.Status204NoContent);
        // Sipariş Masrafları: what an order of the shop's own store (Shopify) costs it; the reports take it from here.
        api.MapGet("/connections/{id:guid}/order-costs", async (Guid id, HttpContext http, StoreOrderCostsService costs) => Tenant(http) is { } tenant
            ? WithEtag(http, await costs.GetAsync(tenant.TenantId, id, http.RequestAborted), x => x.Version) : Unauthorized(http)).Produces<StoreOrderCostsView>();
        api.MapPut("/connections/{id:guid}/order-costs", async (Guid id, StoreOrderCostsCommand command, HttpContext http, StoreOrderCostsService costs) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (!TryIfMatch(http, out var version, out var failure)) return failure!;
            return WithEtag(http, await costs.SaveAsync(tenant.TenantId, tenant.UserId, id, version, command, http.TraceIdentifier, http.RequestAborted), x => x.Version);
        }).RequireGate(ApiGate.Elevated).Idempotent("sets the store's order costs to the values sent").Produces<StoreOrderCostsView>().IfMatch();
        // Mağaza Masrafları: the commission, cargo and service fee a workspace typed for its own deal with a marketplace; every costing takes them from here.
        api.MapGet("/connections/cost-figures", async (HttpContext http, StoreCostFiguresService figures) => Tenant(http) is { } tenant
            ? Results.Ok(await figures.ListAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http)).Produces<StoreCostFiguresListView>();
        api.MapGet("/connections/{id:guid}/cost-figures", async (Guid id, HttpContext http, StoreCostFiguresService figures) => Tenant(http) is { } tenant
            ? WithEtag(http, await figures.GetAsync(tenant.TenantId, id, http.RequestAborted), x => x.Version) : Unauthorized(http)).Produces<StoreCostFiguresView>();
        api.MapPut("/connections/{id:guid}/cost-figures", async (Guid id, StoreCostFiguresCommand command, HttpContext http, StoreCostFiguresService figures) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            // Without If-Match, or with the "v0" the GET answered, the page saw nothing saved yet; the service refuses it once something is.
            var expected = OptionalIfMatch(http, out var malformed, unsaved: true);
            if (malformed is not null) return malformed;
            return WithEtag(http, await figures.SaveAsync(tenant.TenantId, tenant.UserId, id, expected, command, http.TraceIdentifier, http.RequestAborted), x => x.Version);
        }).RequireGate(ApiGate.Elevated).Idempotent("sets the store's cost figures to the values sent").Produces<StoreCostFiguresView>().IfMatch(required: false);
        api.MapPut("/connections/{id:guid}/active", SetConnectionActiveAsync).WithServerBudget().RequireIdempotencyKey().Produces<ConnectionView>().IfMatch();
        api.MapPost("/connections/{id:guid}/initial-data-sync-jobs", async (Guid id, HttpContext http, IMarketplaceConnectionService service) =>
        {
            if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
            if (!TryIfMatch(http, out var version, out var failure)) return failure!;
            return Accepted(await service.EnqueueInitialDataSyncAsync(tenant.TenantId, id, http.Request.Headers["Idempotency-Key"].ToString(), version, http.TraceIdentifier, http.RequestAborted));
        }).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted).IfMatch();
        api.MapGet("/connections/{id:guid}/deep-delete", async (Guid id, HttpContext http, IOperationalDataMaintenanceService service) => Tenant(http) is { } tenant
            ? Result(await service.DeletePreviewAsync(tenant.TenantId, id, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .RequireGate(ApiGate.Elevated).Produces<ConnectionDeletePreviewView>();
        api.MapPost("/connections/{id:guid}/deep-delete", DeepDeleteConnectionAsync).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<OperationalDataResetView>().IfMatch();
        api.MapGet("/connections/{id:guid}/full-reset", async (Guid id, HttpContext http, IOperationalDataMaintenanceService service) => Tenant(http) is { } tenant
            ? Result(await service.FullResetAsync(tenant.TenantId, id, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .RequireGate(ApiGate.Elevated).Produces<ConnectionFullResetView>();
        api.MapPost("/connections/{id:guid}/full-reset", FullResetConnectionAsync).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<ConnectionFullResetView>().IfMatch();
        // Paneli Tamamen Sıfırla (owner and administrators only, RoleAuthorizationMiddleware): the session that asks stays signed in.
        api.MapGet("/settings/factory-reset", async (HttpContext http, IPanelFactoryResetService service) => Tenant(http) is { } tenant ? Result(await service.GetAsync(tenant.TenantId, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .RequireGate(ApiGate.Elevated).Produces<PanelFactoryResetView>();
        api.MapPost("/settings/factory-reset", FactoryResetAsync).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<PanelFactoryResetView>();
        api.MapGet("/connections/{id:guid}/capabilities", async (Guid id, HttpContext http, IMarketplaceConnectionService service) => Tenant(http) is { } tenant
            ? Result(await service.CapabilitiesAsync(tenant.TenantId, id, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .Produces<IReadOnlyList<CapabilityView>>();
        api.MapPost("/connections/{id:guid}/sync-policies/{resourceType}/runs", async (Guid id, string resourceType, HttpContext http, IScheduledJobProducer producer) =>
            Tenant(http) is { } tenant && RequireIdempotency(http) is null
                ? Accepted(await producer.RunNowAsync(tenant.TenantId, id, resourceType, OperationCorrelation(http), http.RequestAborted))
                : MissingContext(http)).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
    }

    private static void MapPriceStockMonitorEndpoints(RouteGroupBuilder api)
    {
        // G: the automatic price/stock pipeline of every connection, and the kill switch that turns it off everywhere.
        api.MapGet("/price-stock-monitor", async (HttpContext http, IPriceStockMonitorService service) => Tenant(http) is { } tenant ? Results.Ok(await service.MonitorAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http))
            .Produces<PriceStockMonitorView>();
        // API Sağlığı: per connection, the key / schedule lag / error rate / quota / queue age / webhook signals from stored data.
        api.MapGet("/api-health-signals", async (HttpContext http, IApiHealthSignalsService service) => Tenant(http) is { } tenant ? Results.Ok(await service.SignalsAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http))
            .Produces<ApiHealthSignalsView>();
        // The lists behind the monitor's and the health cells' numbers for one connection (İşlem Takibi detail windows), read-only.
        api.MapGet("/price-stock-monitor/{connectionId:guid}/invalid-offers", async (Guid connectionId, HttpContext http, IPriceStockMonitorService service, string? search, string? reason, int? page, int? pageSize) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var request = NumberedPageRequest.From(page, pageSize);
            return Result(await service.InvalidOffersAsync(tenant.TenantId, connectionId, search, reason, request.Page, request.PageSize, http.RequestAborted), Results.Ok);
        }).Produces<PriceStockInvalidOffersView>();
        // "Sorun Yok" in the same window (owner and administrators): the offers' open issues are resolved in the panel; nothing is sent.
        api.MapPost("/price-stock-monitor/{connectionId:guid}/invalid-offers/no-problem", async (Guid connectionId, PriceStockOfferNoProblemCommand command, HttpContext http, IPriceStockMonitorService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            return Result(await service.MarkOffersNoProblemAsync(tenant.TenantId, connectionId, command.VariantIds, tenant.UserId, OperationCorrelation(http), http.RequestAborted), Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<PriceStockOfferNoProblemView>().Idempotent("resolves the named offers' open issues; a repeat finds them closed and changes nothing");
        api.MapGet("/price-stock-monitor/{connectionId:guid}/failed-pushes", async (Guid connectionId, HttpContext http, IPriceStockMonitorService service, string? kind, int? page, int? pageSize) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var request = NumberedPageRequest.From(page, pageSize);
            return Result(await service.FailedPushesAsync(tenant.TenantId, connectionId, kind, request.Page, request.PageSize, http.RequestAborted), Results.Ok);
        }).Produces<PriceStockFailedPushesView>();
        api.MapGet("/price-stock-monitor/{connectionId:guid}/lost-links", async (Guid connectionId, HttpContext http, IPriceStockMonitorService service, string? health, int? page, int? pageSize, string? productIds) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var request = NumberedPageRequest.From(page, pageSize);
            return Result(await service.LostLinksAsync(tenant.TenantId, connectionId, health, request.Page, request.PageSize, http.RequestAborted,
                LostLinkProducts(productIds)), Results.Ok);
        }).Produces<PriceStockLostLinksView>();
        // Stage 2 of the problem lifecycle (owner, 2 Dec 2026): "Görüldü", its "Geri Al" and "Eşleştirmeyi Kaldır" on the
        // lost-links rows (owner and administrators). Panel records only; nothing is sent to the marketplace.
        api.MapPost("/price-stock-monitor/{connectionId:guid}/lost-links/acknowledge", async (Guid connectionId, PriceStockLostLinksCommand command, HttpContext http, IPriceStockMonitorService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            return Result(await service.AcknowledgeLostLinksAsync(tenant.TenantId, connectionId, command.VariantIds, false, tenant.UserId, OperationCorrelation(http), http.RequestAborted), Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<PriceStockLostLinksAcknowledgeView>().Idempotent("marks the named links seen; a repeat finds them marked and changes nothing");
        api.MapPost("/price-stock-monitor/{connectionId:guid}/lost-links/acknowledge/clear", async (Guid connectionId, PriceStockLostLinksCommand command, HttpContext http, IPriceStockMonitorService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            return Result(await service.AcknowledgeLostLinksAsync(tenant.TenantId, connectionId, command.VariantIds, true, tenant.UserId, OperationCorrelation(http), http.RequestAborted), Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<PriceStockLostLinksAcknowledgeView>().Idempotent("clears the named links' marks; a repeat finds none and changes nothing");
        // "Eşleştirmeyi Dene" (owner, 25 Dec 2026): one lookup of the named broken links, which cuts those the marketplace does not hold when CutNotFound says so; nothing is written there.
        api.MapPost("/price-stock-monitor/{connectionId:guid}/lost-links/lookup", async (Guid connectionId, PriceStockLostLinksLookupCommand command, HttpContext http, ILostLinkLookupService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            return Result(await service.RequestAsync(tenant.TenantId, tenant.UserId, connectionId, command.VariantIds, command.CutNotFound, OperationCorrelation(http), http.RequestAborted), Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<PriceStockLostLinksLookupView>()
            .Idempotent("asks about the named broken links once; a repeat answers with the open lookup, or asks nothing within the lookup spacing");
        // The same press on a product's variants without a link there: Ürün Eşleme for these variants alone.
        api.MapPost("/price-stock-monitor/{connectionId:guid}/unmatched-variants/lookup", async (Guid connectionId, PriceStockLostLinksCommand command, HttpContext http, ILostLinkLookupService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            return Result(await service.RequestMatchAsync(tenant.TenantId, tenant.UserId, connectionId, command.VariantIds, OperationCorrelation(http), http.RequestAborted), Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<PriceStockLostLinksLookupView>()
            .Idempotent("looks for the named unmatched variants once; a repeat answers with the open lookup, or asks nothing within the lookup spacing");
        api.MapPost("/price-stock-monitor/{connectionId:guid}/lost-links/unlink", async (Guid connectionId, PriceStockLostLinksCommand command, HttpContext http, IPriceStockMonitorService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            return Result(await service.UnlinkLostLinksAsync(tenant.TenantId, connectionId, command.VariantIds, tenant.UserId, OperationCorrelation(http), http.RequestAborted), Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<PriceStockLostLinksUnlinkView>().Idempotent("removes the named broken links; a repeat finds them removed and changes nothing");
        api.MapPost("/price-stock-monitor/{connectionId:guid}/lost-links/unlink/undo", async (Guid connectionId, PriceStockLostLinksCommand command, HttpContext http, IPriceStockMonitorService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            return Result(await service.RelinkLostLinksAsync(tenant.TenantId, connectionId, command.VariantIds, tenant.UserId, OperationCorrelation(http), http.RequestAborted), Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<PriceStockLostLinksUnlinkView>().Idempotent("restores the named removed links; a repeat finds none removed and changes nothing");
    }

    // The cards a lost-links read is narrowed to, comma separated; an id that is not one, or more cards than the read takes, is refused (400).
    internal const int LostLinkProductLimit = 200;
    internal static Guid[]? LostLinkProducts(string? productIds)
    {
        if (string.IsNullOrWhiteSpace(productIds)) return null;
        var ids = productIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(id => Guid.TryParse(id, out var value) ? value : throw new RequestArgumentException("productIds ürün kimliklerinden oluşmalıdır."))
            .Distinct().ToArray();
        return ids.Length <= LostLinkProductLimit ? ids : throw new RequestArgumentException($"productIds en çok {LostLinkProductLimit} ürün alır.");
    }

    private static void MapOperationalIssueEndpoints(RouteGroupBuilder api)
    {
        // Stage 3: a connection's problem records (open or history) and the owner's "Görüldü" / "Çözüldü İşaretle".
        api.MapGet("/connections/{connectionId:guid}/issues", async (Guid connectionId, HttpContext http, IOperationalIssueService service, string? state, int? page, int? pageSize) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var request = NumberedPageRequest.From(page, pageSize);
            return Result(await service.ListAsync(tenant.TenantId, connectionId, state, request.Page, request.PageSize, http.RequestAborted), Results.Ok);
        }).Produces<OperationalIssuesView>();
        // Stage 4: İşlem Takibi › Sorunlar (every connection's problems) and the one count every counter reads.
        api.MapGet("/operational-issues", async (HttpContext http, IOperationalProblemService service, string? tab, string? platform, string? kind, Guid? connectionId, int? page, int? pageSize) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var request = NumberedPageRequest.From(page, pageSize);
            return Results.Ok(await service.ListAsync(tenant.TenantId, new OperationalProblemQuery(tab, platform, kind, connectionId, request.Page, request.PageSize), http.RequestAborted));
        }).Produces<OperationalProblemsView>();
        api.MapGet("/operational-issues/counts", async (HttpContext http, IOperationalProblemService service) =>
            Tenant(http) is { } tenant ? Results.Ok(await service.CountsAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http)).Produces<OperationalProblemCountsView>();
        api.MapGet("/operational-issues/elsewhere", async (HttpContext http, IOperationalProblemService service) =>
            Tenant(http) is { } tenant ? Results.Ok(await service.ElsewhereAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http)).Produces<IReadOnlyList<ProblemElsewhereView>>();
        api.MapPost("/operational-issues/{issueId:guid}/acknowledge", async (Guid issueId, HttpContext http, IOperationalIssueService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            return Result(await service.AcknowledgeAsync(tenant.TenantId, issueId, false, tenant.UserId, OperationCorrelation(http), http.RequestAborted), Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<OperationalIssueView>().Idempotent("marks the issue seen; a repeat finds it marked");
        api.MapPost("/operational-issues/{issueId:guid}/acknowledge/clear", async (Guid issueId, HttpContext http, IOperationalIssueService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            return Result(await service.AcknowledgeAsync(tenant.TenantId, issueId, true, tenant.UserId, OperationCorrelation(http), http.RequestAborted), Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<OperationalIssueView>().Idempotent("clears the issue's mark; a repeat finds none");
        api.MapPost("/operational-issues/{issueId:guid}/resolve", async (Guid issueId, HttpContext http, IOperationalIssueService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            return Result(await service.ResolveAsync(tenant.TenantId, issueId, tenant.UserId, OperationCorrelation(http), http.RequestAborted), Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<OperationalIssueView>().Idempotent("closes the issue; a repeat finds it closed");
        api.MapGet("/api-health-signals/{connectionId:guid}/attempts",
            async (Guid connectionId, HttpContext http, IApiHealthSignalsService service, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "class")] string? attemptClass, int? page, int? pageSize) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var request = NumberedPageRequest.From(page, pageSize);
            return Result(await service.AttemptsAsync(tenant.TenantId, connectionId, attemptClass, request.Page, request.PageSize, http.RequestAborted), Results.Ok);
        }).Produces<ApiHealthAttemptsView>();
        api.MapPost("/price-stock-monitor/emergency-stop", async (HttpContext http, IPriceStockMonitorService service) =>
        {
            if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
            return Results.Ok(await service.StopAllAutomaticWritesAsync(tenant.TenantId, tenant.UserId, OperationCorrelation(http), http.RequestAborted));
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<PriceStockEmergencyStopView>();
    }

    private static void MapSyncPolicyEndpoints(RouteGroupBuilder api)
    {
        api.MapGet("/connections/{id:guid}/sync-policies", async (Guid id, HttpContext http, IMarketplaceConnectionService service) => Tenant(http) is { } tenant
            ? Result(await service.SyncPoliciesAsync(tenant.TenantId, id, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .Produces<IReadOnlyList<SyncPolicyView>>();
        // Yazma Durumu (ARC-012): whether each external write of the connection would go now, and every gate that holds it. Reads only.
        api.MapGet("/connections/{id:guid}/write-permission", async (Guid id, HttpContext http, IWritePermissionService service) => Tenant(http) is { } tenant
            ? Result(await service.DiagnoseAsync(tenant.TenantId, id, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .Produces<WritePermissionView>();
        api.MapPut("/connections/{id:guid}/sync-policies/{resourceType}", async (Guid id, string resourceType, UpdateSyncPolicyCommand command, HttpContext http, IMarketplaceConnectionService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http); var expected = OptionalIfMatch(http, out var malformed); if (malformed is not null) return malformed;
            var result = await service.UpsertSyncPolicyAsync(tenant.TenantId, id, resourceType, expected, command, http.RequestAborted, RoleAuthorizationMiddleware.IsElevated(tenant.Role), tenant.UserId);
            if (result.Error is { Code: "PERMISSION_DENIED" or "SYNC_CADENCE_LOCKED" } denied) return Problem(http, denied);
            return Result(result, value => { http.Response.Headers.ETag = $"\"v{value.Version}\""; return Results.Ok(value); });
        }).Produces<SyncPolicyView>().IfMatch(required: false).Idempotent(WriteReasons.Replaces);
        // The automatic price/stock pair switched as one: both policies' versions are checked and both saved in one
        // transaction (two parallel PUTs left a pair half open on 18 Nov). The versions travel in the body, so a repeat is
        // refused as stale (412). The single-policy PUT above stays for older panels.
        api.MapPut("/connections/{id:guid}/external-write-group", async (Guid id, UpdateExternalWriteGroupCommand command, HttpContext http, IMarketplaceConnectionService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var result = await service.UpdateExternalWriteGroupAsync(tenant.TenantId, id, command, http.RequestAborted, RoleAuthorizationMiddleware.IsElevated(tenant.Role), tenant.UserId);
            if (result.Error is { Code: "PERMISSION_DENIED" } denied) return Problem(http, denied);
            return Result(result, Results.Ok);
        }).RequireGate(ApiGate.Elevated).Produces<IReadOnlyList<SyncPolicyView>>().Idempotent(WriteReasons.VersionGuarded);
        // Owner rule of 18 Nov 2026: a linked variant without an offer goes at the panel price. The read-only counts the
        // switch's confirmation shows, and the owner's opening of the missing offers (marked as sent: nothing goes out).
        api.MapGet("/connections/{id:guid}/panel-price-offers", async (Guid id, HttpContext http, IInventoryService service) =>
            Tenant(http) is { } tenant ? Result(await service.PanelPriceOfferPreviewAsync(tenant.TenantId, id, http.RequestAborted), Results.Ok) : Unauthorized(http)).Produces<PanelPriceOfferPreview>();
        api.MapPost("/connections/{id:guid}/panel-price-offers", async (Guid id, HttpContext http, IInventoryService service) =>
            Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Result(await service.OpenPanelPriceOffersAsync(tenant.TenantId, tenant.UserId, id, http.RequestAborted), Results.Ok) : MissingContext(http))
            .RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<PanelPriceOffersOpened>();
    }

    private static void MapOrderEndpoints(RouteGroupBuilder api)
    {
        api.MapGet("/orders",
            async (HttpContext http, IMarketplaceSalesService service, int? limit, int? page, string? after, string? status, string? search, string? platform, string? platforms, string? listing, string? cargo, string? invoice, string? invoiceType,
                string? invoiceRegion, DateTimeOffset? dateFrom, DateTimeOffset? dateTo, string? sort, bool? labelPrinted, DateTimeOffset? cancelFrom, DateTimeOffset? cancelTo, bool? partialCancel, bool? micro, bool? resentNotShipped) =>
            Tenant(http) is { } tenant
                ? Results.Ok(PersonalDataVisibility.ForRole(InvoiceLinkVisibility.ForRole(await service.OrdersAsync(tenant.TenantId, PageSize(limit), PageNumber(page), after,
                    OrderQuery(tenant.Role, status, search, platform, platforms, listing, cargo, invoice, invoiceType, invoiceRegion, dateFrom, dateTo, sort, labelPrinted, cancelFrom, cancelTo, partialCancel, micro, resentNotShipped),
                    http.RequestAborted),
                    tenant.Role),
                    tenant.Role))
                : Unauthorized(http)).Produces<PageResult<OrderListView>>();
        // Records that a shipping label of the order was printed, so every computer sees it.
        // 409 LABEL_BLOCKED_BY_INVOICE while a micro-export (or unknown export) order's invoice must come first (SK-1).
        api.MapPost("/orders/{id:guid}/label-printed", async (Guid id, HttpContext http, IMarketplaceSalesService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var marked = await service.MarkLabelPrintedAsync(tenant.TenantId, id, http.RequestAborted);
            if (!marked.Succeeded) return Problem(http, marked.Error!);
            return marked.Value ? Results.NoContent() : Results.NotFound();
        }).RequireGate(ApiGate.Working).Produces(StatusCodes.Status204NoContent).Idempotent("marks the order's label printed; a repeat marks it again");
        // A bulk print's record (at most LabelsPrintedCommand.Maximum orders): one gate read for all; the orders held while
        // their invoice must come first come back in Refused with their reason, the rest are marked.
        api.MapPost("/orders/label-printed", async (LabelsPrintedCommand command, HttpContext http, IMarketplaceSalesService service) =>
            Tenant(http) is { } tenant
                ? EndpointHelpers.Result(http, await service.MarkLabelsPrintedAsync(tenant.TenantId, command, http.RequestAborted))
                : Unauthorized(http)).RequireGate(ApiGate.Working).Produces<LabelsPrintedResult>().Idempotent("marks the orders' labels printed; a repeat marks them again");
        // Tab counters for the same filters as GET /orders (the status tab itself is ignored).
        // cards=true (the Siparişler page): the answer also carries the Yeniden Gönderim and Mikro İhracat cards (Cards), each
        // counted as tabs=RESENT&resentNotShipped=true and tabs=PENDING&micro=true count it, in one request instead of three.
        api.MapGet("/orders/summary",
            async (HttpContext http, IMarketplaceSalesService service, string? search, string? platform, string? platforms, string? listing, string? cargo, string? invoice, string? invoiceType, string? invoiceRegion, DateTimeOffset? dateFrom,
                DateTimeOffset? dateTo, bool? labelPrinted, string? tabs, DateTimeOffset? cancelFrom, DateTimeOffset? cancelTo, bool? partialCancel, bool? micro, bool? resentNotShipped, bool? cards) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var query = OrderQuery(tenant.Role, null, search, platform, platforms, listing, cargo, invoice, invoiceType, invoiceRegion, dateFrom, dateTo, null, labelPrinted, cancelFrom, cancelTo, partialCancel, micro, resentNotShipped);
            var tabList = string.IsNullOrWhiteSpace(tabs) ? null : tabs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            // Every caller shares an identical answer while no order, package, claim or store of the tenant changed.
            if (cards != true) return Results.Ok(await service.OrderSummaryAsync(tenant.TenantId, query, http.RequestAborted, tabList, allowCached: true));
            var resentCard = OrderQuery(tenant.Role, null, null, null, null, null, null, null, null, null, null, null, null, null, resentNotShipped: true);
            var microCard = OrderQuery(tenant.Role, null, null, null, null, null, null, null, null, null, null, null, null, null, microExport: true);
            return Results.Ok(await service.OrderSummaryWithCardsAsync(tenant.TenantId, query, tabList, resentCard, microCard, http.RequestAborted));
        }).Produces<OrderSummaryView>();
        // Orders per platform and cargo choice for the same filters as GET /orders, status tab included.
        api.MapGet("/orders/facets",
            async (HttpContext http, IMarketplaceSalesService service, string? status, string? search, string? platform, string? platforms, string? listing, string? cargo, string? invoice, string? invoiceType, string? invoiceRegion,
                DateTimeOffset? dateFrom, DateTimeOffset? dateTo, bool? labelPrinted, DateTimeOffset? cancelFrom, DateTimeOffset? cancelTo, bool? partialCancel, bool? micro, bool? resentNotShipped) =>
            Tenant(http) is { } tenant
                ? Results.Ok(await service.OrderFacetsAsync(tenant.TenantId,
                    OrderQuery(tenant.Role, status, search, platform, platforms, listing, cargo, invoice, invoiceType, invoiceRegion, dateFrom, dateTo, null, labelPrinted, cancelFrom, cancelTo, partialCancel, micro, resentNotShipped),
                    http.RequestAborted))
                : Unauthorized(http)).Produces<OrderFacetsView>();
    }

    private static void MapOrderJobEndpoints(RouteGroupBuilder api)
    {
        api.MapPost("/orders/shopify-csv-import", ImportShopifyOrdersAsync).DisableAntiforgery().RequireIdempotencyKey().Produces<ShopifyOrderCsvImportResult>();
        api.MapGet("/orders/product-image", async (HttpContext http, IMarketplaceSalesService service, string? barcode, Guid? connectionId, string? productName, string? size) => Tenant(http) is { } tenant
            ? Result(await service.ProductImageAsync(tenant.TenantId, barcode, http.TraceIdentifier, http.RequestAborted, connectionId, productName), value => Results.Redirect(size == "thumb" ? ProductImageThumbnailUrl(value) : value))
            : Unauthorized(http))
            .LiveMarketplaceRead().Produces(StatusCodes.Status302Found);
        api.MapGet("/orders/{id:guid}", async (Guid id, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant ? WithEtag(http, PersonalDataVisibility.ForRole(InvoiceLinkVisibility.ForRole(await service.OrderAsync(tenant.TenantId, id, http.RequestAborted), tenant.Role), tenant.Role), x => x.Version) : Unauthorized(http)).Produces<OrderDetailView>();
        api.MapGet("/orders/{id:guid}/finance", async (Guid id, HttpContext http, MarketplaceLookupQueryService lookups, IOrderFinancePort finance, TimeProvider clock) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var order = await lookups.FindOrderFinanceTargetAsync(tenant.TenantId, id, http.RequestAborted);
            if (order is null) return Problem(http, new("RESOURCE_NOT_FOUND", "Sipariş bulunamadı.", 404));
            var platform = await lookups.ConnectionPlatformAsync(tenant.TenantId, order.ConnectionId, http.RequestAborted);
            if (platform != PlatformCodes.Pazarama) return Problem(http, new("ORDER_FINANCE_UNSUPPORTED", "Finans bilgisi yalnız Pazarama siparişlerinde okunur.", 422));
            var now = clock.GetUtcNow();
            var context = new AdapterContext(tenant.TenantId, order.ConnectionId, http.TraceIdentifier, $"order-finance:{id:N}", now.AddMinutes(1), Operation: IntegrationOperation.Manual);
            var result = await finance.GetOrderFinanceAsync(context, order.OrderNumber, order.OrderedAt.AddDays(-1), now.AddDays(1), http.RequestAborted);
            return result.IsSuccess
                ? Results.Ok(new { readAt = now, transactions = result.Value!.Transactions, commissionInvoices = result.Value.CommissionInvoices })
                : Problem(http, MarketplaceErrorStatus.ToServiceError(result.Error));
        }).LiveMarketplaceRead().Produces<OrderFinanceView>();
        api.MapPut("/orders/{id:guid}/shopify-status", UpdateShopifyOrderStatusAsync).RequireIdempotencyKey().Produces<ShopifyOrderStatusResult>().IfMatch();
        api.MapPost("/orders/{id:guid}/instant-process", async (Guid id, HttpContext http, MarketplaceLookupQueryService lookups, IMarketplaceSalesService service, IInstantOrderReadRunner orderReads) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingContext) return missingContext;
            return await InstantProcessOrderAsync(id, tenant, http, lookups, service, orderReads, http.RequestAborted);
        }).WithServerBudget().RequireIdempotencyKey().Produces<ShipmentView>();
        api.MapPost("/connections/{connectionId:guid}/order-sync-jobs", async (Guid connectionId, OrderSyncCommand command, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Accepted(await service.EnqueueOrderSyncAsync(tenant.TenantId, connectionId, command.ExternalOrderId, command.Full, http.TraceIdentifier, http.RequestAborted, command.PackageNumber)) : MissingContext(http)).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        api.MapPost("/connections/{connectionId:guid}/product-sync-jobs", async (Guid connectionId, bool? full, bool? newOnly, bool? existingOnly, bool? mappingOnly, bool? optionsOnly, bool? includeArchived, bool? includeDrafts, bool? includePendingApproval, bool? updateExistingProducts, bool? updatePrices, bool? updateStock, bool? updateExistingPricesAndStock, string? lookup, bool? mappingPreview, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Accepted(await service.EnqueueProductSyncAsync(tenant.TenantId, connectionId, full == true, newOnly == true, existingOnly == true, mappingOnly == true, optionsOnly == true, includeArchived == true, includeDrafts == true, includePendingApproval == true, updateExistingProducts, (updatePrices ?? updateExistingPricesAndStock) == true, (updateStock ?? updateExistingPricesAndStock) == true, lookup, http.TraceIdentifier, http.RequestAborted, mappingPreview == true)) : MissingContext(http)).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        api.MapPost("/connections/{connectionId:guid}/stage-test-order-jobs", async (Guid connectionId, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Accepted(await service.EnqueueStageTestOrderAsync(tenant.TenantId, tenant.UserId, connectionId, http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted)) : MissingContext(http)).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        api.MapPost("/connections/{connectionId:guid}/catalog-structure-runs", async (Guid connectionId, string? mode, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Result(await service.EnqueueCatalogStructureAsync(tenant.TenantId, connectionId, mode ?? "PREVIEW", http.TraceIdentifier, http.RequestAborted), value => Results.Accepted($"/api/v1/catalog-structure-runs/{value.Id:D}", value)) : MissingContext(http)).RequireIdempotencyKey().Produces<CatalogStructureRunView>(StatusCodes.Status202Accepted);
        api.MapGet("/connections/{connectionId:guid}/catalog-structure-runs", async (Guid connectionId, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant ? Results.Ok(await service.CatalogStructureRunsAsync(tenant.TenantId, connectionId, http.RequestAborted)) : Unauthorized(http)).Produces<IReadOnlyList<CatalogStructureRunView>>();
        api.MapGet("/catalog-structure-runs/{id:guid}", async (Guid id, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant ? Result(await service.CatalogStructureRunAsync(tenant.TenantId, id, http.RequestAborted), Results.Ok) : Unauthorized(http)).Produces<CatalogStructureRunView>();
        api.MapPost("/connections/{connectionId:guid}/reference-sync-jobs", async (Guid connectionId, string? resourceType, string? parentExternalId, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Accepted(await service.EnqueueReferenceSyncAsync(tenant.TenantId, connectionId, resourceType ?? "CATEGORIES", parentExternalId, http.TraceIdentifier, http.RequestAborted)) : MissingContext(http)).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
    }

    private static void MapShipmentEndpoints(RouteGroupBuilder api)
    {
        api.MapPost("/orders/{id:guid}/packages", async (Guid id, OrderPackageCreateRequest command, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? TryIfMatch(http, out var version, out var failure) ? Result(await service.CreateOrderPackageInstantAsync(tenant.TenantId, id, version, command, http.Request.Headers["Idempotency-Key"].ToString(), OperationCorrelation(http), http.RequestAborted), Results.Ok) : failure! : MissingContext(http)).WithServerBudget().RequireIdempotencyKey().Produces<CreateOrderPackageResult>().IfMatch();
        api.MapGet("/shipments", async (HttpContext http, IMarketplaceSalesService service, int? limit, string? after, string? status) => Tenant(http) is { } tenant ? Results.Ok(await service.ShipmentsAsync(tenant.TenantId, PageSize(limit), after, status, http.RequestAborted)) : Unauthorized(http)).Produces<PageResult<ShipmentView>>();
        api.MapGet("/shipments/{id:guid}", async (Guid id, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant ? Result(await service.ShipmentAsync(tenant.TenantId, id, http.RequestAborted), value => { http.Response.Headers.ETag = $"\"v{value.Package.Version}\""; return Results.Ok(value); }) : Unauthorized(http)).Produces<ShipmentDetailView>();
        api.MapGet("/shipments/{id:guid}/changeable-cargo-companies", async (Guid id, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant ? Result(await service.ChangeableCargoCompaniesAsync(tenant.TenantId, id, OperationCorrelation(http), http.RequestAborted), Results.Ok) : Unauthorized(http)).LiveMarketplaceRead().Produces<IReadOnlyList<RemoteCargoCompany>>();
        api.MapGet("/shipments/{id:guid}/documents/{documentId:guid}/content", async (Guid id, Guid documentId, HttpContext http, MarketplaceLookupQueryService lookups, IPrivateFileStorage storage) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var asset = await lookups.FindShipmentDocumentFileAsync(tenant.TenantId, id, documentId, http.RequestAborted);
            if (asset is null) return Problem(http, new("SHIPMENT_DOCUMENT_NOT_FOUND", "Gönderi belgesi bulunamadı.", 404));
            var content = await storage.OpenReadAsync(tenant.TenantId, asset.RelativePath, http.RequestAborted);
            return Results.File(content, asset.MimeType, asset.OriginalNameSafe ?? "shipment-label.zpl", enableRangeProcessing: true);
        }).RequireGate(ApiGate.Operations).ProducesFile("application/pdf", "application/zpl", "text/plain", "image/png", "image/jpeg");
        // INVOICED tells the marketplace the package's invoice number: like issuing and sending an invoice, it is for
        // the owner and administrators (the role gate leaves the other package actions to operations).
        api.MapPost("/shipments/{id:guid}/actions", async (Guid id, ShipmentActionCommand command, HttpContext http, IMarketplaceSalesService service) =>
        {
            if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
            if (string.Equals(command.Action?.Trim(), "INVOICED", StringComparison.OrdinalIgnoreCase) && !RoleAuthorizationMiddleware.IsElevated(tenant.Role))
                return Problem(http, new("PERMISSION_DENIED", "Pazaryerine fatura bilgisi göndermek yalnız sahip ve yöneticiler içindir.", 403));
            return TryIfMatch(http, out var version, out var failure)
                ? Accepted(await service.EnqueueShipmentActionAsync(tenant.TenantId, id, version, command, http.Request.Headers["Idempotency-Key"].ToString(), OperationCorrelation(http), http.RequestAborted)) : failure!;
        }).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted).IfMatch();
        api.MapPost("/shipments/{id:guid}/instant-process", async (Guid id, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? TryIfMatch(http, out var version, out var failure) ? Result(await service.ProcessShipmentInstantAsync(tenant.TenantId, id, version, http.Request.Headers["Idempotency-Key"].ToString(), OperationCorrelation(http), http.RequestAborted), value => { http.Response.Headers.ETag = $"\"v{value.Version}\""; return Results.Ok(value); }) : failure! : MissingContext(http)).WithServerBudget().RequireIdempotencyKey().Produces<ShipmentView>().IfMatch();
        api.MapPost("/shipments/{id:guid}/instant-cargo-provider", async (Guid id, ShipmentActionCommand command, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? TryIfMatch(http, out var version, out var failure) ? Result(await service.ChangeCargoProviderInstantAsync(tenant.TenantId, id, version, command, http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted), value => { http.Response.Headers.ETag = $"\"v{value.Version}\""; return Results.Ok(value); }) : failure! : MissingContext(http)).WithServerBudget().RequireIdempotencyKey().Produces<ShipmentView>().IfMatch();
        api.MapPost("/shipments/{id:guid}/common-label-jobs", async (Guid id, CommonLabelCommand command, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? TryIfMatch(http, out var version, out var failure) ? Accepted(await service.EnqueueCommonLabelAsync(tenant.TenantId, id, version, command.BoxQuantity, command.VolumetricHeight, http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted, command.Format)) : failure! : MissingContext(http)).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted).IfMatch();
        api.MapPost("/shipments/{id:guid}/label-capability-probes", async (Guid id, LabelCapabilityProbeCommand command, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? TryIfMatch(http, out var version, out var failure) ? Accepted(await service.EnqueueLabelCapabilityProbeAsync(tenant.TenantId, tenant.UserId, id, version, command.CapabilityCode, command.BoxQuantity, command.VolumetricHeight, http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted)) : failure! : MissingContext(http)).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted).IfMatch();
    }

    private static void MapReturnEndpoints(RouteGroupBuilder api)
    {
        api.MapGet("/returns", async (HttpContext http, IMarketplaceSalesService service, int? limit, int? page, string? after, string? status, string? customer, string? orderNumber, string? claimCode, string? barcode, string? reason, DateTimeOffset? dateFrom, DateTimeOffset? dateTo, bool? latest, string? search, string? platforms, string? cargo, string? reasonKey, string? invoiceStatus, string? sort) => Tenant(http) is { } tenant ? Results.Ok(PersonalDataVisibility.ForRole(await service.ReturnsAsync(tenant.TenantId, PageSize(limit), after, ReturnQuery(tenant.Role, status, customer, orderNumber, claimCode, barcode, reason, dateFrom, dateTo, search, platforms, cargo, reasonKey, invoiceStatus, sort), latest == true, http.RequestAborted, PageNumber(page)), tenant.Role)) : Unauthorized(http)).Produces<PageResult<ReturnListView>>();
        // Tab counts and filter choices of the Returns page, for the same filters as GET /returns.
        api.MapGet("/returns/summary", async (HttpContext http, IMarketplaceSalesService service, string? status, DateTimeOffset? dateFrom, DateTimeOffset? dateTo, string? search, string? platforms, string? cargo, string? reasonKey, string? invoiceStatus) => Tenant(http) is { } tenant ? Results.Ok(await service.ReturnSummaryAsync(tenant.TenantId, ReturnQuery(tenant.Role, status, null, null, null, null, null, dateFrom, dateTo, search, platforms, cargo, reasonKey, invoiceStatus, null), http.RequestAborted)) : Unauthorized(http)).Produces<ReturnSummaryView>();
        // Reads the return's status history from Trendyol live (getClaimItemAudits); nothing is stored or written.
        api.MapGet("/returns/{id:guid}/audits", async (Guid id, HttpContext http, IReturnAuditReader reader) => Tenant(http) is { } tenant ? Result(await reader.ReturnAuditsAsync(tenant.TenantId, id, http.TraceIdentifier, http.RequestAborted), Results.Ok) : Unauthorized(http)).LiveMarketplaceRead().Produces<IReadOnlyList<ReturnLineAuditView>>();
        api.MapGet("/returns/{id:guid}", async (Guid id, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant ? WithEtag(http, PersonalDataVisibility.ForRole(await service.ReturnAsync(tenant.TenantId, id, http.RequestAborted), tenant.Role), x => x.Version) : Unauthorized(http)).Produces<ReturnDetailView>();
        api.MapGet("/returns/{id:guid}/return-shipment-companies", async (Guid id, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant ? Result(await service.ReturnShipmentCompaniesAsync(tenant.TenantId, id, http.TraceIdentifier, http.RequestAborted), Results.Ok) : Unauthorized(http)).LiveMarketplaceRead().Produces<IReadOnlyList<ReturnShipmentCompany>>();
        api.MapGet("/returns/{id:guid}/rejection-reasons", async (Guid id, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant ? Result(await service.ReturnIssueReasonsAsync(tenant.TenantId, id, http.TraceIdentifier, http.RequestAborted), Results.Ok) : Unauthorized(http)).LiveMarketplaceRead().Produces<IReadOnlyList<ReturnIssueReason>>();
        api.MapPost("/connections/{connectionId:guid}/return-sync-jobs", async (Guid connectionId, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Accepted(await service.EnqueueReturnSyncAsync(tenant.TenantId, connectionId, http.TraceIdentifier, http.RequestAborted)) : MissingContext(http)).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        api.MapPost("/returns/{id:guid}/received", async (Guid id, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? TryIfMatch(http, out var version, out var failure) ? WithEtag(http, await service.MarkReturnReceivedAsync(tenant.TenantId, tenant.UserId, id, version, http.Request.Headers["Idempotency-Key"].ToString(), OperationCorrelation(http), http.RequestAborted), x => x.Version) : failure! : MissingContext(http)).WithServerBudget().RequireIdempotencyKey().Produces<ReturnDetailView>().IfMatch();
        api.MapPost("/returns/{id:guid}/actions", async (Guid id, ReturnDecisionCommand command, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? TryIfMatch(http, out var version, out var failure) ? WithEtag(http, await service.ProcessReturnActionInstantAsync(tenant.TenantId, tenant.UserId, id, version, command, http.Request.Headers["Idempotency-Key"].ToString(), OperationCorrelation(http), http.RequestAborted), x => x.Version) : failure! : MissingContext(http)).WithServerBudget().RequireIdempotencyKey().Produces<ReturnDetailView>().IfMatch();
        api.MapPost("/returns/{id:guid}/stock-dispositions", async (Guid id, ReturnDispositionCommand command, HttpContext http, IMarketplaceSalesService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null ? WithEtag(http, await service.ApplyDispositionAsync(tenant.TenantId, tenant.UserId, id, command, http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted), x => x.Version) : MissingContext(http)).RequireIdempotencyKey().Produces<ReturnDetailView>();
        // Owner, 18 Nov 2026: "Değişim Onaylandı Olarak İşaretle" / "İşareti Kaldır" for a Trendyol exchange request Trendyol
        // answered Rejected. Panel only, nothing goes to Trendyol; owners and admins only.
        api.MapPost("/returns/{id:guid}/exchange-approved", async (Guid id, ReturnExchangeMarkCommand command, HttpContext http, IMarketplaceSalesService service) =>
        {
            if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
            if (!RoleAuthorizationMiddleware.IsElevated(tenant.Role))
                return Problem(http, new("PERMISSION_DENIED", "Değişim onayı işareti yalnız sahip ve yöneticiler içindir.", 403));
            return TryIfMatch(http, out var version, out var failure)
                ? WithEtag(http, await service.MarkExchangeApprovedAsync(tenant.TenantId, tenant.UserId, id, version, command.Marked, OperationCorrelation(http), http.RequestAborted), x => x.Version)
                : failure!;
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<ReturnDetailView>().IfMatch();
        // Owner, 23 Nov 2026: "Kargoya Verildi Olarak İşaretle" / "İşareti Kaldır" for an exchange resend's package (Siparişler ›
        // Yeniden Gönderimler); Trendyol names no tracking link or status for it. Panel only; owners and admins only.
        api.MapPost("/returns/{id:guid}/replacement-shipped", async (Guid id, ReturnExchangeMarkCommand command, HttpContext http, IMarketplaceSalesService service) =>
        {
            if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
            if (!RoleAuthorizationMiddleware.IsElevated(tenant.Role))
                return Problem(http, new("PERMISSION_DENIED", "Değişim paketinin kargoya verildi işareti yalnız sahip ve yöneticiler içindir.", 403));
            return TryIfMatch(http, out var version, out var failure)
                ? WithEtag(http, await service.MarkReplacementShippedAsync(tenant.TenantId, tenant.UserId, id, version, command.Marked, OperationCorrelation(http), http.RequestAborted), x => x.Version)
                : failure!;
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<ReturnDetailView>().IfMatch();
        MapManualResendEndpoints(api);
        api.MapPost("/files/return-evidence", UploadReturnEvidenceAsync).DisableAntiforgery().RequireIdempotencyKey().Produces<ReturnEvidenceView>(StatusCodes.Status201Created);
    }

    private static void MapInstantNotificationEndpoints(RouteGroupBuilder api)
    {
        api.MapGet("/connections/{id:guid}/instant-notifications", async (Guid id, HttpContext http, IInstantNotificationService service) => Tenant(http) is { } tenant ? Result(await service.StatusAsync(tenant.TenantId, id, OperationCorrelation(http), http.RequestAborted), Results.Ok) : Unauthorized(http)).LiveMarketplaceRead().Produces<InstantNotificationView>();
        api.MapPost("/connections/{id:guid}/instant-notifications", async (Guid id, InstantNotificationCommand? command, HttpContext http, IInstantNotificationService service) =>
        {
            if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
            // Hepsiburada: the previous definition (the one Hepsiburada was given) is made the active one again.
            // Or the definition an inactive Hepsiburada connection (a test store) was given is moved here.
            var restore = command?.RestorePrevious == true;
            var adopt = command?.AdoptFromInactive == true;
            var result = adopt
                ? await service.AdoptFromInactiveAsync(tenant.TenantId, id, OperationCorrelation(http), http.RequestAborted)
                : restore
                ? await service.RestorePreviousAsync(tenant.TenantId, id, command?.RestorePreparedAt, OperationCorrelation(http), http.RequestAborted)
                : await service.EnableAsync(tenant.TenantId, id, OperationCorrelation(http), http.RequestAborted, command?.ClientSecret);
            if (result is { Succeeded: true, Value: { } view }) await AuditAsync(http, tenant, adopt ? "INSTANT_NOTIFICATIONS_ADOPTED" : restore ? "INSTANT_NOTIFICATIONS_RESTORED" : "INSTANT_NOTIFICATIONS_ENABLED", id, view.State);
            return Result(result, Results.Ok);
        }).WithServerBudget().RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<InstantNotificationView>();
        // Audited like the opening: a Hepsiburada definition closed by hand left no trace of who closed it (20 Nov 2026).
        api.MapDelete("/connections/{id:guid}/instant-notifications", async (Guid id, HttpContext http, IInstantNotificationService service) =>
        {
            if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
            var result = await service.DisableAsync(tenant.TenantId, id, OperationCorrelation(http), http.RequestAborted);
            if (result is { Succeeded: true, Value: { } view }) await AuditAsync(http, tenant, "INSTANT_NOTIFICATIONS_DISABLED", id, view.State);
            return Result(result, Results.Ok);
        }).WithServerBudget().RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<InstantNotificationView>();
    }

    private static void MapWebhookEndpoints(RouteGroupBuilder api)
    {
        // Hepsiburada sends every event kind to its own path below the base address, some with PUT.
        api.MapMethods("/hooks/{connectionPublicId:guid}/{routeToken}", ["POST", "PUT"], ReceiveWebhook).DisableAntiforgery().RequireGate(ApiGate.Open).Produces<WebhookAcceptedView>().Idempotent("a repeated delivery of the same marketplace message is queued once (deduplicated by its message id)");
        // An event path answers as Hepsiburada's contracts show: a POST 201, a PUT 204, both without a body.
        api.MapMethods("/hooks/{connectionPublicId:guid}/{routeToken}/{**eventPath}", ["POST", "PUT"], ReceiveWebhookEvent).DisableAntiforgery().RequireGate(ApiGate.Open)
            .Produces(StatusCodes.Status201Created).Produces(StatusCodes.Status204NoContent).Idempotent("a repeated delivery of the same marketplace message is queued once (deduplicated by its message id)");
    }

    internal static Task<IResult> ReceiveWebhookEvent(Guid connectionPublicId, string routeToken, string? eventPath, HttpContext http, IMarketplaceWebhookService service, IWebhookRouteGate gate, WebhookConnectionQuota quota) =>
        ReceiveWebhookCore(connectionPublicId, routeToken, http, service, gate, quota, eventPath);

    internal static async Task<IResult> ReceiveWebhook(Guid connectionPublicId, string routeToken, HttpContext http, IMarketplaceWebhookService service, IWebhookRouteGate gate, WebhookConnectionQuota quota) =>
        await ReceiveWebhookCore(connectionPublicId, routeToken, http, service, gate, quota, null);

    private const string RefusalThrottle = "webhook-route-refused";

    // The event path is the sender's to choose and has no length limit: a log line keeps its first 64 characters.
    internal static string LoggedPath(string? eventPath) => eventPath is null ? "/" : eventPath.Length <= 64 ? eventPath : eventPath[..64] + "…";

    // Keeping the refusal is a side matter: a database fault there (a timeout, a deadlock) is logged and the answer stays
    // the 404 the address gets, never a 500. A cancelled request still ends as cancelled.
    private static async Task<string?> NoteRouteRefusedSafelyAsync(Guid connectionPublicId, string routeToken, HttpContext http, IMarketplaceWebhookService service)
    {
        try { return await service.NoteRouteRefusedAsync(connectionPublicId, routeToken, http.RequestAborted); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MarketplaceHub.Webhooks")
                .LogWarning(exception, "Webhook route refusal for address {AddressPrefix}… could not be kept.", connectionPublicId.ToString("N")[..8]);
            return null;
        }
    }

    private static async Task<IResult> ReceiveWebhookCore(Guid connectionPublicId, string routeToken, HttpContext http, IMarketplaceWebhookService service, IWebhookRouteGate gate, WebhookConnectionQuota quota, string? eventPath)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        // The address (connection and route token) is checked before anything is read: an unknown one costs no body buffering.
        if (!await gate.IsKnownAsync(connectionPublicId, routeToken, http.RequestAborted))
        {
            // A known address (a closed definition's, or an old or wrong token of a known connection) is shown on its webhook
            // panel and logged, masked: the address's first 8 characters, never the token. The body stays unread; an address
            // that names nothing leaves no trace (Caddy skips the hooks in its access log). Only a call to a closed definition
            // (its token matches) leaves a record, its writes held to once a minute by their own conditions; a wrong token
            // leaves the log line alone (B14B-W01), held to once a minute per address and reason.
            if (await NoteRouteRefusedSafelyAsync(connectionPublicId, routeToken, http, service) is { } refusal
                && http.RequestServices.GetService<IMemoryCache>() is var cache && cache?.TryGetValue((RefusalThrottle, connectionPublicId, refusal), out _) != true)
            {
                // Only known addresses are remembered (one entry per address and reason), so random ids cannot fill the cache.
                cache?.Set((RefusalThrottle, connectionPublicId, refusal), true, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1), Size = 1 });
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MarketplaceHub.Webhooks")
                    .LogWarning("Webhook route refused with {Code} for address {AddressPrefix}…, path {EventPath}.", refusal, connectionPublicId.ToString("N")[..8], LoggedPath(eventPath));
            }
            return Problem(http, new("WEBHOOK_ROUTE_NOT_FOUND", "Webhook route bulunamadı.", 404));
        }
        // The connection's allowance is spent by admitted deliveries only (WebhookRateLimits).
        if (!quota.TryTake(connectionPublicId)) return Problem(http, MarketplaceHub.Api.Security.RateLimitPolicies.Rejected);
        var sizeFeature = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = WebhookBodyReader.MaximumBytes;
        var bodyRead = await WebhookBodyReader.ReadAsync(http.Request.Body, http.Request.ContentLength, http.RequestAborted);
        if (bodyRead.TooLarge) return Problem(http, new("WEBHOOK_TOO_LARGE", "Webhook gövdesi kabul edilen üst sınırı aşıyor.", 413));

        var headers = http.Request.Headers.ToDictionary(x => x.Key, x => x.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        // The event path comes from the route only; a sender cannot set it through a header.
        headers.Remove(WebhookEventPath.Header);
        if (WebhookEventPath.Normalize(eventPath) is { } path) headers[WebhookEventPath.Header] = path;
        using var body = bodyRead.Body!;
        var result = await service.ReceiveAsync(connectionPublicId, routeToken, body.Memory, headers, http.TraceIdentifier, http.RequestAborted);
        // Hepsiburada blacklists a feed after 20 replies slower than five seconds in an hour.
        if (stopwatch.Elapsed > TimeSpan.FromSeconds(4))
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MarketplaceHub.Webhooks")
                .LogWarning("Webhook reply took {ElapsedMs} ms (connection {ConnectionPublicId}, path {EventPath}).", (long)stopwatch.Elapsed.TotalMilliseconds, connectionPublicId, LoggedPath(eventPath));
        if (!result.Succeeded)
        {
            // A refused delivery says why, with the body's outline only (its top-level names), never its content.
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MarketplaceHub.Webhooks")
                .LogWarning("Webhook refused with {Code} ({Status}) for connection {ConnectionPublicId}, path {EventPath}; body outline {Outline}.",
                    result.Error!.Code, result.Error.Status, connectionPublicId, LoggedPath(eventPath), WebhookBodyOutline(body.Memory));
            return Problem(http, result.Error!);
        }
        if (!result.Value)
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MarketplaceHub.Webhooks")
                .LogWarning("Webhook acknowledged but not processed (stale delivery or paused connection) for connection {ConnectionPublicId}.", connectionPublicId);
        // Hepsiburada's event paths answer as its contracts show: a POST (orders, packages, claims/packages) 201 Created,
        // a PUT 204; a repeated delivery gets the same answer. The base address keeps its body.
        if (eventPath is null) return Results.Ok(new { accepted = true });
        return HttpMethods.IsPost(http.Request.Method) ? Results.StatusCode(StatusCodes.Status201Created) : Results.NoContent();
    }
    internal static string WebhookBodyOutline(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return $"{root.ValueKind} ({body.Length} bytes)";
            return string.Join(',', root.EnumerateObject().Select(property => $"{property.Name}:{property.Value.ValueKind}").Take(20)) + $" ({body.Length} bytes)";
        }
        catch (System.Text.Json.JsonException) { return $"not JSON ({body.Length} bytes)"; }
    }
    // A connection or a webhook subscription outlives the session that made it (G2): the audit log keeps who set it up.
    private static Task AuditAsync(HttpContext http, TenantContext tenant, string action, Guid connectionId, string reason) =>
        http.RequestServices.GetRequiredService<ConnectionAuditTrail>().RecordAsync(tenant.TenantId, tenant.UserId, action, connectionId, reason, http.TraceIdentifier, http.RequestAborted);
    private static string OperationCorrelation(HttpContext http) =>
        Guid.TryParse(http.Request.Headers["X-Operation-ID"].ToString(), out var operationId)
            ? $"operation-{operationId:N}"
            : http.TraceIdentifier;
    // role: READONLY searches no buyer data (SEC-009, PersonalDataVisibility.CanSee).
    private static ReturnListQuery ReturnQuery(string? role, string? status, string? customer, string? orderNumber, string? claimCode, string? barcode, string? reason, DateTimeOffset? dateFrom, DateTimeOffset? dateTo, string? search, string? platforms, string? cargo, string? reasonKey, string? invoiceStatus, string? sort) =>
        new(status, customer, orderNumber, claimCode, barcode, reason, dateFrom, dateTo, search,
            platforms?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), cargo, reasonKey, invoiceStatus, sort, SearchPersonalData: PersonalDataVisibility.CanSee(role));
    private static OrderListQuery OrderQuery(string? role, string? status, string? search, string? platform, string? platforms, string? listing, string? cargo, string? invoice, string? invoiceType, string? invoiceRegion, DateTimeOffset? dateFrom, DateTimeOffset? dateTo, string? sort, bool? labelPrinted, DateTimeOffset? cancelFrom = null, DateTimeOffset? cancelTo = null, bool? partialCancel = null, bool? microExport = null, bool? resentNotShipped = null) =>
        new(status, search, platform, listing, cargo, invoice, invoiceType, invoiceRegion, dateFrom, dateTo, sort, platforms?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), labelPrinted, cancelFrom, cancelTo, partialCancel, microExport, resentNotShipped, SearchPersonalData: PersonalDataVisibility.CanSee(role));
    private static IResult WithEtag<T>(HttpContext http, ServiceResult<T> result, Func<T, long> version) => EndpointHelpers.WithEtag(http, result, version, MarketplaceErrorStatus.ForPanel);
    private static IResult Created<T>(ServiceResult<T> result, string collection) => EndpointHelpers.Created(result, collection, MarketplaceErrorStatus.ForPanel);
    private static IResult Accepted(ServiceResult<Guid> result) => EndpointHelpers.Accepted(result, MarketplaceErrorStatus.ForPanel);
    private static IResult Result<T>(ServiceResult<T> result, Func<T, IResult> success) => EndpointHelpers.Result(result, success, MarketplaceErrorStatus.ForPanel);
    // ?size=thumb: a small frame asks Trendyol's CDN for its small copy (/mnresize/256/384/, ~10 KB) instead of the
    // ~145 KB full photo, the same rule as the panel's thumbnailUrl (shared/product-thumbnail.ts). Other hosts stay as
    // they are (Hepsiburada's size token has no documented sizes).
    internal static string ProductImageThumbnailUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !string.Equals(uri.Host, "cdn.dsmcdn.com", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.StartsWith("/mnresize/", StringComparison.Ordinal))
            return url;
        var path = System.Text.RegularExpressions.Regex.Replace(uri.AbsolutePath, "/{2,}", "/");
        return new UriBuilder(uri) { Path = "/mnresize/256/384" + path }.Uri.AbsoluteUri;
    }
    public sealed record ActiveCommand(bool Active);
    // RestorePreparedAt: with RestorePrevious, the preparation time of the definition the panel offered (PreviousPreparedAt).
    public sealed record InstantNotificationCommand(string? ClientSecret, bool RestorePrevious = false, bool AdoptFromInactive = false, DateTimeOffset? RestorePreparedAt = null);
    public sealed record OrderSyncCommand(string? ExternalOrderId, bool Full = false, string? PackageNumber = null);
    public sealed record CommonLabelCommand(int BoxQuantity, decimal VolumetricHeight, string Format = "ZPL");
    public sealed record LabelCapabilityProbeCommand(string CapabilityCode, int BoxQuantity, decimal VolumetricHeight);
}
