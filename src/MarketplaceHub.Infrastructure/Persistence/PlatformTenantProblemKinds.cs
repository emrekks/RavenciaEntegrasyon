using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// What may be wrong in a workspace, as the Admin Paneli's window lists it (PlatformTenantProblems). A kind, who solves it, the store, since when and how
// many: the window writes the sentence. Never a failure's text, a product, an order, a customer or an invoice.
public static class PlatformProblemKinds
{
    // A connection: the marketplace refuses its key, does not give an access the panel needs, was never tested, failed its test, or holds the same
    // store for another workspace.
    public const string KeyRejected = "KEY_REJECTED";
    public const string AccessMissing = "ACCESS_MISSING";
    public const string StoreUntested = "STORE_UNTESTED";
    public const string StoreTestFailed = "STORE_TEST_FAILED";
    public const string StoreElsewhere = "STORE_ELSEWHERE";
    // A read: the order read past its limit (OrderReadStallPolicy), or another one that gave up (Area says which).
    public const string OrdersStalled = "ORDERS_STALLED";
    public const string ReadStopped = "READ_STOPPED";
    // A reopened workspace whose sends still wait for its first order read (Tenant.SendHeldSince).
    public const string SendsHeld = "SENDS_HELD";
    public const string OwnerLocked = "OWNER_LOCKED";
    public const string OwnerMissing = "OWNER_MISSING";
    public const string PackageFull = "PACKAGE_FULL";
    // The marketplace refused what was sent; both price and stock of the same sizes are one line.
    public const string PriceRejected = "PRICE_REJECTED";
    public const string StockRejected = "STOCK_REJECTED";
    public const string PriceStockRejected = "PRICE_STOCK_REJECTED";
    // Price and stock sends that ended without an answer for their sizes.
    public const string SendsFailed = "SENDS_FAILED";
    public const string ProductSendFailed = "PRODUCT_SEND_FAILED";
    public const string InvoiceProblem = "INVOICE_PROBLEM";
    public const string StockDifference = "STOCK_DIFFERENCE";
    // The workspace's own Sorunlar list, by its own names (OperationalIssueKinds).
    public const string ListingMissing = OperationalIssueKinds.ListingMissing;
    public const string OfferUnsendable = OperationalIssueKinds.OfferUnsendable;
    public const string OrderLineUnmatched = OperationalIssueKinds.OrderLineUnmatched;
    public const string StockShortfall = OperationalIssueKinds.StockShortfall;
    public const string OrdersUnreadable = "ORDERS_UNREADABLE";
    public const string ReturnsUnreadable = "RETURNS_UNREADABLE";
    // Any other work of the workspace that stopped and waits for its people (İşlem Takibi › Sorunlar).
    public const string WorkFailed = "WORK_FAILED";
    // A save or a query the wall between workspaces refused: the panel's own fault.
    public const string PanelFault = "PANEL_FAULT";
    // The marketplace does not answer for now; the panel tries again by itself. No problem to count.
    public const string Retrying = "RETRYING";

    // The order of the window's list, and who solves each.
    private static readonly (string Kind, string Solver)[] Order =
    [
        (KeyRejected, PlatformProblemSolvers.Admin), (StoreTestFailed, PlatformProblemSolvers.Admin), (StoreUntested, PlatformProblemSolvers.Admin),
        (OrdersStalled, PlatformProblemSolvers.Admin), (ReadStopped, PlatformProblemSolvers.Admin), (OwnerLocked, PlatformProblemSolvers.Admin),
        (OwnerMissing, PlatformProblemSolvers.Admin), (PackageFull, PlatformProblemSolvers.Admin),
        (PanelFault, PlatformProblemSolvers.Software),
        (SendsHeld, PlatformProblemSolvers.Firm), (StoreElsewhere, PlatformProblemSolvers.Firm), (AccessMissing, PlatformProblemSolvers.Firm),
        (OrdersUnreadable, PlatformProblemSolvers.Firm), (ReturnsUnreadable, PlatformProblemSolvers.Firm), (StockShortfall, PlatformProblemSolvers.Firm),
        (PriceStockRejected, PlatformProblemSolvers.Firm), (PriceRejected, PlatformProblemSolvers.Firm), (StockRejected, PlatformProblemSolvers.Firm),
        (SendsFailed, PlatformProblemSolvers.Firm), (StockDifference, PlatformProblemSolvers.Firm), (ProductSendFailed, PlatformProblemSolvers.Firm),
        (InvoiceProblem, PlatformProblemSolvers.Firm), (ListingMissing, PlatformProblemSolvers.Firm), (OfferUnsendable, PlatformProblemSolvers.Firm),
        (OrderLineUnmatched, PlatformProblemSolvers.Firm), (WorkFailed, PlatformProblemSolvers.Firm),
        (Retrying, PlatformProblemSolvers.Itself)
    ];

