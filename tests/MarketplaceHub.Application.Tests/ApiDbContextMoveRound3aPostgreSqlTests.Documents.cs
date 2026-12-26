using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed partial class ApiDbContextMoveRound3aPostgreSqlTests
{
    private static byte[] PdfBytes(string mark) => Encoding.ASCII.GetBytes($"%PDF-1.4\n% {mark}\n%%EOF\n");

    private static MultipartFormDataContent FileForm(byte[] bytes, string contentType = "application/pdf", params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields) form.Add(new StringContent(value), name);
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "file", "fatura.pdf");
        return form;
    }

    // ---- Faturalar › Belge Yükle (a document of an existing invoice) and the downloads of an invoice's documents

    [PostgreSqlFact]
    public async Task InvoiceDocumentUpload_ChecksBeforeItStoresAndAnswersADuplicateWithTheStoredRow()
    {
        using var host = Host();
        var world = await SeedWorldAsync("up1", "TRENDYOL", invoiceStatus: InvoiceStatus.Accepted);
        var other = await SeedWorldAsync("up2", "TRENDYOL", tenantId: await OtherTenantIdAsync(), invoiceStatus: InvoiceStatus.Accepted);
        var (operations, csrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        var (readOnly, readOnlyCsrf) = await SignInAsync(host, fixture, MembershipRole.ReadOnly);
        using (operations)
        using (readOnly)
        {
            var path = $"/api/v1/invoices/{world.Invoice!.Id:D}/documents/manual";
            Assert.Equal(HttpStatusCode.Forbidden, (await CallAsync(readOnly, readOnlyCsrf, HttpMethod.Post, path, content: FileForm(PdfBytes("denied")))).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(operations, csrf, HttpMethod.Post, path, content: FileForm(PdfBytes("nokey")), withKey: false)).Status);
            var notForm = await CallAsync(operations, csrf, HttpMethod.Post, path, new { file = "x" });
            Assert.Equal((HttpStatusCode.BadRequest, "INVOICE_DOCUMENT_FORM_REQUIRED"), (notForm.Status, notForm.Code));
            // The form's content type is checked before the invoice is looked up; the lookup comes before the file is read.
            var missing = await CallAsync(operations, csrf, HttpMethod.Post, $"/api/v1/invoices/{Guid.NewGuid():D}/documents/manual", new { file = "x" });
            Assert.Equal(HttpStatusCode.BadRequest, missing.Status);
            var foreign = await CallAsync(operations, csrf, HttpMethod.Post, $"/api/v1/invoices/{other.Invoice!.Id:D}/documents/manual", content: FileForm(PdfBytes("foreign")));
            Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), (foreign.Status, foreign.Code));
            var unknown = await CallAsync(operations, csrf, HttpMethod.Post, $"/api/v1/invoices/{Guid.NewGuid():D}/documents/manual", content: FileForm(PdfBytes("unknown")));
            Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), (unknown.Status, unknown.Code));
            using (var noFile = new MultipartFormDataContent { { new StringContent("x"), "note" } })
            {
                var reply = await CallAsync(operations, csrf, HttpMethod.Post, path, content: noFile);
                Assert.Equal((HttpStatusCode.BadRequest, "INVOICE_DOCUMENT_FILE_REQUIRED"), (reply.Status, reply.Code));
            }
            var text = await CallAsync(operations, csrf, HttpMethod.Post, path, content: FileForm(Encoding.ASCII.GetBytes("not a pdf"), "text/plain"));
            Assert.Equal((HttpStatusCode.UnsupportedMediaType, "INVOICE_DOCUMENT_TYPE_UNSUPPORTED"), (text.Status, text.Code));
            var big = await CallAsync(operations, csrf, HttpMethod.Post, path, content: FileForm([.. PdfBytes("big"), .. new byte[10 * 1024 * 1024]]));
            Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "UPLOAD_TOO_LARGE"), (big.Status, big.Code));
            Assert.Empty(await WithDbAsync(db => db.InvoiceDocuments.AsNoTracking().Where(x => x.InvoiceId == world.Invoice.Id).ToListAsync()));

            var pdf = PdfBytes("first upload");
            var created = await CallAsync(operations, csrf, HttpMethod.Post, path, content: FileForm(pdf));
            Assert.Equal(HttpStatusCode.Created, created.Status);
            var document = Assert.Single(await WithDbAsync(db => db.InvoiceDocuments.AsNoTracking().Where(x => x.InvoiceId == world.Invoice.Id).ToListAsync()));
            Assert.Equal($"/api/v1/invoices/{world.Invoice.Id:D}/documents/{document.Id:D}/content", created.Headers.Location?.ToString());
            Assert.Equal("{\"id\":\"<id>\",\"documentType\":\"MANUAL_UPLOAD\",\"sha256\":\"<hash>\",\"createdAt\":\"<t>\",\"duplicate\":false}", created.Body);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(pdf)), document.Sha256);
            var asset = await WithDbAsync(db => db.FileAssets.AsNoTracking().SingleAsync(x => x.Id == document.FileAssetId));
            Assert.Equal(("INVOICE_DOCUMENT_MANUAL", "application/pdf", (long)pdf.Length, "ACTIVE", "fatura.pdf"), (asset.Classification, asset.MimeType, asset.SizeBytes, asset.Status, asset.OriginalNameSafe));
            var line = Assert.Single(await AuditAsync(fixture.TenantId, "INVOICE_DOCUMENT_MANUAL_UPLOAD", world.Invoice.Id));
            Assert.Equal(("Invoice", world.Invoice.Id.ToString("D"), $"application/pdf:{pdf.Length}"), (line.TargetType, line.TargetId, line.Reason));
            // Another provider's invoice is left as it is.
            var untouched = await WithDbAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == world.Invoice.Id));
            Assert.Equal((InvoiceStatus.Accepted, 1L), (untouched.Status, untouched.Version));

            var duplicate = await CallAsync(operations, csrf, HttpMethod.Post, path, content: FileForm(pdf));
            Assert.Equal(HttpStatusCode.OK, duplicate.Status);
            Assert.Equal("{\"id\":\"<id>\",\"documentType\":\"MANUAL_UPLOAD\",\"sha256\":\"<hash>\",\"createdAt\":\"<t>\",\"duplicate\":true}", duplicate.Body);
            Assert.Equal(document.Id, duplicate.Json.GetProperty("id").GetGuid());
            Assert.Null(duplicate.Headers.Location);
            Assert.Single(await WithDbAsync(db => db.InvoiceDocuments.AsNoTracking().Where(x => x.InvoiceId == world.Invoice.Id).ToListAsync()));
            Assert.Single(await AuditAsync(fixture.TenantId, "INVOICE_DOCUMENT_MANUAL_UPLOAD", world.Invoice.Id));

            // The downloads: the latest document, one by id, and none for another tenant's invoice.
            var latest = await GetAsync(operations, $"/api/v1/invoices/{world.Invoice.Id:D}/documents/latest/content");
            Assert.Equal(HttpStatusCode.OK, latest.Status);
            Assert.Equal(pdf, latest.Bytes);
            Assert.Equal("application/pdf", latest.ContentHeaders.ContentType?.MediaType);
            Assert.Equal("no-store, private", latest.Headers.CacheControl?.ToString());
            Assert.Equal(pdf, (await GetAsync(operations, $"/api/v1/invoices/{world.Invoice.Id:D}/documents/{document.Id:D}/content")).Bytes);
            // L15-4: the provider's document stands before a file uploaded after it; the upload is still served by its id.
            var provided = Guid.CreateVersion7();
            await WithDbAsync(async db =>
            {
                db.InvoiceDocuments.Add(new InvoiceDocument { Id = provided, TenantId = fixture.TenantId, InvoiceId = world.Invoice.Id, DocumentType = "PDF", FileAssetId = document.FileAssetId, Sha256 = new string('B', 64), CreatedAt = document.CreatedAt.AddHours(-1) });
                await db.SaveChangesAsync();
                Assert.Equal(provided, await new InvoiceDocumentReadService(db, null!).LatestDocumentIdAsync(fixture.TenantId, world.Invoice.Id, CancellationToken.None));
            });
            foreach (var invoiceId in new[] { other.Invoice.Id, Guid.NewGuid() })
            {
                var none = await GetAsync(operations, $"/api/v1/invoices/{invoiceId:D}/documents/latest/content");
                Assert.Equal((HttpStatusCode.NotFound, "INVOICE_PDF_NOT_READY"), (none.Status, none.Code));
                Assert.Equal("Faturanın PDF belgesi henüz arşivlenmedi.", none.Json.GetProperty("title").GetString());
            }
            // L34-01: the invoice page and its document stay readable while the store or E-Faturam is out of use, with nothing to press; a
            // connection whose data the owner hid stays closed.
            var market = await WithDbAsync(db => db.Orders.Where(x => x.Id == world.Invoice.OrderId).Select(x => x.ConnectionId).SingleAsync());
            var detail = $"/api/v1/invoices/{world.Invoice.Id:D}";
            foreach (var (connectionId, status) in new[] { (market, "DISABLED"), (world.Invoice.ProviderConnectionId, "DRAFT"), (market, "HIDDEN") })
            {
                await WithDbAsync(db => db.PlatformConnections.Where(x => x.Id == connectionId).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, status)));
                var expected = status == "HIDDEN" ? HttpStatusCode.NotFound : HttpStatusCode.OK;
                var page = await GetAsync(operations, detail);
                Assert.Equal((status, expected), (status, page.Status));
                if (expected == HttpStatusCode.OK) Assert.Empty(page.Json.GetProperty("allowedActions").EnumerateArray());
                Assert.Equal((status, expected), (status, (await GetAsync(operations, $"{detail}/documents/latest/content")).Status));
                Assert.Equal((status, expected), (status, (await GetAsync(operations, $"{detail}/documents/{document.Id:D}/content")).Status));
            }
            var foreignDocument = await GetAsync(operations, $"/api/v1/invoices/{other.Invoice.Id:D}/documents/{document.Id:D}/content");
            Assert.Equal(HttpStatusCode.NotFound, foreignDocument.Status);
        }
    }

    // A document uploaded to a Shopify invoice completes it (Shopify has no invoice of its own); a repeated upload of the same
    // file completes an invoice that is not completed any more, and leaves one document row.
    [PostgreSqlFact]
    public async Task InvoiceDocumentUpload_OnAShopifyInvoiceCompletesIt()
    {
        using var host = Host();
        var world = await SeedWorldAsync("up3", "SHOPIFY", invoiceStatus: InvoiceStatus.Accepted, providerIsMarket: true);
        await WithDbAsync(db => db.Invoices.Where(x => x.Id == world.Invoice!.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IssuedAt, (DateTimeOffset?)null)));
        var (admin, csrf) = await SignInAsync(host, fixture, MembershipRole.Administrator);
        using (admin)
        {
            var path = $"/api/v1/invoices/{world.Invoice!.Id:D}/documents/manual";
            var pdf = PdfBytes("shopify upload");
            var created = await CallAsync(admin, csrf, HttpMethod.Post, path, content: FileForm(pdf));
            Assert.Equal(HttpStatusCode.Created, created.Status);
            var completed = await WithDbAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == world.Invoice.Id));
            Assert.Equal((InvoiceStatus.Completed, 2L), (completed.Status, completed.Version));
            Assert.NotNull(completed.IssuedAt);

            await WithDbAsync(db => db.Invoices.Where(x => x.Id == world.Invoice.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, InvoiceStatus.Accepted)));
            var duplicate = await CallAsync(admin, csrf, HttpMethod.Post, path, content: FileForm(pdf));
            Assert.Equal(HttpStatusCode.OK, duplicate.Status);
            Assert.Equal("true", duplicate.Json.GetProperty("duplicate").ToString().ToLowerInvariant());
            var again = await WithDbAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == world.Invoice.Id));
            Assert.Equal((InvoiceStatus.Completed, 3L), (again.Status, again.Version));
            Assert.Single(await WithDbAsync(db => db.InvoiceDocuments.AsNoTracking().Where(x => x.InvoiceId == world.Invoice.Id).ToListAsync()));
            // Completed already: a further duplicate leaves the invoice alone.
            await CallAsync(admin, csrf, HttpMethod.Post, path, content: FileForm(pdf));
            Assert.Equal(3L, (await WithDbAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == world.Invoice.Id))).Version);
        }
    }

    // ---- The public links of an invoice's documents (no sign-in)

    [PostgreSqlFact]
    public async Task PublicInvoiceDocumentLink_ServesOnlyTheTenantsOwnPanelLinkAndStopsWhenWithdrawn()
    {
        using var host = Host();
        var world = await SeedWorldAsync("pl1", "PTTAVM", invoiceStatus: InvoiceStatus.Completed);
        var other = await SeedWorldAsync("pl2", "PTTAVM", tenantId: await OtherTenantIdAsync(), invoiceStatus: InvoiceStatus.Completed);
        var pdf = PdfBytes("public link");
        string link;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var files = scope.ServiceProvider.GetRequiredService<IPrivateFileStorage>();
            var protection = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
            var assetId = Guid.CreateVersion7();
            await using var content = new MemoryStream(pdf, writable: false);
            var stored = await files.SaveAsync(fixture.TenantId, $"{assetId:N}-invoice.pdf", "application/pdf", content, pdf.LongLength, CancellationToken.None);
            var asset = new FileAsset { Id = assetId, TenantId = fixture.TenantId, Classification = "INVOICE_DOCUMENT", RelativePath = stored, OriginalNameSafe = "invoice.pdf", MimeType = "application/pdf", SizeBytes = pdf.LongLength, Sha256 = Convert.ToHexString(SHA256.HashData(pdf)), Status = "ACTIVE", CreatedAt = DateTimeOffset.UtcNow };
            var row = new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, InvoiceId = world.Invoice!.Id, DocumentType = InvoiceDeliveredLinks.MarketplaceDeliveryDocumentType, FileAssetId = asset.Id, Sha256 = asset.Sha256, CreatedAt = DateTimeOffset.UtcNow };
            row.PermanentUrl = InvoiceDocumentLink.Create(protection, PublicBaseUrl, fixture.TenantId, world.Invoice.Id, row.Id);
            link = row.PermanentUrl;
            db.FileAssets.Add(asset);
            db.InvoiceDocuments.Add(row);
            // The same token minted for another tenant's invoice and this tenant's document is not served.
            var foreignToken = InvoiceDocumentLink.Create(protection, PublicBaseUrl, other.TenantId, other.Invoice!.Id, row.Id);
            await db.SaveChangesAsync();
            using var anonymous = host.CreateClient();
            using (var foreign = await anonymous.GetAsync(new Uri(foreignToken).PathAndQuery))
                Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }

        using var client = host.CreateClient();
        var served = await GetAsync(client, new Uri(link).PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, served.Status);
        Assert.Equal(pdf, served.Bytes);
        Assert.Equal("no-store, private", served.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, InvoiceDocumentLink.PdfAlias(link) is var alias ? new Uri(alias).PathAndQuery : "")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(client, "/api/v1/public/invoice-documents/not-a-token/content")).Status);

        // A removed marketplace link with none left to remove withdraws the public link; one still waiting does not.
        await WithDbAsync(async db =>
        {
            db.MarketplaceDeliveryStates.Add(new MarketplaceDeliveryState { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, InvoiceId = world.Invoice!.Id, ConnectionId = world.Market.Id, PackageId = world.Package.Id, AttemptNumber = 1, ExternalIdempotencyKey = $"r3a-{Guid.NewGuid():N}", RequestHash = "h", DeliveryType = "LINK", Status = MarketplaceInvoiceLinkRevocationPolicy.Removed, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(client, new Uri(link).PathAndQuery)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(client, new Uri(InvoiceDocumentLink.PdfAlias(link)).PathAndQuery)).Status);
    }
}
