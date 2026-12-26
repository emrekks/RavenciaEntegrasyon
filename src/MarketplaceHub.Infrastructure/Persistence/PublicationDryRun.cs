using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The publish window's pre-check is the send itself run for its answer alone (owner, 22 Dec 2026: "hata verecekse orada
// seçtirmeden göstermesi gerekirdi"; Pazarama was selectable while the send refused its brand). The gates and composers of
// Yayınla take this object: with none (the send) the first refusal ends the build, as it always did; with one, each refusal
// is noted and the build goes on as far as it can, so the window lists them all. There is one rule set, never a second copy
// of it: what a send refuses, a dry run notes. Nothing is written and no marketplace is called.
internal sealed class PublicationDryRun(IReadOnlyDictionary<Guid, ChannelOffer> plannedOffers, PublicationSharedReads? shared = null)
{
    /// <summary>What the cards of one readiness read share (PublicationSharedReads).</summary>
    public PublicationSharedReads? Shared => shared;

    // Refusals that leave every variant's item buildable, so the build still looks at the items behind them.
    private static readonly HashSet<string> BesideTheItems = new(StringComparer.Ordinal)
    {
        BrandMappingRequirement.Code, PublicationValueRefusal.Code, "BRAND_REQUIRED", "PRODUCT_TITLE_INVALID", "PRODUCT_DESCRIPTION_INVALID", "ORIGIN_INVALID",
        "N11_SHIPMENT_TEMPLATE_REQUIRED", "N11_PREPARING_DAY_INVALID", "PRODUCT_APPROVAL_CONTENT_SPLIT",
        "EXTERNAL_WRITES_DISABLED", "SHOPIFY_PUBLICATION_SCOPES_REQUIRED", "HEPSIBURADA_AUTHENTICATION_UNVERIFIED",
        "HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED", PttAvmManualWritePolicy.DisabledCode
    };

    private readonly List<ServiceError> refusals = [];
    private readonly HashSet<string> noted = new(StringComparer.Ordinal);

    public IReadOnlyList<ServiceError> Refusals => refusals;

    private readonly List<PublicationLeftOutVariant> leftOut = [];

    /// <summary>The variants the send goes without (Yayınla adding to a card already there): a warning each, never a stop.</summary>
    public IReadOnlyList<PublicationLeftOutVariant> LeftOut => leftOut;

    public void LeaveOut(Guid variantId, string sku, IReadOnlyList<ServiceError> reasons) => leftOut.Add(new(variantId, sku, reasons));

    /// <summary>Every variant was left out, so the send stops: what would have been a warning each is why it does.</summary>
    public void NoVariantCanGo()
    {
        foreach (var variant in leftOut)
            foreach (var reason in variant.Reasons) NoteVariant(reason, variant.Sku);
        leftOut.Clear();
    }

    /// <summary>Whether what was found keeps the variants' items from being built at all.</summary>
    public bool StopsItems => refusals.Any(refusal => !BesideTheItems.Contains(refusal.Code));

    // `about` names what the refusal is about when the message alone does not: the same finding on sixteen variants (each
    // message carries its stock code) is one reason, not sixteen.
    public void Note(ServiceError refusal, string? about = null)
    {
        // A price row that cannot be made (PublicationOfferPlan: no price, no KDV) is the reason; that it is missing then is the same finding.
        if (refusal.Code == "CHANNEL_OFFER_REQUIRED" && refusals.Any(x => x.Code is "CHANNEL_OFFER_REQUIRED" or "VAT_RATE_REQUIRED")) return;
        // The same words about another field of the store, or another value of it, are another finding: each is fixed on its own.
        var target = Target(refusal);
        if (refusals.Any(x => x.Code == refusal.Code && x.Message == refusal.Message && Target(x) == target)) return;
        if (noted.Add($"{refusal.Code}|{about ?? refusal.Message}|{target}")) refusals.Add(refusal);
    }

    /// <summary>One variant's refusal: the other variants with the same finding add nothing.</summary>
    public void NoteVariant(ServiceError refusal, string sku) => Note(refusal, WithoutSku(refusal.Message, sku));