    public static IReadOnlyList<string> All { get; } = [.. Order.Select(entry => entry.Kind)];
    public static string SolverOf(string kind) => Order.First(entry => entry.Kind == kind).Solver;
    public static int RankOf(string kind) => Array.FindIndex(Order, entry => entry.Kind == kind);
}

public static class PlatformProblemSolvers
{
    public const string Admin = "ADMIN";
    public const string Firm = "FIRM";
    public const string Software = "SOFTWARE";
    public const string Itself = "ITSELF";
}

// The read a READ_STOPPED line is about.
public static class PlatformReadAreas
{
    public const string Orders = "ORDERS";
    public const string Returns = "RETURNS";
    public const string Questions = "QUESTIONS";
    public const string Products = "PRODUCTS";
    // The marketplace's categories, brands and attributes.
    public const string Reference = "REFERENCE";
    public const string Invoices = "INVOICES";
    public const string Finance = "FINANCE";
    public const string StockCheck = "STOCK_CHECK";

    private static readonly Dictionary<string, string> OfJob = Areas();

    // Null: the job is no read.
    public static string? Of(string jobType) => OfJob.GetValueOrDefault(jobType);

    private static Dictionary<string, string> Areas()
    {
        var kinds = DashboardIntegrationMatrix.Kinds.ToDictionary(kind => kind.Key, kind => kind.JobTypes);
        var areas = new Dictionary<string, string>(StringComparer.Ordinal);
        void Put(string area, params string[] types) { foreach (var type in types) areas[type] = area; }
        Put(Orders, kinds["orders"]);
        Put(Returns, MarketplaceJobTypes.ReturnSync, MarketplaceJobTypes.HepsiburadaReturnSync, MarketplaceJobTypes.ReturnStatusSync, MarketplaceJobTypes.ReturnReconciliation);
        Put(Questions, MarketplaceJobTypes.QuestionSync);
        Put(Products, MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.ShopifyProductSync, MarketplaceJobTypes.HepsiburadaProductSync);
        Put(Reference, MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.HepsiburadaReferenceSync, MarketplaceJobTypes.N11ReferenceSync, MarketplaceJobTypes.PazaramaReferenceSync,
            MarketplaceJobTypes.PttAvmReferenceSync);
        Put(Invoices, MarketplaceJobTypes.OrderInvoiceReconciliation, MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation);
        Put(Finance, MarketplaceJobTypes.TrendyolFinanceSync, MarketplaceJobTypes.PazaramaFinanceSync, MarketplaceJobTypes.N11SettlementSync, MarketplaceJobTypes.HepsiburadaFinanceSync);
        Put(StockCheck, MarketplaceJobTypes.StockReconciliation);
        return areas;
    }
}

// Why a connection's test or a read was refused, from the stored code and class; the code itself is not told.
public enum PlatformRefusal { None, Credentials, Access, Elsewhere, Passing, Other }

public static class PlatformProblemCodes
{
    public const string Other = "OTHER";
    // Of invoices alone, no stored code: each was issued and its order cancelled or returned since, so it waits for a cancellation or a return invoice.
    public const string ToCorrect = "INVOICES_TO_CORRECT";
    // The marketplace gave no answer, refused by its quota, or refused the request: told by the code's ending on every marketplace.
    public const string NoAnswer = "NO_ANSWER", RateLimited = "RATE_LIMITED", Refused = "REQUEST_REFUSED";
    private static readonly string[] CredentialEndings = ["_REJECTED_CREDENTIALS", "_CREDENTIALS_REJECTED", "_CREDENTIAL_REJECTED", "_CREDENTIALS_INVALID", "_CREDENTIAL_INVALID", "_CREDENTIALS_FORMAT_INVALID",
        "_AUTHENTICATION_FAILED", "_ACCESS_TOKEN_REJECTED"];
    private static readonly string[] AccessEndings = ["_ACCESS_DENIED", "_ACCESS_FORBIDDEN", "_SCOPE_DENIED", "_OPERATION_FORBIDDEN", "_SHOP_NOT_PERMITTED", "_REQUIRED_READ_SCOPE", "_REQUIRED_READ_CAPABILITY"];

