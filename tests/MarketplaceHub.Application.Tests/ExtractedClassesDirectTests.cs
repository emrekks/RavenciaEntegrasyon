using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The classes the catalogue and invoicing facades were split into (Dec 2026), each built here on its own instead of
// through CatalogService / InvoicingBillingService. Only what a class decides before it reads anything is checked
// here: a model-only context (no server) throws on the first query, so a test that passes proves the answer came from
// the class's own rule. The rules that need rows are in the PostgreSQL partials (*.DirectClasses.cs).
internal static class ModelOnlyContext
{
    // Port 1 is closed: a query fails at once instead of reaching any local server.
    public static AppDbContext Create() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=model-only;Timeout=2").Options);

    public static (string Code, int Status) Error<T>(ServiceResult<T> result)
    {
        Assert.False(result.Succeeded);
        return (result.Error!.Code, result.Error.Status);
    }

    // The call goes on to a query: what fails is the connection to the closed port, not anything before it.
    public static async Task ReachesTheDatabaseAsync(Func<Task> call)
    {
        var thrown = await Assert.ThrowsAnyAsync<Exception>(call);
        for (var cause = thrown; cause is not null; cause = cause.InnerException)
            if (cause is NpgsqlException) return;
        Assert.Fail($"Not a database failure: {thrown}");
    }

    public static string OnlyField<T>(ServiceResult<T> result) => Assert.Single(result.Error!.FieldErrors!.Keys);
}