    internal static string WithoutSku(string message, string sku) => message.Replace(sku.Trim().Length == 0 ? "''" : sku.Trim(), "", StringComparison.Ordinal);

    private static string Target(ServiceError refusal) => string.Join('|', new[] { PublicationRefusalFields.ExternalAttribute, PublicationRefusalFields.LocalValue }
        .Select(name => string.Join(',', refusal.FieldErrors?.GetValueOrDefault(name) ?? [])));

    // The price rows the send would find: the stored ones, and those the publish writes just before it (PublicationOfferPlan).
    internal void Overlay(Dictionary<Guid, ChannelOffer> stored, IEnumerable<Guid> variantIds)
    {
        foreach (var id in variantIds)
            if (plannedOffers.TryGetValue(id, out var planned)) stored[id] = planned;
    }
}

// Reasons: every one found, the first being the one the send names (PublicationSkippedVariant).
internal sealed record PublicationLeftOutVariant(Guid VariantId, string Sku, IReadOnlyList<ServiceError> Reasons);

// The one build of a PTT AVM or Shopify model family a check runs for the cards that give it the same inputs (ProductFamilyInputs):
// the composer sends every colour card of the family together, so its answer about them is the same whichever card asked.
internal sealed class SharedFamilyBuild(PublicationDryRun run)
{
    private ServiceResult<ProductPublicationDraft>? built;

    public async Task<ServiceResult<ProductPublicationDraft>> AnswerAsync(PublicationDryRun card, Func<PublicationDryRun?, Task<ServiceResult<ProductPublicationDraft>>> build)
    {
        built ??= await build(run);
        foreach (var refusal in run.Refusals) card.Note(refusal);
        return built;
    }
}

internal static class PublicationDryRunExtensions
{
    /// <summary>The refusal that ends a send; null in a dry run, which notes it and goes on.</summary>
    public static ServiceResult<T>? Stops<T>(this PublicationDryRun? run, ServiceResult<T> refusal, string? about = null)
    {
        if (run is null || refusal.Error is not { } error) return refusal;
        run.Note(error, about);
        return null;
    }

    /// <summary>As <see cref="Stops{T}"/> for one variant's refusal: the other variants with the same finding add nothing.</summary>
    public static ServiceResult<T>? StopsVariant<T>(this PublicationDryRun? run, ServiceResult<T> refusal, string sku) =>
        run.Stops(refusal, refusal.Error is { } error ? PublicationDryRun.WithoutSku(error.Message, sku) : null);

    /// <summary>The first refusal a dry run noted, before a step that needs everything in order; null for a send.</summary>
    public static ServiceResult<T>? Found<T>(this PublicationDryRun? run) => run is { Refusals: [var first, ..] }
        ? ServiceResult<T>.Fail(first.Code, first.Message, first.Status, first.FieldErrors) : null;

    /// <summary>As <see cref="Found{T}"/>, only when the refusals keep the items from being built.</summary>
    public static ServiceResult<T>? FoundBeforeItems<T>(this PublicationDryRun? run) => run is { StopsItems: true } ? run.Found<T>() : null;

    /// <summary>The listing profile the send finds: Yayınla opens a missing one and switches a disabled one on just before it.</summary>
    public static ChannelListingProfile? ProfileOf(this PublicationDryRun? run, ChannelListingProfile? stored, Guid tenantId, Guid productId, Guid connectionId)
    {
        if (run is null) return stored;
        // The rows are read without tracking: this changes the copy in memory only.
        if (stored is not null) { stored.Enabled = true; return stored; }
        return new ChannelListingProfile { Id = Guid.Empty, TenantId = tenantId, ProductId = productId, ConnectionId = connectionId, DesiredStatus = "DRAFT", ActualStatus = "UNKNOWN", Enabled = true };
    }

    /// <summary>The active price rows the send finds, the ones Yayınla writes just before it included.</summary>
    public static Dictionary<Guid, ChannelOffer> OffersOf(this PublicationDryRun? run, Dictionary<Guid, ChannelOffer> stored, IEnumerable<Guid> variantIds)
    {
        run?.Overlay(stored, variantIds);
        return stored;
    }
}