    // A code the panel has a sentence for is told as it is, one it can only sort by its ending as that sort; anything else is OTHER: a marketplace
    // that answers without a code leaves its own text in that column.
    public static string? Told(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        var code = stored.Trim();
        return code == ToCorrect || JobErrorMessages.Messages.ContainsKey(code) ? code : ApiHealthSignalPolicy.IsRemoteSide(code) ? NoAnswer : ApiHealthSignalPolicy.IsRateLimited(code) ? RateLimited
            : code.EndsWith("_REQUEST_REJECTED", StringComparison.Ordinal) ? Refused : Other;
    }

    public static PlatformRefusal RefusalOf(string? code, string? errorClass = null) =>
        string.IsNullOrWhiteSpace(code) ? PlatformRefusal.None
        : code == StoreClaims.UsedElsewhereCode ? PlatformRefusal.Elsewhere
        : Ends(code, AccessEndings) || code == "ACCESS_DENIED" ? PlatformRefusal.Access
        : Ends(code, CredentialEndings) || code == "CREDENTIALS_REJECTED" || ConnectionRetestPolicy.IsAuthRefusalClass(errorClass) ? PlatformRefusal.Credentials
        : (string.IsNullOrWhiteSpace(errorClass) ? ConnectionRetestPolicy.IsTransient(code) : ConnectionRetestPolicy.IsTransientClass(errorClass)) ? PlatformRefusal.Passing
        : PlatformRefusal.Other;

    private static bool Ends(string code, string[] endings) => endings.Any(ending => code.EndsWith(ending, StringComparison.Ordinal));
}

// Count: how many sizes, products, orders or jobs it is about; 1 for a store or an owner. Code: PlatformProblemCodes.Told. Area: PlatformReadAreas, or for a
// full package the limit reached (PRODUCTS, STORAGE). Until: when a locked owner may try again by himself. Notice: what "Firmaya Bildir" writes; null: the
// workspace is not told of it.
// Href: of the installation's own workspace alone, the page of its panel that shows the same thing.
public sealed record PlatformTenantProblem(string Kind, string Solver, Guid? ConnectionId, string? PlatformCode, string? StoreName, DateTimeOffset? Since, int Count, string? Code, string? Area,
    Guid? OwnerUserId, string? OwnerName, DateTimeOffset? Until, PlatformTenantProblemNotice? Notice, string? Href);

// SentAt: the last time within the pause (PlatformTenantNotices.Pause); it is not sent again before that is over.
public sealed record PlatformTenantProblemNotice(string Title, string Message, DateTimeOffset? SentAt);

// State: PlatformStoreStates. Cells: null while the store as a whole does not work.
public sealed record PlatformTenantStore(Guid Id, string PlatformCode, string DisplayName, string State, DateTimeOffset? Since, PlatformStoreCells? Cells);
public sealed record PlatformStoreCells(PlatformStoreCell Orders, PlatformStoreCell Returns, PlatformStoreCell Questions, PlatformStoreCell Products, PlatformStoreCell Stock, PlatformStoreCell Price, PlatformStoreCell Invoices);
// At: the last successful transfer known (of a send or an invoice, in the last 14 days); null: none is. State: PlatformCellStates. Count: how many a REJECTED, DIFFERENT, UNREADABLE, TO_CORRECT or FAILED one is about.
public sealed record PlatformStoreCell(DateTimeOffset? At, string State, int Count);

public static class PlatformStoreStates
{
    public const string Working = "WORKING";
    public const string KeyRejected = "KEY_REJECTED";
    public const string AccessMissing = "ACCESS_MISSING";
    public const string Untested = "UNTESTED";
    public const string TestFailed = "TEST_FAILED";
    public const string Elsewhere = "ELSEWHERE";
    // Its test did not pass for a cause that passes, or runs now (a reopened workspace); it is tried again by itself.
    public const string Testing = "TESTING";
    // The workspace's own people switched it off.
    public const string Off = "OFF";
    // Passive because its workspace is closed.
    public const string Closed = "CLOSED";
}

public static class PlatformCellStates
{
    public const string Ok = "OK";
    public const string Stopped = "STOPPED";
    public const string Rejected = "REJECTED";
    public const string Different = "DIFFERENT";
    public const string Unreadable = "UNREADABLE";
    public const string Failed = "FAILED";
    // Issued invoices that wait for a correction (PlatformProblemCodes.ToCorrect): nothing failed.
    public const string ToCorrect = "TO_CORRECT";
    // The last whole comparison found differences and its rows are gone: whether they stand is not known.
    public const string Unknown = "UNKNOWN";
}
