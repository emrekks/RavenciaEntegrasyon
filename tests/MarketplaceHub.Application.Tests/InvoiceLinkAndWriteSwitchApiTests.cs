using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Through the real API pipeline on the test database: a replaced manual invoice PDF stops being served (YENİ-01),
// READONLY does not get bearer invoice links (YENİ-02), the write switches are elevated like the master switch
// (YENİ-03), and an idempotency key holds for its route whatever the path's case or trailing slash (YENİ-06).
[Collection("postgres-integration")]
public sealed class InvoiceLinkAndWriteSwitchApiTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private WebApplicationFactory<SessionAuthMiddleware> Host() => fixture.Host!.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Marketplace:PublicBaseUrl", "https://hub.ravencia-test.com/");
        builder.UseSetting("FeatureFlags:ExternalWrites", "true");
    });

    private static async Task<(HttpClient Client, string Csrf)> SignInAsync(WebApplicationFactory<SessionAuthMiddleware> host, ApiEndToEndFixture fixture, MembershipRole role)
    {
        var client = host.CreateClient();
        using var csrfResponse = await client.GetAsync("/api/v1/auth/csrf");
        var csrf = (await csrfResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(role), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    private async Task<(Guid ConnectionId, Guid OrderId, Guid PackageId)> SeedOrderAsync(WebApplicationFactory<SessionAuthMiddleware> host, string code, bool externalWrites, string derivedStatus = "DELIVERED")
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow;
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = $"sec {code}", ExternalStoreId = $"{code}-{fixture.Run}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = externalWrites ? """{"ExternalWritesEnabled":true}""" : "{}" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connection.Id, ExternalOrderId = $"{code}-{fixture.Run}", OrderNumber = $"{code}-{fixture.Run}", Currency = "TRY", GrossAmount = 120m, NetAmount = 120m, OrderedAt = now.AddDays(-3), LastRemoteModifiedAt = now.AddDays(-3), CustomerSnapshotJson = "{\"micro\":false}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = derivedStatus, CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var package = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"{code}-pkg-{fixture.Run}", GrossAmount = 120m, NetAmount = 120m, CargoProviderExternalId = "YKMP", Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = now.AddDays(-1), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 };
        db.PlatformConnections.Add(connection); db.Orders.Add(order); db.ShipmentPackages.Add(package);
        await db.SaveChangesAsync();
        return (connection.Id, order.Id, package.Id);
    }

    private static async Task<JsonElement> UploadPdfAsync(HttpClient client, string csrf, Guid orderId, byte[] pdf)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(orderId.ToString("D")), "orderId");
        var file = new ByteArrayContent(pdf); file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "invoice.pdf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoice-workspace/manual-documents") { Content = form };
        request.Headers.Add("X-CSRF-TOKEN", csrf);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string PathOf(string url) => new Uri(url).PathAndQuery;

    private static string PdfAlias(string url) => PathOf(url)[..^"content".Length] + "invoice.pdf";

    // 25 Nov 2026: a fully cancelled order (its package still live) takes no hand-uploaded invoice; nothing is stored.
    [PostgreSqlFact]
    public async Task A_cancelled_order_refuses_a_manual_invoice_upload()
    {
        using var host = Host();
        var (_, orderId, _) = await SeedOrderAsync(host, "y08", externalWrites: false, derivedStatus: "CANCELLED");
        var (admin, csrf) = await SignInAsync(host, fixture, MembershipRole.Administrator);
        using (admin)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(orderId.ToString("D")), "orderId");
            var file = new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.4\n% cancelled\n%%EOF\n")); file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(file, "file", "invoice.pdf");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoice-workspace/manual-documents") { Content = form };
            request.Headers.Add("X-CSRF-TOKEN", csrf);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var response = await admin.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{(int)response.StatusCode}: {text}");
            Assert.Contains("ORDER_CANCELLED_INVOICE_LOCKED", text, StringComparison.Ordinal);
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.ManualOrderInvoiceDocuments.AnyAsync(x => x.OrderId == orderId));
        }
    }

    [PostgreSqlFact]
    public async Task A_replaced_manual_document_link_answers_404_and_its_file_is_archived()
    {
        using var host = Host();
        var (_, orderId, _) = await SeedOrderAsync(host, "y01", externalWrites: false);
        var (admin, csrf) = await SignInAsync(host, fixture, MembershipRole.Administrator);
        using (admin)
        {
            var oldPdf = Encoding.ASCII.GetBytes("%PDF-1.4\n% OLD invoice v1\n%%EOF\n");
            var newPdf = Encoding.ASCII.GetBytes("%PDF-1.4\n% NEW invoice v2\n%%EOF\n");
            var first = await UploadPdfAsync(admin, csrf, orderId, oldPdf);
            var oldUrl = first.GetProperty("documentUrl").GetString()!;
            using var anonymous = host.CreateClient();
            using (var beforeReplace = await anonymous.GetAsync(PathOf(oldUrl)))
                Assert.Equal(HttpStatusCode.OK, beforeReplace.StatusCode);

            var second = await UploadPdfAsync(admin, csrf, orderId, newPdf);
            var oldId = first.GetProperty("id").GetGuid();
            var newUrl = second.GetProperty("documentUrl").GetString()!;

            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var oldRow = await db.ManualOrderInvoiceDocuments.AsNoTracking().SingleAsync(x => x.Id == oldId);
                Assert.Equal("REPLACED", oldRow.Status);
                var asset = await db.FileAssets.AsNoTracking().SingleAsync(x => x.Id == oldRow.FileAssetId);
                Assert.Equal("ARCHIVED", asset.Status);
                Assert.NotNull(asset.ArchivedAt);
            }

            using var content = await anonymous.GetAsync(PathOf(oldUrl));
            using var pdfAlias = await anonymous.GetAsync(PdfAlias(oldUrl));
            Assert.Equal(HttpStatusCode.NotFound, content.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, pdfAlias.StatusCode);

            using var current = await anonymous.GetAsync(PathOf(newUrl));
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
            Assert.Equal(newPdf, await current.Content.ReadAsByteArrayAsync());
        }
    }

    [PostgreSqlFact]
    public async Task ReadOnly_gets_orders_and_the_invoice_workspace_without_bearer_invoice_links()
    {
        using var host = Host();
        var (_, orderId, packageId) = await SeedOrderAsync(host, "y02", externalWrites: false);
        var (admin, csrf) = await SignInAsync(host, fixture, MembershipRole.Administrator);
        string link;
        using (admin)
        {
            var uploaded = await UploadPdfAsync(admin, csrf, orderId, Encoding.ASCII.GetBytes("%PDF-1.4\n% READONLY\n%%EOF\n"));
            link = uploaded.GetProperty("documentUrl").GetString()!;
            // What a confirmed manual delivery records on the package (InvoicingJobProcessor).
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.ShipmentPackages.Where(x => x.Id == packageId).ExecuteUpdateAsync(u => u.SetProperty(x => x.MarketplaceInvoiceUrl, link));
            }
            // The roles that open invoice documents still get the link, from the order's detail; the list (compressed, PRF-006)
            // carries no link for any role, only that the order has one.
            using var adminOrders = await admin.GetAsync("/api/v1/orders?limit=100");
            var adminOrdersText = await adminOrders.Content.ReadAsStringAsync();
            Assert.DoesNotContain(link, adminOrdersText, StringComparison.Ordinal);
            Assert.DoesNotContain("/public/manual-invoice-documents/", adminOrdersText, StringComparison.Ordinal);
            Assert.True(OrderRow(adminOrdersText, orderId).GetProperty("hasInvoiceDocumentLink").GetBoolean());
            using var adminDetail = await admin.GetAsync($"/api/v1/orders/{orderId:D}");
            Assert.Contains(link, await adminDetail.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            using var adminWorkspace = await admin.GetAsync("/api/v1/invoice-workspace/page?pageSize=100&tab=all");
            Assert.Contains(link, await adminWorkspace.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        var (operations, _) = await SignInAsync(host, fixture, MembershipRole.Operations);
        using (operations)
        {
            using var operationsOrders = await operations.GetAsync("/api/v1/orders?limit=100");
            var operationsOrdersText = await operationsOrders.Content.ReadAsStringAsync();
            Assert.DoesNotContain(link, operationsOrdersText, StringComparison.Ordinal);
            Assert.True(OrderRow(operationsOrdersText, orderId).GetProperty("hasInvoiceDocumentLink").GetBoolean());
            using var operationsDetail = await operations.GetAsync($"/api/v1/orders/{orderId:D}");
            Assert.Contains(link, await operationsDetail.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        var (readOnly, _) = await SignInAsync(host, fixture, MembershipRole.ReadOnly);
        using (readOnly)
        {
            using var orders = await readOnly.GetAsync("/api/v1/orders?limit=100");
            var ordersText = await orders.Content.ReadAsStringAsync();
            using var detail = await readOnly.GetAsync($"/api/v1/orders/{orderId:D}");
            var detailText = await detail.Content.ReadAsStringAsync();
            using var workspace = await readOnly.GetAsync("/api/v1/invoice-workspace/page?pageSize=100&tab=all");
            var workspaceText = await workspace.Content.ReadAsStringAsync();
            using var workspaceDefault = await readOnly.GetAsync("/api/v1/invoice-workspace/page?pageSize=100");
            var workspaceDefaultText = await workspaceDefault.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, orders.StatusCode);
            Assert.Contains($"{orderId:D}", ordersText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            Assert.Equal(HttpStatusCode.OK, workspace.StatusCode);
            Assert.Contains($"{orderId:D}", workspaceText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(HttpStatusCode.OK, workspaceDefault.StatusCode);
            foreach (var text in new[] { ordersText, detailText, workspaceText, workspaceDefaultText })
            {
                Assert.DoesNotContain(link, text, StringComparison.Ordinal);
                Assert.DoesNotContain("/public/manual-invoice-documents/", text, StringComparison.Ordinal);
            }
            // Not even told that a link exists: the list offers READONLY no "Faturayı Gör", and the detail it would read has none.
            Assert.False(OrderRow(ordersText, orderId).GetProperty("hasInvoiceDocumentLink").GetBoolean());
            using var detailJson = JsonDocument.Parse(detailText);
            Assert.True(!detailJson.RootElement.TryGetProperty("invoiceDocumentUrl", out var detailLink) || detailLink.ValueKind == JsonValueKind.Null);
        }
    }

    // SEC-009: READONLY reads orders and the invoice workspace with the buyer's name cut to initials and the address,
    // phone, e-mail and identity number masked; a working role reads them whole. Storage keeps them unchanged.
    [PostgreSqlFact]
    public async Task ReadOnly_gets_orders_and_the_invoice_workspace_with_personal_data_masked()
    {
        using var host = Host();
        var (_, orderId, _) = await SeedOrderAsync(host, "s09", externalWrites: false);
        const string customer = """{"customerFirstName":"Zeynep","customerLastName":"Karamanoglu","customerEmail":"zeynep.sec009@example.com","customerPhone":"05559876543","identityNumber":"10000000146"}""";
        const string address = """{"firstName":"Zeynep","lastName":"Karamanoglu","address":"Bagdat Cad. No:77 Daire 9","phone":"05559876543","city":"Istanbul","district":"Kadikoy","countryCode":"TR"}""";
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Orders.Where(x => x.Id == orderId).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.CustomerSnapshotJson, customer)
                .SetProperty(x => x.ShipmentAddressSnapshotJson, address)
                .SetProperty(x => x.InvoiceAddressSnapshotJson, address));
        }
        string[] personal = ["Karamanoglu", "zeynep.sec009@example.com", "05559876543", "9876543", "10000000146", "Bagdat Cad"];

        var (operations, _) = await SignInAsync(host, fixture, MembershipRole.Operations);
        using (operations)
        {
            using var detail = await operations.GetAsync($"/api/v1/orders/{orderId:D}");
            var text = await detail.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            Assert.Contains("Zeynep Karamanoglu", text, StringComparison.Ordinal);
            Assert.Contains("zeynep.sec009@example.com", text, StringComparison.Ordinal);
            Assert.Contains("05559876543", text, StringComparison.Ordinal);
            // A working role finds the order by the buyer's name, in the list, the counters and the invoice workspace.
            using var byName = await operations.GetAsync("/api/v1/orders?limit=100&search=Karamanoglu");
            Assert.Contains($"{orderId:D}", await byName.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            using var byNameWorkspace = await operations.GetAsync("/api/v1/invoice-workspace/page?pageSize=100&tab=all&search=karamanoglu");
            Assert.Contains($"{orderId:D}", await byNameWorkspace.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            using var byNameSummary = await operations.GetAsync("/api/v1/orders/summary?search=Karamanoglu");
            Assert.True(JsonDocument.Parse(await byNameSummary.Content.ReadAsStringAsync()).RootElement.GetProperty("all").GetInt32() >= 1);
        }

        var (readOnly, _) = await SignInAsync(host, fixture, MembershipRole.ReadOnly);
        using (readOnly)
        {
            using var orders = await readOnly.GetAsync("/api/v1/orders?limit=100");
            using var detail = await readOnly.GetAsync($"/api/v1/orders/{orderId:D}");
            using var workspace = await readOnly.GetAsync("/api/v1/invoice-workspace/page?pageSize=100&tab=all");
            Assert.Equal(HttpStatusCode.OK, orders.StatusCode);
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            Assert.Equal(HttpStatusCode.OK, workspace.StatusCode);
            var ordersText = await orders.Content.ReadAsStringAsync();
            var detailText = await detail.Content.ReadAsStringAsync();
            var workspaceText = await workspace.Content.ReadAsStringAsync();
            Assert.Contains($"{orderId:D}", ordersText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"{orderId:D}", workspaceText, StringComparison.OrdinalIgnoreCase);
            foreach (var text in new[] { ordersText, detailText, workspaceText })
                foreach (var value in personal) Assert.DoesNotContain(value, text, StringComparison.Ordinal);
            var body = JsonDocument.Parse(detailText).RootElement;
            Assert.Equal("Z*** K***", body.GetProperty("customerName").GetString());
            Assert.Equal("z***@***", body.GetProperty("customerEmail").GetString());
            Assert.Equal("***43", body.GetProperty("customerPhone").GetString());
            Assert.Contains("Kadikoy", body.GetProperty("shipmentAddressJson").GetString(), StringComparison.Ordinal);

            // SEC-009 (review): READONLY finds no order by the buyer's name, phone or e-mail; by its order number it does.
            foreach (var term in new[] { "Karamanoglu", "zeynep.sec009", "05559876543" })
            {
                using var byName = await readOnly.GetAsync($"/api/v1/orders?limit=100&search={Uri.EscapeDataString(term)}");
                Assert.DoesNotContain($"{orderId:D}", await byName.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
                using var byNameWorkspace = await readOnly.GetAsync($"/api/v1/invoice-workspace/page?pageSize=100&tab=all&search={Uri.EscapeDataString(term)}");
                Assert.DoesNotContain($"{orderId:D}", await byNameWorkspace.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
                using var byNameSummary = await readOnly.GetAsync($"/api/v1/orders/summary?search={Uri.EscapeDataString(term)}");
                Assert.Equal(0, JsonDocument.Parse(await byNameSummary.Content.ReadAsStringAsync()).RootElement.GetProperty("all").GetInt32());
            }
            using var byNumber = await readOnly.GetAsync($"/api/v1/orders?limit=100&search=s09-{fixture.Run}");
            Assert.Contains($"{orderId:D}", await byNumber.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        // Only the answer was masked.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Contains("05559876543", await db.Orders.Where(x => x.Id == orderId).Select(x => x.CustomerSnapshotJson).SingleAsync(), StringComparison.Ordinal);
        }
    }

    // 8 Dec 2026: E-Faturam 105, the buyer rejected the commercial invoice. The only way on is the owner's manual document; it
    // was refused (INVOICE_ALREADY_EXISTS) because the rejected record stays a SALE record. Through the real endpoints: the
    // upload is taken, the rejected record steps aside (REPLACED, status and code kept, fiscal slot freed, audited), the
    // delivery sends the manual document's own link, and no panel draft opens for the order afterwards.
    [PostgreSqlFact]
    public async Task A_buyer_rejected_invoice_gives_way_to_a_manual_document_end_to_end()
    {
        using var host = Host();
        var (connectionId, orderId, packageId) = await SeedOrderAsync(host, "b105", externalWrites: true);
        var (invoiceId, providerId) = await SeedBuyerRejectedInvoiceAsync(host, orderId, "b105");
        var (admin, csrf) = await SignInAsync(host, fixture, MembershipRole.Owner);
        using (admin)
        {
            const string link = "https://invoices.example.com/b105-manual.pdf";
            using var form = new MultipartFormDataContent
            {
                { new StringContent(orderId.ToString("D")), "orderId" }, { new StringContent(link), "invoiceUrl" },
                { new StringContent("ABC2026000000105"), "invoiceNumber" }, { new StringContent(DateTimeOffset.UtcNow.AddHours(-1).ToString("O")), "issuedAt" }
            };
            using var upload = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoice-workspace/manual-documents") { Content = form };
            upload.Headers.Add("X-CSRF-TOKEN", csrf);
            upload.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var uploaded = await admin.SendAsync(upload);
            var uploadedText = await uploaded.Content.ReadAsStringAsync();
            Assert.True(uploaded.StatusCode == HttpStatusCode.OK, $"{(int)uploaded.StatusCode}: {uploadedText}");
            var documentId = JsonDocument.Parse(uploadedText).RootElement.GetProperty("id").GetGuid();

            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var rejected = await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId);
                Assert.Equal(("REPLACED", false, InvoiceStatus.Rejected, InvoiceProblemNoticePolicy.BuyerRejectedCode, $"replaced:{invoiceId:N}"),
                    (rejected.SequencePurpose, rejected.OrderFiscalGuarded, rejected.Status, rejected.LastErrorCode, rejected.IdempotencyKey));
                Assert.True(await db.AuditLogs.AnyAsync(x => x.TenantId == fixture.TenantId && x.Action == BuyerRejectedInvoices.SetAsideAuditAction && x.TargetId == invoiceId.ToString("D")));
                // The order holds no sale invoice record any more: the manual document is its invoice.
                Assert.False(await db.Invoices.AnyAsync(x => x.TenantId == fixture.TenantId && x.OrderId == orderId && x.SequencePurpose == "SALE"));
            }

            // The workspace row shows the manual document and offers no new invoice.
            using var workspace = await admin.GetAsync("/api/v1/invoice-workspace/page?pageSize=100&tab=all");
            var row = JsonDocument.Parse(await workspace.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("orderId").GetGuid() == orderId);
            Assert.Equal(documentId, row.GetProperty("manualInvoiceDocumentId").GetGuid());
            Assert.False(row.GetProperty("canCreateInvoice").GetBoolean());

            // The delivery: queued through the endpoint, it sends the manual document's own link.
            using var queue = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoice-workspace/manual-documents/{documentId:D}/delivery-jobs");
            queue.Headers.Add("X-CSRF-TOKEN", csrf);
            queue.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var queued = await admin.SendAsync(queue);
            Assert.True(queued.StatusCode == HttpStatusCode.Accepted, $"{(int)queued.StatusCode}: {await queued.Content.ReadAsStringAsync()}");
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == fixture.TenantId && x.ConnectionId == connectionId && x.JobType == InvoicingJobTypes.ManualOrderInvoiceDelivery);
                var marketplace = new RecordingMarketplace();
                var processor = InvoicingJobProcessorGraph.Create(db, null!, marketplace, null!, TimeProvider.System,
                    new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(),
                    new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
                await processor.ProcessAsync(fixture.TenantId, connectionId, job.JobType, job.PayloadJson, "b105", CancellationToken.None);
                var sent = Assert.Single(marketplace.Sent);
                Assert.Contains(link, sent.PayloadJson, StringComparison.Ordinal);
                // Nothing of the rejected invoice is sent.
                Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == fixture.TenantId && x.PayloadJson.Contains(invoiceId.ToString())));

                // No panel draft opens for the order afterwards.
                var billing = scope.ServiceProvider.GetRequiredService<MarketplaceHub.Application.IInvoicingBillingService>();
                var draft = await billing.CreateDraftAsync(fixture.TenantId, new CreateInvoiceCommand(orderId, packageId, providerId, null, true), $"b105-draft-{Guid.NewGuid():N}", CancellationToken.None);
                Assert.Equal("MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS", draft.Error?.Code);
            }
        }
    }

    // Owner's rule (review of 8 Dec 2026): setting a buyer-rejected invoice aside is an invoice review decision, the owner's and
    // the administrators' alone. OPERATIONS and ACCOUNTING get 403 on such an order and nothing changes (no document, the record
    // still SALE and refused); an ordinary manual document stays their work.
    [PostgreSqlFact]
    public async Task Only_the_owner_and_administrators_may_set_a_buyer_rejected_invoice_aside()
    {
        using var host = Host();
        var (_, orderId, _) = await SeedOrderAsync(host, "b105r", externalWrites: true);
        var (invoiceId, _) = await SeedBuyerRejectedInvoiceAsync(host, orderId, "b105r");
        var (_, ordinaryOrderId, _) = await SeedOrderAsync(host, "b105o", externalWrites: true);
        foreach (var role in new[] { MembershipRole.Operations, MembershipRole.Accounting })
        {
            var (client, csrf) = await SignInAsync(host, fixture, role);
            using (client)
            {
                var (status, text) = await UploadUrlAsync(client, csrf, orderId, $"https://invoices.example.com/b105r-{role}.pdf");
                Assert.True(status == HttpStatusCode.Forbidden, $"{role} {(int)status}: {text}");
                Assert.Contains(BuyerRejectedInvoices.ElevatedRequiredCode, text, StringComparison.Ordinal);
            }
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId);
            Assert.Equal(("SALE", InvoiceStatus.Rejected, true), (stored.SequencePurpose, stored.Status, stored.OrderFiscalGuarded));
            Assert.False(await db.ManualOrderInvoiceDocuments.AnyAsync(x => x.OrderId == orderId));
            Assert.False(await db.AuditLogs.AnyAsync(x => x.Action == BuyerRejectedInvoices.SetAsideAuditAction && x.TargetId == invoiceId.ToString("D")));
        }
        // An ordinary manual document: OPERATIONS still uploads it.
        var (operations, operationsCsrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        using (operations)
        {
            var (status, text) = await UploadUrlAsync(operations, operationsCsrf, ordinaryOrderId, "https://invoices.example.com/b105o.pdf");
            Assert.True(status == HttpStatusCode.OK, $"{(int)status}: {text}");
        }
        // The administrator sets it aside.
        var (admin, adminCsrf) = await SignInAsync(host, fixture, MembershipRole.Administrator);
        using (admin)
        {
            var (status, text) = await UploadUrlAsync(admin, adminCsrf, orderId, "https://invoices.example.com/b105r-admin.pdf");
            Assert.True(status == HttpStatusCode.OK, $"{(int)status}: {text}");
        }
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.Equal("REPLACED", (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId)).SequencePurpose);
    }

    private static async Task<(HttpStatusCode Status, string Text)> UploadUrlAsync(HttpClient client, string csrf, Guid orderId, string link)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent(orderId.ToString("D")), "orderId" }, { new StringContent(link), "invoiceUrl" },
            { new StringContent("ABC2026000000106"), "invoiceNumber" }, { new StringContent(DateTimeOffset.UtcNow.AddHours(-1).ToString("O")), "issuedAt" }
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoice-workspace/manual-documents") { Content = form };
        request.Headers.Add("X-CSRF-TOKEN", csrf);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    // A commercial invoice of the order that its buyer rejected (E-Faturam 105), with its provider, profile and policy.
    private async Task<(Guid InvoiceId, Guid ProviderId)> SeedBuyerRejectedInvoiceAsync(WebApplicationFactory<SessionAuthMiddleware> host, Guid orderId, string code)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow;
        var provider = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL_EFATURAM", Environment = "PRODUCTION", DisplayName = $"{code} efaturam", ExternalStoreId = $"{code}-ef-{fixture.Run}", Status = "ACTIVE", ApiVersion = "1.0.0", SettingsJson = "{}" };
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = code, ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = now, UpdatedAt = now };
        var invoice = new Invoice
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            OrderId = orderId,
            OrderFiscalGuarded = true,
            ProviderConnectionId = provider.Id,
            LegalEntityProfileId = profile.Id,
            InvoicePolicyId = policy.Id,
            InvoiceType = "TICARIFATURA",
            SequencePurpose = "SALE",
            Status = InvoiceStatus.Rejected,
            LastErrorCode = InvoiceProblemNoticePolicy.BuyerRejectedCode,
            Currency = "TRY",
            TaxExclusiveTotal = 100m,
            TaxTotal = 20m,
            PayableTotal = 120m,
            Note = "x",
            IdempotencyKey = $"{code}:{Guid.NewGuid():N}",
            ExternalReference = $"remote-{Guid.NewGuid():N}",
            InvoiceNumber = $"B10{DateTime.UtcNow:yyyy}{Random.Shared.NextInt64(1_000_000_000, 9_999_999_999)}",
            IssuedAt = now.AddDays(-2),
            CreatedAt = now.AddDays(-2),
            UpdatedAt = now.AddDays(-2)
        };
        db.PlatformConnections.Add(provider); db.LegalEntityProfiles.Add(profile); db.InvoicePolicies.Add(policy); db.Invoices.Add(invoice);
        await db.SaveChangesAsync();
        return (invoice.Id, provider.Id);
    }

    // Records what is sent; reads show no invoice yet.
    private sealed class RecordingMarketplace : MarketplaceHub.Application.IInvoiceMarketplacePort
    {
        public List<MarketplaceHub.Application.InvoiceDeliveryCommand> Sent { get; } = [];
        public Task<MarketplaceHub.Application.AdapterResult<MarketplaceHub.Application.InvoiceDeliveryResult>> DeliverAsync(MarketplaceHub.Application.AdapterContext context, MarketplaceHub.Application.InvoiceDeliveryCommand command, CancellationToken cancellationToken)
        {
            Sent.Add(command);
            return Task.FromResult(MarketplaceHub.Application.AdapterResult<MarketplaceHub.Application.InvoiceDeliveryResult>.Success(new(command.ExternalPackageId, "Accepted"), null));
        }
        public Task<MarketplaceHub.Application.AdapterResult<MarketplaceHub.Application.InvoiceDeliveryStatus>> QueryDeliveryAsync(MarketplaceHub.Application.AdapterContext context, MarketplaceHub.Application.ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(MarketplaceHub.Application.AdapterResult<MarketplaceHub.Application.InvoiceDeliveryStatus>.Success(new(reference.ExternalReference, "NotInvoiced", true)));
    }

    private static JsonElement OrderRow(string pageJson, Guid orderId)
    {
        using var page = JsonDocument.Parse(pageJson);
        return page.RootElement.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == orderId).Clone();
    }

    [PostgreSqlFact]
    public async Task Operations_may_not_change_a_write_switch_but_an_administrator_may()
    {
        using var host = Host();
        var (connectionId, _, _) = await SeedOrderAsync(host, "y03", externalWrites: true);
        var (operations, csrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        using (operations)
        {
            foreach (var type in new[] { "PRICE_WRITE", "STOCK_WRITE", "price_write", "SHIPMENT_WRITE" })
            {
                using var put = await operations.SendAsync(ApiTestHost.Json(HttpMethod.Put, $"/api/v1/connections/{connectionId:D}/sync-policies/{type}", csrf, new { intervalSeconds = 0, overlapSeconds = 0, jitterSeconds = 0, enabled = true }));
                Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
            }
            // A read flow stays operational work: what is refused below is only the pace, which is the installation's to give.
            using var orders = await operations.SendAsync(ApiTestHost.Json(HttpMethod.Put, $"/api/v1/connections/{connectionId:D}/sync-policies/ORDERS", csrf, new { intervalSeconds = 300, overlapSeconds = 0, jitterSeconds = 0, enabled = true }));
            Assert.Equal((HttpStatusCode.Forbidden, "SYNC_CADENCE_LOCKED"), (orders.StatusCode, (await orders.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()));
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var enabled = await db.ConnectionSyncPolicies.AsNoTracking().Where(x => x.ConnectionId == connectionId && x.Enabled).Select(x => x.ResourceType).ToListAsync();
            Assert.DoesNotContain("PRICE_WRITE", enabled);
            Assert.DoesNotContain("STOCK_WRITE", enabled);
            Assert.DoesNotContain("SHIPMENT_WRITE", enabled);
        }

        var (admin, adminCsrf) = await SignInAsync(host, fixture, MembershipRole.Administrator);
        using (admin)
        {
            using var put = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Put, $"/api/v1/connections/{connectionId:D}/sync-policies/STOCK_WRITE", adminCsrf, new { intervalSeconds = 0, overlapSeconds = 0, jitterSeconds = 0, enabled = false }));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        }
    }

    [PostgreSqlFact]
    public async Task The_same_key_on_the_same_route_in_another_case_or_with_a_trailing_slash_does_not_run_again()
    {
        using var host = Host();
        var (admin, csrf) = await SignInAsync(host, fixture, MembershipRole.Administrator);
        using (admin)
        {
            var key = Guid.NewGuid().ToString();
            var body = new { printer = $"zebra-y06-{fixture.Run}" };
            HttpRequestMessage Keyed(string path) { var r = ApiTestHost.Json(HttpMethod.Put, path, csrf, body); r.Headers.Add("Idempotency-Key", key); return r; }

            using var first = await admin.SendAsync(Keyed("/api/v1/settings/shipping-label"));
            using var exactReplay = await admin.SendAsync(Keyed("/api/v1/settings/shipping-label"));
            using var slash = await admin.SendAsync(Keyed("/api/v1/settings/shipping-label/"));
            using var doubled = await admin.SendAsync(Keyed("/api/v1//settings/shipping-label"));
            using var upper = await admin.SendAsync(Keyed("/api/v1/settings/Shipping-Label"));

            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.True(exactReplay.Headers.Contains("Idempotency-Replayed"));
            // The same request in another form: the first answer is replayed, the action does not run again.
            Assert.True(slash.Headers.Contains("Idempotency-Replayed"));
            Assert.Equal(first.Headers.ETag, slash.Headers.ETag);
            Assert.True(doubled.Headers.Contains("Idempotency-Replayed"));
            // Another case is refused as a reused key (a path value may be case-sensitive), never run again.
            Assert.Equal(HttpStatusCode.Conflict, upper.StatusCode);
            Assert.Contains("IDEMPOTENCY_KEY_REUSED", await upper.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var routes = await db.ApiIdempotencyRecords.AsNoTracking().Where(x => x.TenantId == fixture.TenantId && x.RouteTemplate.ToLower().Contains("shipping-label") && x.CreatedAt > DateTimeOffset.UtcNow.AddMinutes(-5)).Select(x => x.RouteTemplate).ToListAsync();
            Assert.Equal("/api/v1/settings/shipping-label", Assert.Single(routes));
        }
    }

    // Authorization matrix (6 Nov): the N11 return-shipment-company list is read from N11 live on every call, so like
    // the rejection reasons it is for the roles that work with orders, not READONLY.
    [PostgreSqlFact]
    public async Task ReadOnly_cannot_spend_marketplace_quota_on_return_shipment_companies()
    {
        using var host = Host();
        var path = $"/api/v1/returns/{Guid.NewGuid():D}/return-shipment-companies";
        var (readOnly, _) = await SignInAsync(host, fixture, MembershipRole.ReadOnly);
        using (readOnly)
        {
            using var refused = await readOnly.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
        }
        var (operations, _) = await SignInAsync(host, fixture, MembershipRole.Operations);
        using (operations)
        {
            // Past the gate: the unknown return is the endpoint's own answer.
            using var unknown = await operations.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
    }

    // No invoice goes out without the owner's approval (6 Nov): issuing, cancelling, and sending or removing the
    // invoice link at the marketplace are for the owner and administrators; operations and accounting keep drafts,
    // previews, uploads and reads.
    public static TheoryData<string, string> InvoiceOutboundRoutes() => new()
    {
        { "POST", $"/api/v1/invoices/{Guid.NewGuid():D}/submit-jobs" },
        { "POST", $"/api/v1/invoices/{Guid.NewGuid():D}/cancellation-jobs" },
        { "POST", $"/api/v1/invoices/{Guid.NewGuid():D}/marketplace-delivery-jobs" },
        { "POST", $"/api/v1/invoices/{Guid.NewGuid():D}/delivery-retry-jobs" },
        { "POST", $"/api/v1/invoices/{Guid.NewGuid():D}/marketplace-link-revocations/{Guid.NewGuid():D}" },
        { "POST", "/api/v1/invoice-workspace/confirm" },
        { "POST", $"/api/v1/invoice-workspace/manual-documents/{Guid.NewGuid():D}/delivery-jobs" }
    };

    // Owner, 18 Nov 2026: the "Değişim Onaylandı" mark takes a return out of the invoice's returns, so only the owner and
    // administrators set or remove it. So is the exchange package's "Kargoya Verildi" mark (owner, 23 Nov 2026).
    [PostgreSqlTheory]
    [InlineData("exchange-approved")]
    [InlineData("replacement-shipped")]
    public async Task Only_the_owner_and_administrators_mark_an_exchange_approved(string mark)
    {
        using var host = Host();
        var path = $"/api/v1/returns/{Guid.NewGuid():D}/{mark}";
        foreach (var role in new[] { MembershipRole.Operations, MembershipRole.Accounting })
        {
            var (client, csrf) = await SignInAsync(host, fixture, role);
            using (client)
            {
                using var refused = await client.SendAsync(Outbound("POST", path, csrf, new { marked = true }));
                Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{role}: {(int)refused.StatusCode}");
                Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
            }
        }
        var (owner, ownerCsrf) = await SignInAsync(host, fixture, MembershipRole.Owner);
        using (owner)
        {
            // Past the role check: an unknown return is not found.
            using var missing = await owner.SendAsync(Outbound("POST", path, ownerCsrf, new { marked = true }));
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
    }

    // Scan 23 Nov 2026: the "Doldur" preview reads the whole catalogue on every call, so it has the gate of Doldur itself
    // (POST channel-offers/panel-price-fill): the owner and administrators only.
    [PostgreSqlFact]
    public async Task Only_the_owner_and_administrators_read_the_panel_price_fill_preview()
    {
        using var host = Host();
        const string path = "/api/v1/channel-offers/panel-price-fill-preview";
        foreach (var role in new[] { MembershipRole.Operations, MembershipRole.Accounting, MembershipRole.ReadOnly })
        {
            var (client, _) = await SignInAsync(host, fixture, role);
            using (client)
            {
                using var refused = await client.GetAsync(path);
                Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{role}: {(int)refused.StatusCode}");
                Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
            }
        }
        var (owner, _) = await SignInAsync(host, fixture, MembershipRole.Owner);
        using (owner)
        {
            using var allowed = await owner.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
    }

    private static HttpRequestMessage Outbound(string method, string path, string csrf, object? body = null)
    {
        var request = ApiTestHost.Json(new HttpMethod(method), path, csrf, body ?? new { confirmed = true });
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.TryAddWithoutValidation("If-Match", "\"v1\"");
        return request;
    }

    [PostgreSqlTheory]
    [MemberData(nameof(InvoiceOutboundRoutes))]
    public async Task Only_the_owner_and_administrators_issue_cancel_or_send_invoices(string method, string path)
    {
        using var host = Host();
        foreach (var role in new[] { MembershipRole.Operations, MembershipRole.Accounting })
        {
            var (client, csrf) = await SignInAsync(host, fixture, role);
            using (client)
            {
                using var refused = await client.SendAsync(Outbound(method, path, csrf));
                Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{role} {method} {path}: {(int)refused.StatusCode}");
                Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
            }
        }
        var (admin, adminCsrf) = await SignInAsync(host, fixture, MembershipRole.Administrator);
        using (admin)
        {
            // Past the gate: the unknown invoice (or the unmatched preview) is the endpoint's own answer.
            using var passed = await admin.SendAsync(Outbound(method, path, adminCsrf));
            Assert.True(passed.StatusCode != HttpStatusCode.Forbidden, $"Administrator {method} {path}: {(int)passed.StatusCode} {await passed.Content.ReadAsStringAsync()}");
        }
    }

    [PostgreSqlFact]
    public async Task Invoice_drafting_and_reads_stay_open_to_operations_and_accounting()
    {
        using var host = Host();
        foreach (var role in new[] { MembershipRole.Operations, MembershipRole.Accounting })
        {
            var (client, csrf) = await SignInAsync(host, fixture, role);
            using (client)
            {
                using var validate = await client.SendAsync(Outbound("POST", $"/api/v1/invoices/{Guid.NewGuid():D}/validate", csrf));
                using var reconcile = await client.SendAsync(Outbound("POST", $"/api/v1/invoices/{Guid.NewGuid():D}/reconcile-jobs", csrf));
                using var preview = await client.SendAsync(Outbound("POST", "/api/v1/invoice-workspace/preview", csrf, new { orderIds = Array.Empty<Guid>() }));
                using var list = await client.GetAsync("/api/v1/invoices");
                Assert.All(new[] { validate, reconcile, preview, list }, response => Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode));
            }
        }
    }

    // INVOICED (the package's invoice number sent to the marketplace) is elevated like the invoice routes; the other
    // package actions stay operational work.
    [PostgreSqlFact]
    public async Task Only_the_owner_and_administrators_send_the_invoiced_package_status()
    {
        using var host = Host();
        var path = $"/api/v1/shipments/{Guid.NewGuid():D}/actions";
        var (operations, csrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        using (operations)
        {
            using var invoiced = await operations.SendAsync(Outbound("POST", path, csrf, new { action = " invoiced ", payloadJson = "{}" }));
            Assert.Equal(HttpStatusCode.Forbidden, invoiced.StatusCode);
            Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(invoiced)).GetProperty("code").GetString());
            using var picking = await operations.SendAsync(Outbound("POST", path, csrf, new { action = "PICKING", payloadJson = "{}" }));
            Assert.Equal(HttpStatusCode.NotFound, picking.StatusCode);
        }
        var (admin, adminCsrf) = await SignInAsync(host, fixture, MembershipRole.Administrator);
        using (admin)
        {
            using var invoiced = await admin.SendAsync(Outbound("POST", path, adminCsrf, new { action = "INVOICED", payloadJson = "{}" }));
            Assert.Equal(HttpStatusCode.NotFound, invoiced.StatusCode);
        }
    }

    // The panel's copy of a hand-uploaded invoice PDF is personal data and stays out of browser and proxy caches,
    // like the system invoice documents and the public link.
    [PostgreSqlFact]
    public async Task A_manual_invoice_document_opened_in_the_panel_is_not_cached()
    {
        using var host = Host();
        var (_, orderId, _) = await SeedOrderAsync(host, "y07", externalWrites: false);
        var (admin, csrf) = await SignInAsync(host, fixture, MembershipRole.Administrator);
        using (admin)
        {
            var uploaded = await UploadPdfAsync(admin, csrf, orderId, Encoding.ASCII.GetBytes("%PDF-1.4\n% CACHE\n%%EOF\n"));
            using var content = await admin.GetAsync($"/api/v1/invoice-workspace/manual-documents/{uploaded.GetProperty("id").GetGuid():D}/content");
            Assert.Equal(HttpStatusCode.OK, content.StatusCode);
            Assert.True(content.Headers.CacheControl is { NoStore: true, Private: true }, $"Cache-Control: {content.Headers.CacheControl}");
        }
    }
}