public sealed class CatalogTaxonomyServiceDirectTests
{
    private static CatalogTaxonomyService Service(AppDbContext db) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), TimeProvider.System, requirementsCache: null);

    [Theory]
    [InlineData("COLOR", "TEXT", "dataType")]
    [InlineData("", "TEXT", "dataType")]
    [InlineData("TEXT", "   ", "code")]
    [InlineData("NUMBER", "", "code")]
    public async Task An_attribute_needs_a_known_type_and_a_code(string dataType, string code, string field)
    {
        using var db = ModelOnlyContext.Create();
        var result = await Service(db).CreateAttributeAsync(Guid.NewGuid(), new CreateAttributeCommand(code, "Renk", dataType, null, null, []), CancellationToken.None);
        Assert.Equal(("VALIDATION_FAILED", 422), ModelOnlyContext.Error(result));
        Assert.Equal(field, ModelOnlyContext.OnlyField(result));
    }

    [Fact]
    public async Task An_attribute_code_of_ninety_seven_characters_is_refused_and_ninety_six_reaches_the_database()
    {
        using var db = ModelOnlyContext.Create();
        var tooLong = await Service(db).CreateAttributeAsync(Guid.NewGuid(), new CreateAttributeCommand(new string('k', 97), "Renk", "TEXT", null, null, []), CancellationToken.None);
        Assert.Equal("code", ModelOnlyContext.OnlyField(tooLong));
        // 96 characters pass every rule the class checks by itself: the next step is the database read.
        await ModelOnlyContext.ReachesTheDatabaseAsync(() => Service(db).CreateAttributeAsync(Guid.NewGuid(), new CreateAttributeCommand(new string('k', 96), "Renk", "TEXT", null, null, []), CancellationToken.None));
    }

    [Fact]
    public async Task Attribute_values_must_differ_after_normalising_and_a_selection_needs_one()
    {
        using var db = ModelOnlyContext.Create();
        var service = Service(db);
        var repeated = await service.CreateAttributeAsync(Guid.NewGuid(),
            new CreateAttributeCommand("RENK", "Renk", "SINGLE_SELECT", "SINGLE", null, [new(" Siyah ", 0), new("SİYAH", 1)]), CancellationToken.None);
        Assert.Equal(("VALIDATION_FAILED", "values", "Aynı özellik değeri tekrarlanamaz."), (repeated.Error!.Code, ModelOnlyContext.OnlyField(repeated), repeated.Error.Message));
        foreach (var selection in new[] { "SINGLE_SELECT", "MULTI_SELECT" })
        {
            var empty = await service.CreateAttributeAsync(Guid.NewGuid(), new CreateAttributeCommand("RENK", "Renk", selection, null, null, []), CancellationToken.None);
            Assert.Equal(("values", "Seçimli özellik en az bir değer ister."), (ModelOnlyContext.OnlyField(empty), empty.Error!.Message));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task A_rename_needs_a_name_of_one_to_one_hundred_sixty_characters(string? name)
    {
        using var db = ModelOnlyContext.Create();
        var service = Service(db);
        var blank = await service.RenameAttributeAsync(Guid.NewGuid(), Guid.NewGuid(), 1, new RenameAttributeCommand(name!), CancellationToken.None);
        Assert.Equal("name", ModelOnlyContext.OnlyField(blank));
        var tooLong = await service.RenameAttributeAsync(Guid.NewGuid(), Guid.NewGuid(), 1, new RenameAttributeCommand(new string('a', 161)), CancellationToken.None);
        Assert.Equal("name", ModelOnlyContext.OnlyField(tooLong));
    }

    [Fact]
    public async Task Brand_and_category_names_are_checked_before_anything_is_read()
    {
        using var db = ModelOnlyContext.Create();
        var service = Service(db);
        Assert.Equal(("name", "Marka adı 1-160 karakter olmalıdır."), Field(await service.CreateBrandAsync(Guid.NewGuid(), new CreateBrandCommand("  "), CancellationToken.None)));
        Assert.Equal(("name", "Marka adı 1-160 karakter olmalıdır."), Field(await service.CreateBrandAsync(Guid.NewGuid(), new CreateBrandCommand(new string('b', 161)), CancellationToken.None)));
        // Create and update of a category share one rule (CategoryNameError).
        Assert.Equal(("name", "Kategori adı 1-160 karakter olmalıdır."), Field(await service.UpdateCategoryAsync(Guid.NewGuid(), Guid.NewGuid(), 1, new UpdateCategoryCommand(" ", null, true), CancellationToken.None)));
        Assert.Equal(("name", "Kategori adı 1-160 karakter olmalıdır."), Field(await service.CreateCategoryAsync(Guid.NewGuid(), new CreateCategoryCommand(new string('c', 161), null), CancellationToken.None)));
    }

    [Fact]
    public async Task A_cursor_that_does_not_decode_is_an_argument_error_on_every_list()
    {
        using var db = ModelOnlyContext.Create();
        var service = Service(db);
        Assert.Equal("cursor", (await Assert.ThrowsAsync<ArgumentException>(() => service.ListCategoriesAsync(Guid.NewGuid(), 10, "not-a-cursor", CancellationToken.None))).ParamName);
        await Assert.ThrowsAsync<ArgumentException>(() => service.ListBrandsAsync(Guid.NewGuid(), 10, "not-a-cursor", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ListAttributesAsync(Guid.NewGuid(), 10, "not-a-cursor", CancellationToken.None));
    }

    private static (string Field, string Message) Field<T>(ServiceResult<T> result) => (ModelOnlyContext.OnlyField(result), result.Error!.Message);
}

public sealed class CatalogBulkEditServiceDirectTests
{
    private static CatalogBulkEditService Service(AppDbContext db) => new(db, TimeProvider.System);

    private static Guid[] Ids(int count) => [.. Enumerable.Range(0, count).Select(_ => Guid.NewGuid())];

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public async Task A_bulk_field_change_takes_one_to_five_hundred_cards(int count)
    {
        using var db = ModelOnlyContext.Create();
        Assert.Equal(("BULK_PRODUCT_LIMIT", 422), ModelOnlyContext.Error(await Service(db).BulkSetFieldAsync(Guid.NewGuid(), new BulkProductFieldCommand(Ids(count), BulkProductFields.VatRate, "20"), CancellationToken.None)));
    }

    [Fact]
    public async Task A_missing_selection_is_the_limit_refusal_and_an_unknown_field_names_the_field_with_400()
    {
        using var db = ModelOnlyContext.Create();
        var service = Service(db);
        Assert.Equal(("BULK_PRODUCT_LIMIT", 422), ModelOnlyContext.Error(await service.BulkSetFieldAsync(Guid.NewGuid(), new BulkProductFieldCommand(null, BulkProductFields.VatRate, "20"), CancellationToken.None)));
        var unknown = await service.BulkSetFieldAsync(Guid.NewGuid(), new BulkProductFieldCommand(Ids(1), "COLOUR", "Siyah"), CancellationToken.None);
        Assert.Equal(("VALIDATION_FAILED", 400), ModelOnlyContext.Error(unknown));
        Assert.Equal("field", ModelOnlyContext.OnlyField(unknown));
        var badRate = await service.BulkSetFieldAsync(Guid.NewGuid(), new BulkProductFieldCommand(Ids(1), BulkProductFields.VatRate, "18"), CancellationToken.None);
        Assert.Equal(("VALIDATION_FAILED", 400), ModelOnlyContext.Error(badRate));
        Assert.Equal("value", ModelOnlyContext.OnlyField(badRate));
    }

    [Theory]
    [InlineData("DRAFT")]
    [InlineData("draft")]
    [InlineData("0")]
    [InlineData("SOLD")]
    [InlineData("")]
    public async Task A_bulk_status_change_never_makes_a_draft_and_refuses_an_unknown_status(string status)
    {
        using var db = ModelOnlyContext.Create();
        var result = await Service(db).BulkSetStatusAsync(Guid.NewGuid(), new BulkProductStatusCommand(Ids(1), status), CancellationToken.None);
        Assert.Equal(("BULK_PRODUCT_STATUS_INVALID", 422), ModelOnlyContext.Error(result));
    }

    [Fact]
    public async Task A_bulk_status_change_counts_distinct_cards_against_the_limit()
    {
        using var db = ModelOnlyContext.Create();
        var service = Service(db);
        Assert.Equal(("BULK_PRODUCT_LIMIT", 422), ModelOnlyContext.Error(await service.BulkSetStatusAsync(Guid.NewGuid(), new BulkProductStatusCommand(Ids(501), "ACTIVE"), CancellationToken.None)));
        Assert.Equal(("BULK_PRODUCT_LIMIT", 422), ModelOnlyContext.Error(await service.BulkSetStatusAsync(Guid.NewGuid(), new BulkProductStatusCommand([], "ACTIVE"), CancellationToken.None)));
        // 600 copies of one card are one card: past the limit check, the next step is the database read.
        var one = Guid.NewGuid();
        await ModelOnlyContext.ReachesTheDatabaseAsync(() => service.BulkSetStatusAsync(Guid.NewGuid(), new BulkProductStatusCommand([.. Enumerable.Repeat(one, 600)], "ARCHIVED"), CancellationToken.None));
    }
}

public sealed class ProductDeleteServiceDirectTests
{
    private static ProductDeleteService Service(AppDbContext db) => new(db, TimeProvider.System);

    private static ProductVariant Variant(string signature) => new() { Id = Guid.NewGuid(), Sku = "S", SkuNormalized = "S", OptionSignature = signature };

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public async Task A_bulk_delete_and_its_preview_take_one_to_five_hundred_cards(int count)
    {
        using var db = ModelOnlyContext.Create();
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        Assert.Equal(("BULK_PRODUCT_LIMIT", 422), ModelOnlyContext.Error(await Service(db).BulkDeleteProductsAsync(Guid.NewGuid(), new BulkProductDeleteCommand(ids), CancellationToken.None)));
        Assert.Equal(("BULK_PRODUCT_LIMIT", 422), ModelOnlyContext.Error(await Service(db).PreviewProductDeleteAsync(Guid.NewGuid(), new BulkProductDeleteCommand(ids), CancellationToken.None)));
    }

    [Fact]
    public async Task A_preview_without_a_selection_is_the_limit_refusal()
    {
        using var db = ModelOnlyContext.Create();
        Assert.Equal(("BULK_PRODUCT_LIMIT", 422), ModelOnlyContext.Error(await Service(db).PreviewProductDeleteAsync(Guid.NewGuid(), new BulkProductDeleteCommand(null!), CancellationToken.None)));
    }

    [Fact]
    public async Task Nothing_named_blocks_nothing_without_a_read() =>
        Assert.Null(await Service(ModelOnlyContext.Create()).StockHistoryDeleteBlockAsync(Guid.NewGuid(), [], [], [], CancellationToken.None));

    [Fact]
    public async Task Only_an_option_less_placeholder_the_save_did_not_update_is_a_removal_candidate()
    {
        using var db = ModelOnlyContext.Create();
        var withOptions = Variant("Renk=Siyah");
        var updated = Variant("Tek Ürün");
        var notNamed = Variant("-");
        // No candidate: nothing is read and nothing is removed.
        var removable = await Service(db).RemovablePlaceholderVariantIdsAsync(Guid.NewGuid(), [withOptions, updated, notNamed], [withOptions.Id, updated.Id],
            deletingIds: [], createdCount: 3, updatedIds: new HashSet<Guid> { updated.Id }, CancellationToken.None);
        Assert.Empty(removable);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" - ")]
    [InlineData("tek ürün")]
    public async Task An_empty_dash_or_Tek_Urun_signature_is_a_placeholder_and_its_ties_are_read(string signature)
    {
        using var db = ModelOnlyContext.Create();
        var placeholder = Variant(signature);
        // A candidate: the class goes on to read what ties it (the model-only context cannot answer).
        await ModelOnlyContext.ReachesTheDatabaseAsync(() => Service(db).RemovablePlaceholderVariantIdsAsync(Guid.NewGuid(), [placeholder], [placeholder.Id], [], 1, new HashSet<Guid>(), CancellationToken.None));
    }
}

public sealed class CatalogPublicationServiceDirectTests
{
    [Theory]
    [InlineData("REJECTED", "TY-REJ-1", "TY-REJ-1")]
    [InlineData(" partial_rejected ", " TY-REJ-2 ", "TY-REJ-2")]
    [InlineData("REJECTED", "  ", null)]
    [InlineData("REJECTED", null, null)]
    [InlineData("LIVE", "TY-REJ-1", null)]
    [InlineData("APPROVAL_PENDING", "TY-REJ-1", null)]
    [InlineData(null, "TY-REJ-1", null)]
    public void The_card_shows_its_last_rejection_only_while_it_is_refused(string? status, string? code, string? expected) =>
        Assert.Equal(expected, CatalogPublicationService.PlatformRejectionReason(status, code));

    [Theory]
    [InlineData("REJECTED", "N11-1", "N11-1")]
    [InlineData("rejected", " N11-1 ", "N11-1")]
    // A variant's own refusal is only REJECTED; the card's partial refusal is not one of the variant's.
    [InlineData("PARTIAL_REJECTED", "N11-1", null)]
    [InlineData("LIVE", "N11-1", null)]
    [InlineData("REJECTED", "", null)]
    public void A_variant_shows_its_rejection_only_while_its_listing_is_rejected(string? status, string? code, string? expected) =>
        Assert.Equal(expected, CatalogPublicationService.VariantRejectionReason(status, code));

    [Fact]
    public async Task A_bulk_publication_needs_a_card_and_a_platform_and_at_most_a_thousand_cards()
    {
        using var db = ModelOnlyContext.Create();
        var service = new CatalogPublicationService(db, new ConfigurationBuilder().Build(), TimeProvider.System);
        Task<ServiceResult<BulkPublicationResult>> Send(IReadOnlyList<Guid> products, IReadOnlyList<Guid> connections) =>
            service.EnqueueBulkPublicationAsync(Guid.NewGuid(), Guid.NewGuid(), new BulkPublicationCommand(products, connections), "key", "corr", CancellationToken.None);

        foreach (var refused in new[] { await Send([], [Guid.NewGuid()]), await Send([Guid.NewGuid()], []), await Send(null!, null!) })
        {
            Assert.Equal(("VALIDATION_FAILED", 422), ModelOnlyContext.Error(refused));
            Assert.Equal(("productIds", "En az bir ürün ve bir platform seçin."), (ModelOnlyContext.OnlyField(refused), refused.Error!.Message));
        }
        var tooMany = await Send([.. Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid())], [Guid.NewGuid()]);
        Assert.Equal(("productIds", "Tek seferde en fazla 1000 ürün kartı yayınlanabilir."), (ModelOnlyContext.OnlyField(tooMany), tooMany.Error!.Message));
        // A repeated card counts once: 1001 copies of one card reach the database read.
        var one = Guid.NewGuid();
        await ModelOnlyContext.ReachesTheDatabaseAsync(() => Send([.. Enumerable.Repeat(one, 1001)], [Guid.NewGuid()]));
    }
}

