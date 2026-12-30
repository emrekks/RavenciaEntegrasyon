using System.Security.Claims;
using MarketplaceHub.Application;

namespace MarketplaceHub.Api.Security;

public sealed class RoleAuthorizationMiddleware(RequestDelegate next)
{
    private static readonly HashSet<string> ElevatedRoles = new(StringComparer.OrdinalIgnoreCase) { "OWNER", "ADMINISTRATOR" };
    private static readonly HashSet<string> OwnerRoles = new(StringComparer.OrdinalIgnoreCase) { "OWNER" };
    private static readonly HashSet<string> OperationalRoles = new(StringComparer.OrdinalIgnoreCase) { "OWNER", "ADMINISTRATOR", "OPERATIONS" };
    private static readonly HashSet<string> InvoiceRoles = new(StringComparer.OrdinalIgnoreCase) { "OWNER", "ADMINISTRATOR", "OPERATIONS", "ACCOUNTING" };
    // Every role that works with orders; READONLY is left out.
    private static readonly HashSet<string> WorkingRoles = new(StringComparer.OrdinalIgnoreCase) { "OWNER", "ADMINISTRATOR", "OPERATIONS", "ACCOUNTING" };

    // A request passes two gates: the path rule below and the gate its endpoint declares (RequiredGate metadata,
    // API-GUVENLIK-8). ApiEndpointRulesTests holds them equal for every mapped route, so today they decide alike; a
    // value-dependent rule (a permission sync policy) exists only in the path rule, and a request that matched no
    // endpoint meets the path rule alone.
    // The realtime hub (OperationsHub) and its negotiate step.
    internal const string HubPath = "/hubs/operations";

    public async Task InvokeAsync(HttpContext context)
    {
        // B14B-W04: the hub serves only a signed-in workspace session (the tenant and session claims OperationsHub reads).
        // Without one its negotiate step answered with a connection id and the hub then aborted the connection; now the
        // negotiate and the connection are refused before the hub, as an expired session is on /api (401).
        if (context.Request.Path.StartsWithSegments(HubPath, StringComparison.OrdinalIgnoreCase) && !HasWorkspaceSession(context.User))
        {
            await ApiProblems.WriteAsync(context, "AUTHENTICATION_REQUIRED", "Oturumunuz sona erdi; yeniden giriş yapın.", StatusCodes.Status401Unauthorized);
            return;
        }
        var required = RolesFor(context.Request.Method, context.Request.Path.Value);
        var declared = context.GetEndpoint()?.Metadata.GetMetadata<Common.RequiredGate>()?.Roles;
        if (required is null && declared is null)
        {
            await next(context);
            return;
        }

        var role = Normalize(context.User.FindFirstValue(ClaimTypes.Role));
        var allowed = Passes(required, role, context.User) && Passes(declared, role, context.User);
        if (allowed)
        {
            await next(context);
            return;
        }

        // No signed-in session (none, or it expired): 401, so the panel asks to sign in again instead of saying "no
        // permission" (scan 25 Nov 2026, D-7). A signed-in caller whose role does not pass still gets 403.
        if (context.User.Identity?.IsAuthenticated != true)
        {
            await ApiProblems.WriteAsync(context, "AUTHENTICATION_REQUIRED", "Oturumunuz sona erdi; yeniden giriş yapın.", StatusCodes.Status401Unauthorized);
            return;
        }
        await ApiProblems.WriteAsync(context, "PERMISSION_DENIED", "Bu işlem için yeterli yetkiniz yok.", StatusCodes.Status403Forbidden);
    }

    // The Platform gate asks for the account's own right (IsPlatformAdministrator), every other one for the role in the workspace.
    private static bool Passes(IReadOnlySet<string>? gate, string role, ClaimsPrincipal user) =>
        gate is null || (ReferenceEquals(gate, Common.RequiredGate.PlatformOnly) ? IsPlatformAdministrator(user) : role.Length > 0 && gate.Contains(role));

