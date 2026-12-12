using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// An invoice document is immutable (AppDbContext.GuardAppendOnlyAudit) but for one change (ID-1, audit 6 Dec 2026): a PDF
// stored without its provider link gets that link once, NULL to a value, with no other column moving. Every other change is
// still refused before the save reaches the database (the context below has none). The fetch that makes the allowed change
// is DocumentFetch_AStoredDocumentWithoutItsLink_GetsTheLinkOnce_AndQueuesTheDelivery (PostgreSQL).
public sealed class InvoiceDocumentImmutabilityTests
{
    private const string Link = "https://documents.example.test/fetched.pdf";

    private static AppDbContext ModelOnlyContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").Options);

    private static InvoiceDocument StoredDocument(string documentType = "PDF", string? permanentUrl = null) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = Guid.CreateVersion7(),
        InvoiceId = Guid.CreateVersion7(),
        DocumentType = documentType,
        FileAssetId = Guid.CreateVersion7(),
        Sha256 = "AABBCC",
        ExternalDocumentId = "external-document",
        PermanentUrl = permanentUrl,
        CreatedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero)
    };

    [Fact]
    public void TheMissingLinkOfAPdf_IsTheOneChangeAllowed()
    {
        using var db = ModelOnlyContext();
        var document = StoredDocument();
        var entry = db.InvoiceDocuments.Attach(document);
        document.PermanentUrl = Link;
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, entry.State);
        Assert.True(AppDbContext.IsMissingLinkFill(entry));
    }

    public static TheoryData<string, Action<InvoiceDocument>, string?, string> Refused() => new()
    {
        // A link once set is never replaced or cleared.
        { "replace the link", document => document.PermanentUrl = "https://documents.example.test/other.pdf", Link, "PDF" },
        { "clear the link", document => document.PermanentUrl = null, Link, "PDF" },
        // An empty link is no link.
        { "blank link", document => document.PermanentUrl = "  ", null, "PDF" },
        // The link with any other column.
        { "link and provider id", document => { document.PermanentUrl = Link; document.ExternalDocumentId = "other"; }, null, "PDF" },
        { "link and hash", document => { document.PermanentUrl = Link; document.Sha256 = "DDEEFF"; }, null, "PDF" },
        { "link and file", document => { document.PermanentUrl = Link; document.FileAssetId = Guid.CreateVersion7(); }, null, "PDF" },
        { "link and type", document => { document.PermanentUrl = Link; document.DocumentType = "XML"; }, null, "PDF" },
        { "link and time", document => { document.PermanentUrl = Link; document.CreatedAt = document.CreatedAt.AddSeconds(1); }, null, "PDF" },
        // Any other column alone.
        { "hash alone", document => document.Sha256 = "DDEEFF", null, "PDF" },
        { "provider id alone", document => document.ExternalDocumentId = null, Link, "PDF" },
        // Only a provider PDF row: the panel's delivery-link row is written with its link and never changes.
        { "not a PDF row", document => document.PermanentUrl = Link, null, "MARKETPLACE_DELIVERY" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task EveryOtherChange_IsStillRefused(string change, Action<InvoiceDocument> apply, string? storedLink, string documentType)
    {
        await using var db = ModelOnlyContext();
        var document = StoredDocument(documentType, storedLink);
        var entry = db.InvoiceDocuments.Attach(document);
        apply(document);
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, entry.State);
        Assert.False(AppDbContext.IsMissingLinkFill(entry), change);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        Assert.Equal("Invoice documents are immutable.", failure.Message);
    }

    [Fact]
    public async Task ADocument_IsNeverDeleted_NotEvenOneWithoutItsLink()
    {
        await using var db = ModelOnlyContext();
        var document = StoredDocument();
        db.InvoiceDocuments.Attach(document);
        db.InvoiceDocuments.Remove(document);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        Assert.Equal("Invoice documents are immutable.", failure.Message);
    }

    [Fact]
    public async Task AColumnMarkedChangedWithItsOwnValue_StillCountsAsAChange()
    {
        await using var db = ModelOnlyContext();
        var document = StoredDocument();
        var entry = db.InvoiceDocuments.Attach(document);
        document.PermanentUrl = Link;
        entry.Property(item => item.Sha256).IsModified = true;
        Assert.False(AppDbContext.IsMissingLinkFill(entry));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        Assert.Equal("Invoice documents are immutable.", failure.Message);
    }
}