public sealed class ProductViewBuilderDirectTests
{
    [Fact]
    public async Task No_cards_build_no_views_without_a_read() =>
        Assert.Empty(await new ProductViewBuilder(ModelOnlyContext.Create()).BuildProductViewsAsync(Guid.NewGuid(), [], [], CancellationToken.None, listShape: true));
}

public sealed class InvoiceWorkspaceReaderDirectTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static WorkspaceCandidate Candidate(InvoiceStatus? invoiceStatus = null, string? lastErrorCode = null, string label = "FATURA_YOK", ReturnDocumentNote? note = null,
        InvoiceReviewMark? mark = null, WorkspaceOrderClass? orderClass = null, string? manualInvoiceStatus = null, MarketplaceInvoiceStatus marketplaceInvoice = MarketplaceInvoiceStatus.NotInvoiced,
        Guid? invoiceId = null, bool replacedFound = false)
    {
        var orderId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        var packageId = Guid.NewGuid();
        return new WorkspaceCandidate(
            new WorkspacePackageProjection(packageId, "P-1", orderId, connectionId, "YKMP", null, ShipmentPackageStatus.Delivered, "Delivered", At, marketplaceInvoice, null, null, null, manualInvoiceStatus),
            new WorkspaceOrderProjection(orderId, "O-1", "DELIVERED", At, "{}", "{}", "{}"),
            new WorkspaceConnectionProjection(connectionId, PlatformCodes.Trendyol, "Trendyol", true, "PRODUCTION"),
            invoiceStatus is { } status ? new WorkspaceInvoiceProjection(invoiceId ?? Guid.NewGuid(), orderId, packageId, status, null, lastErrorCode, null, At, null, false) : null,
            label, CanCreateInvoice: invoiceStatus is null, IsDueSoon: false, DeliveredAt: At, InvoiceDueAt: null, Amount: 120m, CustomerName: "", InvoiceCreationEnabled: true,
            Mark: mark, ReturnDocument: note, Class: orderClass, ReplacedInvoiceFound: replacedFound);
    }

    private static InvoiceReviewMark Mark(string reasonKey, Guid? invoiceId = null) => new() { ReasonKey = reasonKey, InvoiceId = invoiceId };

    [Theory]
    [InlineData(null, "UNINVOICED")]
    [InlineData("", "UNINVOICED")]
    [InlineData("SOMETHING", "UNINVOICED")]
    [InlineData(" all ", "ALL")]
    [InlineData("HIDDEN", "ALL")]
    [InlineData("INVOICED", "INVOICED")]
    [InlineData("due_soon", "DUE_SOON")]
    [InlineData(InvoiceReviewPolicy.LegacyTab, InvoiceReviewPolicy.Tab)]
    [InlineData(InvoiceReviewPolicy.Tab, InvoiceReviewPolicy.Tab)]
    [InlineData(InvoiceNoInvoiceDuePolicy.LegacyTab, InvoiceNoInvoiceDuePolicy.CancelledTab)]
    [InlineData(InvoiceNoInvoiceDuePolicy.CancelledTab, InvoiceNoInvoiceDuePolicy.CancelledTab)]
    [InlineData(InvoiceNoInvoiceDuePolicy.ReturnsTab, InvoiceNoInvoiceDuePolicy.ReturnsTab)]
    public void A_linked_tab_is_mapped_to_one_of_the_lists_tabs(string? requested, string expected) =>
        Assert.Equal(expected, InvoiceWorkspaceReader.NormalizeWorkspaceTab(requested));

    [Theory]
    [InlineData("120", null, "120")]
    [InlineData("120", "1", "120")]
    [InlineData("120", "-0.5", "120")]
    [InlineData("120", "0", "0")]
    [InlineData("120", "0.5", "60")]
    [InlineData("10.01", "0.3333", "3.34")]
    [InlineData("0.05", "0.5", "0.03")]
    public void The_kept_amount_is_the_share_rounded_to_the_kurus_only_for_a_share_below_one(string amount, string? share, string expected) =>
        Assert.Equal(Dec(expected), InvoiceWorkspaceReader.KeptAmount(Dec(amount), share is null ? null : Dec(share)));

    private static decimal Dec(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    // K2-4: the order's set-aside invoice turned up at E-Faturam. A row without a reason of its own gets this one; a row with one keeps
    // it and says both, and a mark made for the own reason alone no longer holds.
    [Fact]
    public void An_old_invoice_found_at_the_provider_is_a_review_reason_of_its_own_or_beside_the_rows_reason()
    {
        var invoiceId = Guid.NewGuid();
        var completed = Candidate(InvoiceStatus.Completed, replacedFound: true, invoiceId: invoiceId);
        Assert.Equal(("replaced-invoice-found", "replaced-invoice-found:"), (InvoiceWorkspaceReader.WorkspaceReviewReason(completed), InvoiceWorkspaceReader.WorkspaceReviewKey(completed)));
        Assert.Null(InvoiceWorkspaceReader.WorkspaceReviewReason(Candidate(InvoiceStatus.Completed)));
        Assert.True(InvoiceWorkspaceReader.IsReviewMarked(completed with { Mark = Mark("replaced-invoice-found:", invoiceId) }));

        const string own = "creation-refused:EFATURAM_REQUEST_REJECTED";
        var refused = Candidate(InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", mark: Mark(own, invoiceId), invoiceId: invoiceId);
        Assert.True(InvoiceWorkspaceReader.IsReviewMarked(refused));
        var both = refused with { ReplacedInvoiceFound = true };
        Assert.Equal("creation-refused", InvoiceWorkspaceReader.WorkspaceReviewReason(both));
        Assert.Equal(own + "+old-invoice", InvoiceWorkspaceReader.WorkspaceReviewKey(both));
        Assert.False(InvoiceWorkspaceReader.IsReviewMarked(both));
        Assert.EndsWith("fazla olanı portalda iptal edin.", InvoiceReviewReasonTexts.Help("creation-refused", InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", null, false, replacedInvoiceFound: true), StringComparison.Ordinal);
        // The new invoice stopped for that very reason says it once.
        var stopped = Candidate(InvoiceStatus.ManualReview, InvoiceReplacedDraftPolicy.FoundCode, replacedFound: true);
        Assert.Equal("result-unknown:INVOICE_REPLACED_DRAFT_AT_PROVIDER", InvoiceWorkspaceReader.WorkspaceReviewKey(stopped));
        Assert.DoesNotContain("Ayrıca", InvoiceReviewReasonTexts.Help("result-unknown", InvoiceStatus.ManualReview, InvoiceReplacedDraftPolicy.FoundCode, null, false, replacedInvoiceFound: true), StringComparison.Ordinal);
    }

    [Fact]
    public void A_problem_state_of_the_invoice_is_the_first_review_reason_and_its_key_carries_the_code()
    {
        var refused = Candidate(InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", label: InvoiceLabelPolicy.ShopifyUnconfirmedInvoiceLabel);
        Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, InvoiceWorkspaceReader.WorkspaceProblem(refused));
        Assert.Equal("creation-refused", InvoiceWorkspaceReader.WorkspaceReviewReason(refused));
        Assert.Equal("creation-refused:EFATURAM_REQUEST_REJECTED", InvoiceWorkspaceReader.WorkspaceReviewKey(refused));
        var adjustment = Candidate(InvoiceStatus.AdjustmentRequired);
        Assert.Equal(("adjustment-required", "adjustment-required:"), (InvoiceWorkspaceReader.WorkspaceReviewReason(adjustment), InvoiceWorkspaceReader.WorkspaceReviewKey(adjustment)));
        // No panel invoice: no problem state.
        Assert.Null(InvoiceWorkspaceReader.WorkspaceProblem(Candidate()));
        Assert.Null(InvoiceWorkspaceReader.WorkspaceReviewReason(Candidate(InvoiceStatus.Accepted)));
    }

    [Fact]
    public void An_order_that_needs_no_invoice_is_never_a_review_item_even_with_a_problem_state()
    {
        var cancelled = new WorkspaceOrderClass(OrderCancelled: true, InvoiceSaleReturnScope.None, HasInvoice: false, NothingIssued: true, MovedToReturns: false);
        var candidate = Candidate(InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", orderClass: cancelled);
        Assert.True(candidate.NeedsNoInvoice);
        Assert.Null(InvoiceWorkspaceReader.WorkspaceReviewReason(candidate));
        Assert.Null(InvoiceWorkspaceReader.WorkspaceReviewKey(candidate));
    }

    [Fact]
    public void A_Shopify_row_waiting_for_confirmation_is_reviewed_under_a_key_without_a_code()
    {
        var candidate = Candidate(label: InvoiceLabelPolicy.ShopifyUnconfirmedInvoiceLabel);
        Assert.Equal(InvoiceReviewPolicy.ShopifyUnconfirmed, InvoiceWorkspaceReader.WorkspaceReviewReason(candidate));
        Assert.Equal($"{InvoiceReviewPolicy.ShopifyUnconfirmed}:", InvoiceWorkspaceReader.WorkspaceReviewKey(candidate));
    }

    [Fact]
    public void A_return_document_note_is_a_reason_while_open_or_while_a_mark_holds_its_own_words()
    {
        const string summary = "2 adet iade onaylandı";
        var key = InvoiceWorkspaceReader.ReturnDocumentKey(summary);
        Assert.Matches("^return-document:[0-9A-F]{16}$", key);
        Assert.Equal(key, InvoiceWorkspaceReader.ReturnDocumentKey(summary));
        Assert.NotEqual(key, InvoiceWorkspaceReader.ReturnDocumentKey("3 adet iade onaylandı"));

        Assert.Equal(InvoiceReviewPolicy.ReturnDocument, InvoiceWorkspaceReader.WorkspaceReviewReason(Candidate(note: new(summary, Open: true))));
        Assert.Equal(key, InvoiceWorkspaceReader.WorkspaceReviewKey(Candidate(note: new(summary, Open: true))));
        // Closed: still the reason while the owner's mark was set on these very words (so the mark keeps showing in the list).
        Assert.Equal(InvoiceReviewPolicy.ReturnDocument, InvoiceWorkspaceReader.WorkspaceReviewReason(Candidate(note: new(summary, Open: false), mark: Mark(key))));
        // Closed and marked on other words, or not marked: no reason.
        Assert.Null(InvoiceWorkspaceReader.WorkspaceReviewReason(Candidate(note: new(summary, Open: false), mark: Mark(InvoiceWorkspaceReader.ReturnDocumentKey("eski not")))));
        Assert.Null(InvoiceWorkspaceReader.WorkspaceReviewReason(Candidate(note: new(summary, Open: false))));
    }

    [Theory]
    [InlineData("UPLOADED", MarketplaceInvoiceStatus.NotInvoiced, true)]
    // A hand-set "Fatura bekliyor" decides over the marketplace's own observation.
    [InlineData("PENDING", MarketplaceInvoiceStatus.Invoiced, false)]
    [InlineData(null, MarketplaceInvoiceStatus.Invoiced, true)]
    [InlineData(null, MarketplaceInvoiceStatus.Received, true)]
    [InlineData(null, MarketplaceInvoiceStatus.NotInvoiced, false)]
    [InlineData("OTHER", MarketplaceInvoiceStatus.Received, true)]
    public void A_hand_set_status_decides_and_otherwise_the_marketplace_observation_does(string? manual, MarketplaceInvoiceStatus observed, bool expected) =>
        Assert.Equal(expected, InvoiceWorkspaceReader.HasMarketplaceInvoiceObservation(Candidate(manualInvoiceStatus: manual, marketplaceInvoice: observed)));
}
