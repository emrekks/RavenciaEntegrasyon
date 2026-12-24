using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed partial class ApiDbContextMoveRound3aPostgreSqlTests
{
    private const string CreatePath = "/api/v1/invoice-workspace/manual-documents";

    private static MultipartFormDataContent DocumentForm(Guid? orderId, byte[]? pdf = null, params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        if (orderId is { } id) form.Add(new StringContent(id.ToString("D")), "orderId");
        foreach (var (name, value) in fields) form.Add(new StringContent(value), name);
        if (pdf is not null)
        {
            var file = new ByteArrayContent(pdf);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
            form.Add(file, "file", "belge.pdf");
        }
        return form;
    }

    private static readonly DateTimeOffset IssuedAt = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    private static (string, string)[] UrlFields(string url = "https://invoices.example.com/r3a.pdf", string number = "ABC2026000000001") =>
        [("invoiceUrl", url), ("invoiceNumber", number), ("issuedAt", IssuedAt.ToString("O"))];

    // ---- Faturalar › Manuel Belge Ekle

    [PostgreSqlFact]
    public async Task ManualOrderDocument_IsCheckedStepByStepBeforeAnythingIsStored()
    {
        using var host = Host();
        var world = await SeedWorldAsync("md1");
        var other = await SeedWorldAsync("md2", tenantId: await OtherTenantIdAsync());
        var cancelled = await SeedWorldAsync("md3", derivedStatus: "CANCELLED");
        var unsupported = await SeedWorldAsync("md4", "TRENDYOL_EFATURAM");
        var noPackage = await SeedWorldAsync("md5");
        var n11 = await SeedWorldAsync("md6", "N11");
        await WithDbAsync(db => db.ShipmentPackages.Where(x => x.Id == noPackage.Package.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, ShipmentPackageStatus.Cancelled)));
        var (operations, csrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        var (readOnly, readOnlyCsrf) = await SignInAsync(host, fixture, MembershipRole.ReadOnly);
        using (operations)
        using (readOnly)
        {
            async Task<(HttpStatusCode, string)> Post(Guid? orderId, byte[]? pdf, params (string, string)[] fields)
            {
                var reply = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(orderId, pdf, fields));
                return (reply.Status, reply.Status == HttpStatusCode.OK ? "" : reply.Code);
            }

            Assert.Equal(HttpStatusCode.Forbidden, (await CallAsync(readOnly, readOnlyCsrf, HttpMethod.Post, CreatePath, content: DocumentForm(world.Order.Id, null, UrlFields()))).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(world.Order.Id, null, UrlFields()), withKey: false)).Status);
            Assert.Equal("INVOICE_DOCUMENT_FORM_REQUIRED", (await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, new { orderId = world.Order.Id })).Code);
            Assert.Equal((HttpStatusCode.BadRequest, "INVOICE_ORDER_REQUIRED"), await Post(null, null, UrlFields()));
            Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), await Post(other.Order.Id, null, UrlFields()));
            Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), await Post(Guid.NewGuid(), null, UrlFields()));
            Assert.Equal((HttpStatusCode.Conflict, "ORDER_CANCELLED_INVOICE_LOCKED"), await Post(cancelled.Order.Id, null, UrlFields()));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_MARKETPLACE_UNSUPPORTED"), await Post(unsupported.Order.Id, null, UrlFields()));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_PACKAGE_REQUIRED"), await Post(noPackage.Order.Id, null, UrlFields()));
            // The source: a file or a link, never both and never none.
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_DOCUMENT_SOURCE_REQUIRED"), await Post(world.Order.Id, null));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_DOCUMENT_SOURCE_REQUIRED"), await Post(world.Order.Id, PdfBytes("both"), UrlFields()));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_DOCUMENT_URL_INVALID"), await Post(world.Order.Id, null, UrlFields("http://invoices.example.com/r3a.pdf")));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_DOCUMENT_URL_INVALID"), await Post(world.Order.Id, null, UrlFields("https://localhost/r3a.pdf")));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_NUMBER_INVALID"), await Post(world.Order.Id, null, UrlFields(number: new string('A', 65))));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_NUMBER_INVALID"), await Post(n11.Order.Id, null, UrlFields(number: "not-gib")));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_DOCUMENT_URL_INVALID"), await Post(n11.Order.Id, null, UrlFields("https://invoices.example.com/r3a")));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_DATE_INVALID"), await Post(world.Order.Id, null, ("invoiceUrl", "https://invoices.example.com/r3a.pdf"), ("issuedAt", "not a date")));
            Assert.Equal((HttpStatusCode.UnsupportedMediaType, "INVOICE_DOCUMENT_TYPE_UNSUPPORTED"), await Post(world.Order.Id, Encoding.ASCII.GetBytes("not a pdf")));
            var orderIds = new[] { world.Order.Id, other.Order.Id, cancelled.Order.Id, unsupported.Order.Id, noPackage.Order.Id, n11.Order.Id };
            Assert.Empty(await WithDbAsync(db => db.ManualOrderInvoiceDocuments.AsNoTracking().Where(x => orderIds.Contains(x.OrderId)).ToListAsync()));
            Assert.DoesNotContain(await AuditAsync(fixture.TenantId, "MANUAL_ORDER_INVOICE_DOCUMENT_ADDED"), x => orderIds.Select(id => id.ToString("D")).Contains(x.TargetId));
        }
    }

    [PostgreSqlFact]
    public async Task ManualOrderDocument_IsStoredReplacedAndAnsweredAgainByItsIdempotencyKey()
    {
        using var host = Host();
        var world = await SeedWorldAsync("md7");
        var ownTenantOther = await SeedWorldAsync("md8");
        var otherTenant = await OtherTenantIdAsync();
        var (operations, csrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        using (operations)
        {
            var first = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(world.Order.Id, null, UrlFields()));
            Assert.Equal(HttpStatusCode.OK, first.Status);
            Assert.Equal("{\"id\":\"<id>\",\"documentType\":\"URL\",\"documentUrl\":\"https://invoices.example.com/r3a.pdf\",\"invoiceNumber\":\"ABC2026000000001\",\"status\":\"ACTIVE\",\"duplicate\":false}", first.Body);
            var firstId = first.Json.GetProperty("id").GetGuid();
            var row = await WithDbAsync(db => db.ManualOrderInvoiceDocuments.AsNoTracking().SingleAsync(x => x.Id == firstId));
            Assert.Equal((world.Order.Id, world.Market.Id, "URL", "ACTIVE", IssuedAt, 1L, (Guid?)null, (string?)null), (row.OrderId, row.ConnectionId, row.DocumentType, row.Status, row.IssuedAt, row.Version, row.FileAssetId, row.Sha256));
            Assert.Null(row.PackageId);
            var line = Assert.Single(await AuditAsync(fixture.TenantId, "MANUAL_ORDER_INVOICE_DOCUMENT_ADDED", world.Order.Id));
            Assert.Equal(("Order", world.Order.Id.ToString("D"), "URL"), (line.TargetType, line.TargetId, line.Reason));

            // A newer document replaces the active one; the older row keeps its content and steps back (version 2).
            var second = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(world.Order.Id, null, UrlFields("https://invoices.example.com/r3a-2.pdf", "ABC2026000000002")));
            Assert.Equal(HttpStatusCode.OK, second.Status);
            var rows = await WithDbAsync(db => db.ManualOrderInvoiceDocuments.AsNoTracking().Where(x => x.OrderId == world.Order.Id).OrderBy(x => x.CreatedAt).ToListAsync());
            Assert.Equal([("REPLACED", 2L), ("ACTIVE", 1L)], rows.Select(x => (x.Status, x.Version)));

            // The same key sent again reaches the stored row: the same request is answered again, another one is refused.
            // (The middleware answers a repeat of a request it saw; a row stored under the key by another way reaches the endpoint.)
            var key = $"r3a-key-{Guid.NewGuid():N}";
            var stored = new ManualOrderInvoiceDocument
            {
                Id = Guid.CreateVersion7(),
                TenantId = fixture.TenantId,
                OrderId = ownTenantOther.Order.Id,
                ConnectionId = ownTenantOther.Market.Id,
                InvoiceNumber = "ABC2026000000003",
                IssuedAt = IssuedAt,
                IdempotencyKey = key,
                DocumentType = "URL",
                DocumentUrl = "https://invoices.example.com/r3a-3.pdf",
                Status = "ACTIVE",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await WithDbAsync(async db => { db.ManualOrderInvoiceDocuments.Add(stored); await db.SaveChangesAsync(); });
            var same = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(ownTenantOther.Order.Id, null, UrlFields("https://invoices.example.com/r3a-3.pdf", "ABC2026000000003")), key: key);
            Assert.Equal(HttpStatusCode.OK, same.Status);
            Assert.Equal($"{{\"id\":\"{stored.Id}\",\"documentType\":\"URL\",\"documentUrl\":\"https://invoices.example.com/r3a-3.pdf\",\"invoiceNumber\":\"ABC2026000000003\",\"status\":\"ACTIVE\",\"duplicate\":true}}", same.Text);
            var different = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(ownTenantOther.Order.Id, null, UrlFields("https://invoices.example.com/r3a-3.pdf", "ABC2026000000009")), key: key);
            Assert.Equal((HttpStatusCode.Conflict, "IDEMPOTENCY_KEY_REUSED"), (different.Status, different.Code));
            Assert.Single(await WithDbAsync(db => db.ManualOrderInvoiceDocuments.AsNoTracking().Where(x => x.OrderId == ownTenantOther.Order.Id).ToListAsync()));

            // Another tenant's row under the same key is not this tenant's prior request.
            var sharedKey = $"r3a-shared-{Guid.NewGuid():N}";
            var foreign = await SeedWorldAsync("md9", tenantId: otherTenant);
            await WithDbAsync(async db =>
            {
                db.ManualOrderInvoiceDocuments.Add(new ManualOrderInvoiceDocument { Id = Guid.CreateVersion7(), TenantId = otherTenant, OrderId = foreign.Order.Id, ConnectionId = foreign.Market.Id, IdempotencyKey = sharedKey, DocumentType = "URL", DocumentUrl = "https://invoices.example.com/other.pdf", Status = "ACTIVE", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
            });
            var mine = await SeedWorldAsync("md10");
            var created = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(mine.Order.Id, null, UrlFields()), key: sharedKey);
            Assert.Equal(HttpStatusCode.OK, created.Status);
            Assert.False(created.Json.GetProperty("duplicate").GetBoolean());
        }
    }

    [PostgreSqlFact]
    public async Task ManualOrderDocument_RefusesAnOrderThatAlreadyHasAnInvoiceAndAPdfWithoutAPublicAddress()
    {
        using var host = Host();
        var invoiced = await SeedWorldAsync("md11", invoiceStatus: InvoiceStatus.Accepted);
        var world = await SeedWorldAsync("md12");
        var (operations, csrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        // The shared host has no public document address.
        var (noAddress, noAddressCsrf) = await SignInAsync(fixture.Host!, fixture, MembershipRole.Operations);
        using (operations)
        using (noAddress)
        {
            var already = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(invoiced.Order.Id, null, UrlFields()));
            Assert.Equal((HttpStatusCode.Conflict, "INVOICE_ALREADY_EXISTS"), (already.Status, already.Code));
            Assert.Empty(await WithDbAsync(db => db.ManualOrderInvoiceDocuments.AsNoTracking().Where(x => x.OrderId == invoiced.Order.Id).ToListAsync()));

            var unavailable = await CallAsync(noAddress, noAddressCsrf, HttpMethod.Post, CreatePath, content: DocumentForm(world.Order.Id, PdfBytes("no address"), ("issuedAt", IssuedAt.ToString("O"))));
            Assert.Equal((HttpStatusCode.Conflict, "INVOICE_PUBLIC_DOCUMENT_URL_UNAVAILABLE"), (unavailable.Status, unavailable.Code));
            Assert.Empty(await WithDbAsync(db => db.ManualOrderInvoiceDocuments.AsNoTracking().Where(x => x.OrderId == world.Order.Id).ToListAsync()));
            Assert.False(await WithDbAsync(db => db.FileAssets.AnyAsync(x => x.TenantId == fixture.TenantId && x.Sha256 == Convert.ToHexString(SHA256.HashData(PdfBytes("no address"))))));

            var pdf = PdfBytes("with address");
            var created = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(world.Order.Id, pdf, ("issuedAt", IssuedAt.ToString("O"))));
            Assert.Equal(HttpStatusCode.OK, created.Status);
            Assert.Equal("PDF", created.Json.GetProperty("documentType").GetString());
            Assert.Equal(JsonValueKind.Null, created.Json.GetProperty("invoiceNumber").ValueKind);
            var url = created.Json.GetProperty("documentUrl").GetString()!;
            Assert.StartsWith($"{PublicBaseUrl}api/v1/public/manual-invoice-documents/", url, StringComparison.Ordinal);
            Assert.EndsWith("/content", url, StringComparison.Ordinal);
            var document = await WithDbAsync(db => db.ManualOrderInvoiceDocuments.AsNoTracking().SingleAsync(x => x.Id == created.Json.GetProperty("id").GetGuid()));
            var asset = await WithDbAsync(db => db.FileAssets.AsNoTracking().SingleAsync(x => x.Id == document.FileAssetId));
            Assert.Equal((Convert.ToHexString(SHA256.HashData(pdf)), "INVOICE_DOCUMENT_MANUAL", "ACTIVE", (long)pdf.Length), (document.Sha256, asset.Classification, asset.Status, asset.SizeBytes));
            var line = Assert.Single(await AuditAsync(fixture.TenantId, "MANUAL_ORDER_INVOICE_DOCUMENT_ADDED"), x => x.TargetId == world.Order.Id.ToString("D"));
            Assert.Equal($"PDF:{pdf.Length}", line.Reason);
        }
    }

    // ---- The panel's and the public link's download of a manual PDF

    [PostgreSqlFact]
    public async Task ManualOrderDocumentDownloads_ServeOnlyTheTenantsOwnActivePdf()
    {
        using var host = Host();
        var world = await SeedWorldAsync("dl1");
        var linkOnly = await SeedWorldAsync("dl2");
        var otherTenant = await OtherTenantIdAsync();
        var (operations, csrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        var (accounting, _) = await SignInAsync(host, fixture, MembershipRole.Accounting);
        var (readOnly, _) = await SignInAsync(host, fixture, MembershipRole.ReadOnly);
        using (operations)
        using (accounting)
        using (readOnly)
        {
            var pdf = PdfBytes("download");
            var created = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(world.Order.Id, pdf, ("issuedAt", IssuedAt.ToString("O"))));
            Assert.Equal(HttpStatusCode.OK, created.Status);
            var documentId = created.Json.GetProperty("id").GetGuid();
            var link = new Uri(created.Json.GetProperty("documentUrl").GetString()!).PathAndQuery;
            var linkOnlyReply = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(linkOnly.Order.Id, null, UrlFields()));
            var linkDocumentId = linkOnlyReply.Json.GetProperty("id").GetGuid();

            // READONLY holds no bearer invoice document (the Working gate).
            Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(readOnly, $"{CreatePath}/{documentId:D}/content")).Status);
            foreach (var client in new[] { operations, accounting })
            {
                var panel = await GetAsync(client, $"{CreatePath}/{documentId:D}/content");
                Assert.Equal(HttpStatusCode.OK, panel.Status);
                Assert.Equal(pdf, panel.Bytes);
                Assert.Equal("application/pdf", panel.ContentHeaders.ContentType?.MediaType);
                Assert.Equal("no-store, private", panel.Headers.CacheControl?.ToString());
                Assert.Equal("belge.pdf", panel.ContentHeaders.ContentDisposition?.FileNameStar ?? panel.ContentHeaders.ContentDisposition?.FileName);
            }
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(operations, $"{CreatePath}/{linkDocumentId:D}/content")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(operations, $"{CreatePath}/{Guid.NewGuid():D}/content")).Status);

            // A document of another tenant is not served to this one, by id or by a token minted for the other tenant.
            var foreignAssetId = Guid.CreateVersion7();
            var foreignDocumentId = Guid.CreateVersion7();
            var foreign = await SeedWorldAsync("dl3", tenantId: otherTenant);
            await WithDbAsync(async db =>
            {
                db.FileAssets.Add(new FileAsset { Id = foreignAssetId, TenantId = otherTenant, Classification = "INVOICE_DOCUMENT_MANUAL", RelativePath = "none/none.pdf", OriginalNameSafe = "x.pdf", MimeType = "application/pdf", SizeBytes = 1, Sha256 = new string('A', 64), Status = "ACTIVE", CreatedAt = DateTimeOffset.UtcNow });
                db.ManualOrderInvoiceDocuments.Add(new ManualOrderInvoiceDocument { Id = foreignDocumentId, TenantId = otherTenant, OrderId = foreign.Order.Id, ConnectionId = foreign.Market.Id, IdempotencyKey = $"r3a-{Guid.NewGuid():N}", DocumentType = "PDF", DocumentUrl = "https://x.invalid/", FileAssetId = foreignAssetId, Sha256 = new string('A', 64), Status = "ACTIVE", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
            });
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(operations, $"{CreatePath}/{foreignDocumentId:D}/content")).Status);

            using var anonymous = host.CreateClient();
            var pub = await GetAsync(anonymous, link);
            Assert.Equal(HttpStatusCode.OK, pub.Status);
            Assert.Equal(pdf, pub.Bytes);
            Assert.Equal("no-store, private", pub.Headers.CacheControl?.ToString());
            Assert.Equal(pdf, (await GetAsync(anonymous, link[..^"content".Length] + "invoice.pdf")).Bytes);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(anonymous, "/api/v1/public/manual-invoice-documents/not-a-token/content")).Status);
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var protection = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
                var mismatched = ManualOrderInvoiceDocumentLink.Create(protection, PublicBaseUrl, otherTenant, documentId);
                Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(anonymous, new Uri(mismatched).PathAndQuery)).Status);
                var urlOnly = ManualOrderInvoiceDocumentLink.Create(protection, PublicBaseUrl, fixture.TenantId, linkDocumentId);
                Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(anonymous, new Uri(urlOnly).PathAndQuery)).Status);
            }

            // L34-03: a file that is gone from the disk is "not found", in the panel and behind the public link.
            async Task RenameAsync(string from, string to) => await WithDbAsync(db => db.FileAssets.Where(x => x.TenantId == fixture.TenantId && db.ManualOrderInvoiceDocuments.Any(d => d.Id == documentId && d.FileAssetId == x.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.RelativePath, x => x.RelativePath.Replace(from, to))));
            await RenameAsync(".pdf", ".gone.pdf");
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(operations, $"{CreatePath}/{documentId:D}/content")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(anonymous, link)).Status);
            await RenameAsync(".gone.pdf", ".pdf");
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(anonymous, link)).Status);

            // A replaced PDF is no longer served, in the panel either.
            var replacement = await CallAsync(operations, csrf, HttpMethod.Post, CreatePath, content: DocumentForm(world.Order.Id, PdfBytes("download 2"), ("issuedAt", IssuedAt.ToString("O"))));
            Assert.Equal(HttpStatusCode.OK, replacement.Status);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(operations, $"{CreatePath}/{documentId:D}/content")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(anonymous, link)).Status);
        }
    }
}