    internal static bool IsPlatformAdministrator(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && user.HasClaim(SessionAuthMiddleware.PlatformAdministratorClaim, "true");

    // Its pages open only with an authenticator (ElevatedRoleMfaMiddleware).
    internal static bool HasAdminPanel(ClaimsPrincipal user) => IsPlatformAdministrator(user) && user.HasClaim(SessionAuthMiddleware.MfaClaim, "enabled");

    // The Admin Paneli's own endpoints: /api/v1/platform and everything under it, whatever the method.
    internal static bool IsPlatformArea(string? path)
    {
        var segments = (path ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 2 && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase) && segments[1].Equals("v1", StringComparison.OrdinalIgnoreCase)
            && segments[2].Equals("platform", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasWorkspaceSession(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && Guid.TryParse(user.FindFirstValue("tenant_id"), out _) && Guid.TryParse(user.FindFirstValue("session_id"), out _);

    // The roles a request needs, or null when this gate lets it through: sign-in, webhooks, public document reads,
    // and reads open to every signed-in role (their endpoints refuse a caller without a tenant). The route guard
    // (ApiRouteAuthorizationMatrixTests) checks every mapped route against it.
    internal static IReadOnlySet<string>? RolesFor(string method, string? path)
    {
        // Rules compare whole segments of the path with empty segments dropped, so a trailing or doubled
        // slash ("/credential/", "//deep-delete") meets the same rule as the route that serves it.
        var segments = (path ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2
            || !segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
            || !segments[1].Equals("v1", StringComparison.OrdinalIgnoreCase)
            || segments.Length > 2 && (segments[2].Equals("auth", StringComparison.OrdinalIgnoreCase) || segments[2].Equals("hooks", StringComparison.OrdinalIgnoreCase))
            // Public document links are read without a session; anything else sent there meets the rules below.
            || segments.Length > 2 && segments[2].Equals("public", StringComparison.OrdinalIgnoreCase) && (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)))
            return null;

        // Reads and writes alike are the installation's administrator's alone, not a workspace owner's.
        if (IsPlatformArea(path)) return Common.RequiredGate.PlatformOnly;

        // Reads are open to every signed-in role, except documents (invoice PDFs, labels, error files) and
        // reads that call a marketplace live and spend its quota.
        return HttpMethods.IsGet(method) || HttpMethods.IsHead(method) ? ReadRoles(segments)
            : IsOwnPushWrite(method, segments) ? null : RequiredRoles(segments);
    }

    // The kind switches and the phone of the caller's own push notifications: a READONLY user has a phone too. Exactly these three
    // routes; their endpoints refuse a caller without a tenant.
    private static bool IsOwnPushWrite(string method, string[] segments) =>
        string.Join('/', segments.Skip(2)).ToLowerInvariant() switch
        {
            "notifications/push/kinds" or "notifications/push/device" => HttpMethods.IsPut(method),
            "notifications/push/device/remove" => HttpMethods.IsPost(method),
            _ => false
        };

    // The reads that call a marketplace live and spend its quota (area = the segment after /api/v1, last = the final one).
    private static bool IsLiveMarketplaceRead(string area, string last) => area switch
    {
        "connections" => last is "n11-shipment-templates" or "instant-notifications",
        "orders" => last is "finance" or "product-image",
        "shipments" => last == "changeable-cargo-companies",
        "returns" => last is "rejection-reasons" or "audits" or "return-shipment-companies",
        _ => false
    };

    /// <summary>Whether a GET of this path is a live marketplace read (API-GUVENLIK-7: each must refuse another site's request).</summary>
    public static bool IsLiveMarketplaceRead(string path)
    {
        var segments = (path ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4 || !segments[0].Equals("api", StringComparison.OrdinalIgnoreCase) || !segments[1].Equals("v1", StringComparison.OrdinalIgnoreCase)) return false;
        return IsLiveMarketplaceRead(segments[2].ToLowerInvariant(), segments[^1].ToLowerInvariant());
    }

    // Null: any signed-in role may read it.
    private static HashSet<string>? ReadRoles(string[] segments)
    {
        var area = segments.Length > 2 ? segments[2].ToLowerInvariant() : string.Empty;
        var last = segments.Length > 3 ? segments[^1].ToLowerInvariant() : string.Empty;
        return area switch
        {
            // Invoice documents (and the manual ones in the workspace) are for those who work with invoices.
            "invoices" or "invoice-workspace" when last == "content" => InvoiceRoles,
            // Shipping labels and documents.
            "shipments" when last == "content" => OperationalRoles,
            // The catalogue workbook carries every variant's cost price: not for READONLY (SEC-009).
            "products" when segments.Length == 5 && segments[3].Equals("transfer", StringComparison.OrdinalIgnoreCase) && last == "export.xlsx" => WorkingRoles,
            // Reads answered by a live marketplace call (IsLiveMarketplaceRead; each also refuses another site's request,
            // FetchMetadata.RequireSameOriginFetch).
            _ when IsLiveMarketplaceRead(area, last) => WorkingRoles,
            // "Eski Faturayı Kullan": the comparison names the buyer of two invoices, for those who may decide on it.
            "invoice-workspace" when last == "old-invoice" => ElevatedRoles,
            // A connection's Tam Sıfırlama counts and progress are for those who may run it (Ayarlar › Veri lists every
            // connection with them).
            "connections" when last == "full-reset" => ElevatedRoles,
            // Stok ve Fiyat Kontrolü: its runs, schedule and the Excel list of what a run would send (owner and administrators).
            "connections" when IsFullStockReconcile(segments) => ElevatedRoles,
            // Who gets the operator alerts, and from which account, is for the owner and administrators.
            "settings" when last == "alert-email" => ElevatedRoles,
            // Sistem Ayarları › Google Drive Yedeği (the OAuth client, the Drive account, the copy status) is the owner's and administrators'.
            "settings" when segments.Length > 3 && segments[3].Equals("offsite-backup", StringComparison.OrdinalIgnoreCase) => ElevatedRoles,
            // Paneli Tamamen Sıfırla's counts and progress are the owner's and administrators', like the reset itself.
            "settings" when last == "factory-reset" => ElevatedRoles,
            // Ayarlar › Yapay Zekâ (the Claude key's state, skills, usage and cost) is the owner's and administrators'.
            "settings" when segments.Length > 3 && segments[3].Equals("ai", StringComparison.OrdinalIgnoreCase) => ElevatedRoles,
            // Ayarlar › Kullanıcılar (who has an account, their roles and second factors) is the owner's and administrators'.
            "settings" when segments.Length > 3 && segments[3].Equals("users", StringComparison.OrdinalIgnoreCase) => ElevatedRoles,
            // The "Doldur" preview reads the whole catalogue on every call; it is for those who may run Doldur (scan
            // 23 Nov 2026), the same gate as POST channel-offers/panel-price-fill.
            "channel-offers" when last == "panel-price-fill-preview" => ElevatedRoles,
            // Pazaryeri Karşılaştırması (its runs, results and Excel) is the owner's and administrators', like starting it.
            "marketplace-comparisons" => ElevatedRoles,
            _ => null
        };
    }

    // segments[0..1] are "api" and "v1".
    private static HashSet<string> RequiredRoles(string[] segments)
    {
        var area = segments.Length > 2 ? segments[2].ToLowerInvariant() : string.Empty;
        var last = segments.Length > 3 ? segments[^1].ToLowerInvariant() : string.Empty;
        switch (area)
        {
            // The panel-only "Değişim Onaylandı" mark of a return takes it out of the invoice's returns (owner, 18 Nov 2026).
            // So is the panel-only "Kargoya Verildi" mark of an exchange package (owner, 23 Nov 2026).
            case "returns" when last is "exchange-approved" or "replacement-shipped":
                return ElevatedRoles;
            // The hand-added re-shipments of Siparişler › Yeniden Gönderimler and their "Kargoya Verildi" mark (owner, 23 Nov 2026).
            case "manual-resends":
                return ElevatedRoles;
            // Starting and stopping a Pazaryeri Karşılaştırması (a whole-catalog read of a marketplace) is the owner's and administrators'.
            case "marketplace-comparisons":
                return ElevatedRoles;
            // No invoice goes out without the owner's approval (6 Nov): issuing an e-invoice, cancelling it, and sending
            // or removing its link at the marketplace are for the owner and administrators. Drafts, validation,
            // previews, uploads and status reads stay invoice work.
            case "invoices":
                return last is "submit-jobs" or "stage-capability-probe-jobs" or "cancellation-jobs" or "marketplace-delivery-jobs" or "delivery-retry-jobs"
                        || segments.Length == 6 && segments[4].Equals("marketplace-link-revocations", StringComparison.OrdinalIgnoreCase)
                    ? ElevatedRoles
                    : InvoiceRoles;
            // Overriding what the fiscal records say (a cancelled invoice replaced, no remote invoice, delivered by
            // the marketplace) is an administrator decision, as are issuing the previewed invoices (confirm) and sending
            // a hand-uploaded invoice's link to the marketplace (delivery-jobs); the rest of the workspace is invoice work.
            case "invoice-workspace":
                // The owner's "Çözüldü Olarak İşaretle" on İncelenecekler (review-marks, review-marks/clear) is his statement too.
                // So is "İadeler'e Taşı" / "Geri Al" (return-moves, return-moves/undo), a list placement he decides.
                return last is "replace-cancelled-invoice" or "confirm-no-remote-invoice" or "use-old-invoice" or "confirm-marketplace-delivered" or "confirm" or "delivery-jobs" or "review-marks" or "return-moves"
                    || last == "clear" && segments.Length >= 2 && segments[^2].Equals("review-marks", StringComparison.OrdinalIgnoreCase)
                    || last == "undo" && segments.Length >= 2 && segments[^2].Equals("return-moves", StringComparison.OrdinalIgnoreCase) ? ElevatedRoles : InvoiceRoles;
            // Order work (picking, packages, Shopify status, CSV import) is daily operational work; recording that a
            // label was printed is open to every role that works with orders (accounting prints labels too).
            case "orders":
                return last == "label-printed" ? WorkingRoles : OperationalRoles;
            // The notification center keeps each person's own notifications and marks them read or dismissed: every role
            // that works in the panel (READONLY only reads, so its bell stays in its browser).
            case "notifications":
                return WorkingRoles;
            case "questions" or "question-templates":
                return OperationalRoles;
            // Stok ve Fiyat Kontrolü writes every panel stock of a connection to its marketplace: owner and administrators only.
            case "connections" when IsFullStockReconcile(segments):
                return ElevatedRoles;
            // Opening and closing products for sale on one marketplace is the owner's and administrators', wherever it is asked from.
            case "products" or "connections" when IsSaleStatusChange(segments):
                return ElevatedRoles;
            case "connections":
                // Creating a connection stores the store's credentials, as rotating them does.
                if (segments.Length == 3) return ElevatedRoles;
                // PATCH /connections/{id} stays operational; the endpoint refuses its external write and invoice creation
                // changes to other roles (IsElevated), and environment and store changes to everyone.
                // Credentials, stage test orders, deleting or emptying a connection's data, and registering the
                // marketplace's notifications (a setting on the store's side) are for administrators.
                // A write switch (PUT /connections/{id}/sync-policies/PRICE_WRITE, STOCK_WRITE, ...) is a permission like
                // the master external-write switch, and as elevated (YENİ-03); so is the pair switched together (external-write-group).
                // Opening the missing offers at the panel price (panel-price-offers) writes the owner's price data: elevated too.
                // The PttAVM REST read probe sends the stored credential in a new shape: the owner's and administrators'. So is the
                // Hepsiburada listing page probe (and its undo): its result sets the page size every listing read asks for. A store's order costs and
                // its own cost figures change the profit of every report.
                return last is "credential" or "stage-test-order-jobs" or "deep-delete" or "data-reset" or "full-reset" or "instant-notifications" or "external-write-group" or "panel-price-offers"
                        or "pttavm-rest-probe" or "hepsiburada-listing-page-probe" or "order-costs" or "cost-figures"
                        || segments.Length == 6 && segments[4].Equals("sync-policies", StringComparison.OrdinalIgnoreCase) && MarketplaceExternalWritePolicies.IsPermissionPolicy(last)
                    ? ElevatedRoles
                    : OperationalRoles;
            case "shipments":
                return last == "label-capability-probes" ? ElevatedRoles : OperationalRoles;
            // Toplu Değer Ata rewrites one field (or one category attribute) across whole models at once: the owner's and administrators'.
            case "products" when segments.Length == 4 && last is "bulk-field" or "bulk-attribute" || segments.Length == 5 && segments[3].Equals("bulk-field", StringComparison.OrdinalIgnoreCase) && last == "preview":
                return ElevatedRoles;
            // "Stok ve Fiyatı Yeniden Gönder" writes the panel stock to every marketplace whatever was sent before:
            // the owner's and administrators', its preview too (POST products/stock-resend, products/stock-resend/preview).
            case "products" when segments.Length is 4 or 5 && segments[3].Equals("stock-resend", StringComparison.OrdinalIgnoreCase):
                return ElevatedRoles;
            // Where the off-site backup goes (the age key, the Google account and OAuth client, the folder) decides who can
            // read a copy of the whole database and its encryption keys: the owner's alone. Testing the connection and
            // "Şimdi Gönder" change nothing of that and stay with the administrators.
            case "settings" when segments.Length > 3 && segments[3].Equals("offsite-backup", StringComparison.OrdinalIgnoreCase):
                return last is "test" or "run" ? ElevatedRoles : OwnerRoles;
            // "İki Adımlı Doğrulama Zorunlu" for the owner and administrators is the owner's switch (IND-002 b).
            case "settings" when segments.Length == 4 && last == "security-policy":
                return OwnerRoles;
            // The Hızlı Güncelle choice (fields and stores) is kept by whoever sends product updates.
            case "settings" when segments.Length == 4 && last == "platform-update":
                return OperationalRoles;
            // "Panel Fiyatlarını İlk Pazaryeri Fiyatından Doldur" writes the panel price of the whole catalogue at once.
            case "channel-offers" when last == "panel-price-fill":
                return ElevatedRoles;
            case "catalog" or "products" or "variants" or "files" or "inventory" or "channel-offers" or "mappings" or "returns":
                return OperationalRoles;
            default:
                return ElevatedRoles;
        }
    }

    // The products page (products/sale-status, its preview too) and the barcode panel on the Pazarama connection's page
    // (connections/{id}/sale-status-jobs): both queue the same job.
    private static bool IsSaleStatusChange(string[] segments) =>
        segments[2].Equals("products", StringComparison.OrdinalIgnoreCase)
            ? segments.Length is 4 or 5 && segments[3].Equals("sale-status", StringComparison.OrdinalIgnoreCase)
            : segments.Length == 5 && segments[4].Equals("sale-status-jobs", StringComparison.OrdinalIgnoreCase);

    private static bool IsFullStockReconcile(string[] segments) =>
        segments.Skip(3)
            .Any(segment => segment.Equals("full-stock-reconcile", StringComparison.OrdinalIgnoreCase)
                || segment.StartsWith("full-stock-reconcile", StringComparison.OrdinalIgnoreCase));

    // Owner or administrator: for the checks an endpoint makes on what a request changes, not only on its path (G5).
    internal static bool IsElevated(string? role) => Normalize(role) is { Length: > 0 } normalized && ElevatedRoles.Contains(normalized);

    // The roles that may open invoice documents (the panel's /content routes). A bearer invoice link opens the same
    // document without a session, so it is shown only to them (InvoiceLinkVisibility, YENİ-02).
    internal static bool CanOpenInvoiceDocuments(string? role) => Normalize(role) is { Length: > 0 } normalized && InvoiceRoles.Contains(normalized);

    // The roles that see the buyers' personal data (name, address, phone, e-mail, tax or identity number) in the answers:
    // every role that works with orders. READONLY gets them masked (PersonalDataVisibility, SEC-009).
    internal static bool CanSeePersonalData(string? role) => Normalize(role) is { Length: > 0 } normalized && WorkingRoles.Contains(normalized);

    // The roles that see product costs and everything built on them (profits, margins, capital, profit rates) in the
    // answers: the same as may download the catalogue workbook that carries every cost (products/transfer/export.xlsx
    // above). READONLY gets them left out (CostProfitVisibility, B14B-I03 and its review).
    internal static bool CanSeeCostAndProfit(string? role) => Normalize(role) is { Length: > 0 } normalized && WorkingRoles.Contains(normalized);

    private static string Normalize(string? role) => role?.Replace("_", string.Empty, StringComparison.Ordinal).ToUpperInvariant() switch
    {
        "OWNER" => "OWNER",
        "ADMINISTRATOR" => "ADMINISTRATOR",
        "OPERATIONS" => "OPERATIONS",
        "ACCOUNTING" => "ACCOUNTING",
        "READONLY" => "READONLY",
        _ => string.Empty
    };
}
