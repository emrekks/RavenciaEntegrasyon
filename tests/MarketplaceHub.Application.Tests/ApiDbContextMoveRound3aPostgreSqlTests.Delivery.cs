using System.Net;
using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed partial class ApiDbContextMoveRound3aPostgreSqlTests
{
    private async Task<ManualOrderInvoiceDocument> SeedDocumentAsync(World world, string status = "ACTIVE", string? number = "ABC2026000000001", DateTimeOffset? issuedAt = null, Guid? connectionId = null)
    {
        var document = new ManualOrderInvoiceDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.TenantId,
            OrderId = world.Order.Id,
            ConnectionId = connectionId ?? world.Market.Id,
            InvoiceNumber = number,
            IssuedAt = issuedAt ?? IssuedAt,
            IdempotencyKey = $"r3a:{Guid.NewGuid():N}",
            DocumentType = "URL",
            DocumentUrl = "https://invoices.example.com/r3a-delivery.pdf",
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await WithDbAsync(async db => { db.ManualOrderInvoiceDocuments.Add(document); await db.SaveChangesAsync(); });
        return document;
    }

    private static string DeliveryPath(Guid documentId) => $"{CreatePath}/{documentId:D}/delivery-jobs";

    // ---- Faturalar › Platforma İlet (the delivery of a manual document)

    [PostgreSqlFact]
    public async Task ManualDocumentDelivery_RefusesInTheSameOrderAndQueuesOneJobPerPackage()
    {
        using var host = Host();
        var world = await SeedWorldAsync("dv1");
        var other = await SeedWorldAsync("dv2", tenantId: await OtherTenantIdAsync());
        var replaced = await SeedWorldAsync("dv3");
        var cancelledPackage = await SeedWorldAsync("dv4");
        var noDate = await SeedWorldAsync("dv5");
        var n11 = await SeedWorldAsync("dv6", "N11");
        var shopify = await SeedWorldAsync("dv7", "SHOPIFY");
        var mismatch = await SeedWorldAsync("dv8");
        await WithDbAsync(db => db.ShipmentPackages.Where(x => x.Id == cancelledPackage.Package.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, ShipmentPackageStatus.Cancelled)));
        var foreignDocument = await SeedDocumentAsync(other);
        var replacedDocument = await SeedDocumentAsync(replaced, status: "REPLACED");
        var noPackageDocument = await SeedDocumentAsync(cancelledPackage);
        var noDateDocument = await SeedDocumentAsync(noDate);
        await WithDbAsync(db => db.ManualOrderInvoiceDocuments.Where(x => x.Id == noDateDocument.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IssuedAt, (DateTimeOffset?)null)));
        var n11Document = await SeedDocumentAsync(n11, number: null);
        var shopifyDocument = await SeedDocumentAsync(shopify, number: " ");
        var strayConnection = Connection(fixture.TenantId, "TRENDYOL");
        await WithDbAsync(async db => { db.PlatformConnections.Add(strayConnection); await db.SaveChangesAsync(); });
        var mismatchDocument = await SeedDocumentAsync(mismatch, connectionId: strayConnection.Id);
        var document = await SeedDocumentAsync(world);
        var (owner, csrf) = await SignInAsync(host, fixture, MembershipRole.Owner);
        var (operations, operationsCsrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        using (owner)
        using (operations)
        {
            var denied = await CallAsync(operations, operationsCsrf, HttpMethod.Post, DeliveryPath(document.Id));
            Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), (denied.Status, denied.Code));
            Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id), withKey: false)).Status);
            var foreign = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(foreignDocument.Id));
            Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), (foreign.Status, foreign.Code));
            Assert.Equal("Manuel fatura belgesi bulunamadı.", foreign.Json.GetProperty("title").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(Guid.NewGuid()))).Status);
            Assert.Equal((HttpStatusCode.Conflict, "MANUAL_INVOICE_DOCUMENT_NOT_CURRENT"), await Refusal(owner, csrf, replacedDocument));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_PACKAGE_REQUIRED"), await Refusal(owner, csrf, noPackageDocument));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_DATE_REQUIRED"), await Refusal(owner, csrf, noDateDocument));
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_NUMBER_REQUIRED"), await Refusal(owner, csrf, n11Document));
            Assert.Equal("N11 siparişine iletim için fatura numarası gereklidir.", (await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(n11Document.Id))).Json.GetProperty("title").GetString());
            Assert.Equal("Shopify siparişine iletim için fatura numarası gereklidir.", (await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(shopifyDocument.Id))).Json.GetProperty("title").GetString());
            Assert.Equal((HttpStatusCode.Conflict, "INVOICE_PACKAGE_CONNECTION_MISMATCH"), await Refusal(owner, csrf, mismatchDocument));
            Assert.Empty(await WithDbAsync(db => db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == fixture.TenantId && x.JobType == InvoicingJobTypes.ManualOrderInvoiceDelivery).ToListAsync()));
            Assert.Empty(await WithDbAsync(db => db.ManualOrderInvoiceDeliveryStates.AsNoTracking().Where(x => x.TenantId == fixture.TenantId).ToListAsync()));

            var key = $"r3a-delivery-{Guid.NewGuid():N}";
            var queued = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id), key: key);
            Assert.Equal(HttpStatusCode.Accepted, queued.Status);
            var job = await WithDbAsync(db => db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == fixture.TenantId && x.JobType == InvoicingJobTypes.ManualOrderInvoiceDelivery));
            Assert.Equal($"/api/v1/jobs/{job.Id:D}", queued.Headers.Location?.ToString());
            Assert.Equal("{\"documentId\":\"<id>\",\"jobIds\":[\"<id>\"],\"queuedPackageCount\":1,\"inspectionOnlyPackageCount\":0}", queued.Body);
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            var packageKey = $"manual-invoice-delivery:{document.Id:N}:{world.Package.Id:N}";
            Assert.Equal(($"{InvoicingJobTypes.ManualOrderInvoiceDelivery}:{document.Id:N}:{world.Package.Id:N}:{digest}", packageKey, JobStatus.Pending, 4, world.Market.Id),
                (job.JobDedupKey, job.EffectIdempotencyKey, job.Status, job.MaxAttempts, job.ConnectionId));
            Assert.Equal(JobPriorityPolicy.ForUser(InvoicingJobTypes.ManualOrderInvoiceDelivery), job.Priority);
            Assert.Equal($"{{\"manualOrderInvoiceDocumentId\":\"{document.Id}\",\"packageId\":\"{world.Package.Id}\",\"inspectionOnly\":false}}", job.PayloadJson);
            var state = await WithDbAsync(db => db.ManualOrderInvoiceDeliveryStates.AsNoTracking().SingleAsync(x => x.DocumentId == document.Id));
            var stored = await WithDbAsync(db => db.ManualOrderInvoiceDocuments.AsNoTracking().SingleAsync(x => x.Id == document.Id));
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{stored.DocumentUrl}\n{stored.InvoiceNumber}\n{stored.IssuedAt:O}")));
            Assert.Equal(("QUEUED", packageKey, hash, world.Market.Id, world.Package.Id, 1L), (state.Status, state.IdempotencyKey, state.RequestHash, state.ConnectionId, state.PackageId, state.Version));
            var line = Assert.Single(await AuditAsync(fixture.TenantId, "MANUAL_ORDER_INVOICE_DELIVERY_QUEUED", world.Order.Id));
            Assert.Equal(("Order", world.Order.Id.ToString("D"), "1 paket"), (line.TargetType, line.TargetId, line.Reason));

            // The same key reaches its own waiting job; another key reaches the job the state already waits on.
            var sameKey = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id), key: key);
            Assert.Equal(HttpStatusCode.Accepted, sameKey.Status);
            var newKey = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id));
            Assert.Equal(HttpStatusCode.Accepted, newKey.Status);
            Assert.Equal(job.Id, newKey.Json.GetProperty("jobIds")[0].GetGuid());
            Assert.Equal(1, await WithDbAsync(db => db.IntegrationJobs.CountAsync(x => x.TenantId == fixture.TenantId && x.JobType == InvoicingJobTypes.ManualOrderInvoiceDelivery)));

            // The job ended without the state being settled: a queued state is not queued a second time.
            await WithDbAsync(db => db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, JobStatus.Dead)));
            var running = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id));
            Assert.Equal((HttpStatusCode.Conflict, "MANUAL_INVOICE_DELIVERY_ALREADY_RUNNING"), (running.Status, running.Code));
            // L17-3: a cancelled job sent nothing and never will: the document can be sent again.
            await WithDbAsync(db => db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, JobStatus.Cancelled)));
            var afterCancel = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id));
            Assert.Equal(HttpStatusCode.Accepted, afterCancel.Status);
            var second = afterCancel.Json.GetProperty("jobIds")[0].GetGuid();
            Assert.NotEqual(job.Id, second);
            Assert.Equal(("QUEUED", 2L), await WithDbAsync(async db => { var x = await db.ManualOrderInvoiceDeliveryStates.AsNoTracking().SingleAsync(x => x.DocumentId == document.Id); return (x.Status, x.Version); }));
            // Scan 1 Jan 2027: a job a closed store or switch stopped sent nothing either, nor is one the retention removed still running;
            // any other block may have sent, so it still holds the document.
            async Task<Guid> SendAgainAfter(Guid jobId, string blockCode)
            {
                await WithDbAsync(db => db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, JobStatus.Blocked).SetProperty(x => x.LastErrorCode, "INVOICE_RESULT_UNKNOWN")));
                Assert.Equal((HttpStatusCode.Conflict, "MANUAL_INVOICE_DELIVERY_ALREADY_RUNNING"), await Refusal(owner, csrf, document));
                await WithDbAsync(db => db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(u => u.SetProperty(x => x.LastErrorCode, blockCode)));
                var sent = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id));
                Assert.Equal(HttpStatusCode.Accepted, sent.Status);
                return sent.Json.GetProperty("jobIds")[0].GetGuid();
            }
            var third = await SendAgainAfter(second, OpenJobFailures.SettingBlockCodes[0]);
            // The stopped job's place is taken: "Tekrar Gönder" on it would send the document a second time.
            Assert.Equal(JobStatus.Cancelled, await WithDbAsync(db => db.IntegrationJobs.Where(x => x.Id == second).Select(x => x.Status).SingleAsync()));
            await WithDbAsync(db => db.IntegrationJobs.Where(x => x.Id == job.Id || x.Id == second || x.Id == third).ExecuteUpdateAsync(u => u.SetProperty(x => x.EffectIdempotencyKey, x => "removed:" + x.Id)));
            var afterRetention = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id));
            Assert.Equal(HttpStatusCode.Accepted, afterRetention.Status);
            var fourth = afterRetention.Json.GetProperty("jobIds")[0].GetGuid();
            await WithDbAsync(db => db.IntegrationJobs.Where(x => x.Id == second || x.Id == third || x.Id == fourth).ExecuteDeleteAsync());
            await WithDbAsync(db => db.ManualOrderInvoiceDeliveryStates.Where(x => x.DocumentId == document.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Version, 1L)));
            // Failed for good: the retry gets a new job and the state goes back to queued with its version raised.
            await WithDbAsync(db => db.ManualOrderInvoiceDeliveryStates.Where(x => x.DocumentId == document.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "FAILED").SetProperty(x => x.ErrorCode, "X")));
            var retried = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id));
            Assert.Equal(HttpStatusCode.Accepted, retried.Status);
            state = await WithDbAsync(db => db.ManualOrderInvoiceDeliveryStates.AsNoTracking().SingleAsync(x => x.DocumentId == document.Id));
            Assert.Equal(("QUEUED", (string?)null, 2L), (state.Status, state.ErrorCode, state.Version));
            Assert.Equal(2, await WithDbAsync(db => db.IntegrationJobs.CountAsync(x => x.TenantId == fixture.TenantId && x.JobType == InvoicingJobTypes.ManualOrderInvoiceDelivery)));
            // The earlier job, put back under the document's key as a failed one: "Tekrar Gönder" on it would send beside the newer job.
            await WithDbAsync(db => db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, JobStatus.Dead).SetProperty(x => x.EffectIdempotencyKey, packageKey)));
            var old = await CallAsync(owner, csrf, HttpMethod.Post, $"/api/v1/jobs/{job.Id:D}/retry");
            Assert.Equal((HttpStatusCode.Conflict, "JOB_NOT_RETRYABLE"), (old.Status, old.Code));

            // A state confirmed for every package: nothing is queued and the answer says so.
            await WithDbAsync(async db =>
            {
                await db.IntegrationJobs.Where(x => x.TenantId == fixture.TenantId && x.JobType == InvoicingJobTypes.ManualOrderInvoiceDelivery).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, JobStatus.Dead));
                await db.ManualOrderInvoiceDeliveryStates.Where(x => x.DocumentId == document.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "CONFIRMED"));
            });
            var confirmed = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id));
            Assert.Equal(HttpStatusCode.OK, confirmed.Status);
            Assert.Null(confirmed.Headers.Location);
            Assert.Equal("{\"documentId\":\"<id>\",\"jobIds\":[],\"message\":\"Belge seçili paketlerin tamamında zaten doğrulanmış.\"}", confirmed.Body);

            // An uncertain earlier delivery of another version of the document is not repeated blindly.
            await WithDbAsync(db => db.ManualOrderInvoiceDeliveryStates.Where(x => x.DocumentId == document.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "UNKNOWN").SetProperty(x => x.RequestHash, "OLD")));
            var changed = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id));
            Assert.Equal((HttpStatusCode.Conflict, "MANUAL_INVOICE_DELIVERY_DOCUMENT_CHANGED"), (changed.Status, changed.Code));
            // With the document's own hash it is read back only (inspection), never sent again.
            await WithDbAsync(db => db.ManualOrderInvoiceDeliveryStates.Where(x => x.DocumentId == document.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.RequestHash, hash)));
            var inspected = await CallAsync(owner, csrf, HttpMethod.Post, DeliveryPath(document.Id));
            Assert.Equal(HttpStatusCode.Accepted, inspected.Status);
            Assert.Equal("{\"documentId\":\"<id>\",\"jobIds\":[\"<id>\"],\"queuedPackageCount\":1,\"inspectionOnlyPackageCount\":1}", inspected.Body);
            state = await WithDbAsync(db => db.ManualOrderInvoiceDeliveryStates.AsNoTracking().SingleAsync(x => x.DocumentId == document.Id));
            Assert.Equal(("UNKNOWN", 3L), (state.Status, state.Version));
            Assert.Contains("\"inspectionOnly\":true", (await WithDbAsync(db => db.IntegrationJobs.AsNoTracking().OrderByDescending(x => x.CreatedAt).FirstAsync(x => x.TenantId == fixture.TenantId))).PayloadJson, StringComparison.Ordinal);
        }
    }

    private static async Task<(HttpStatusCode, string)> Refusal(HttpClient client, string csrf, ManualOrderInvoiceDocument document)
    {
        var reply = await CallAsync(client, csrf, HttpMethod.Post, DeliveryPath(document.Id));
        return (reply.Status, reply.Code);
    }

    // ---- The enqueue routes that look the invoice's provider connection up first

    [PostgreSqlFact]
    public async Task ProtectedInvoiceEnqueues_FindTheInvoiceByTenantAndAskForVersionAndConfirmationInOrder()
    {
        using var host = Host();
        var production = await SeedWorldAsync("en1", invoiceStatus: InvoiceStatus.Ready);
        var stage = await SeedWorldAsync("en2", providerEnvironment: "STAGE", invoiceStatus: InvoiceStatus.Ready);
        var other = await SeedWorldAsync("en3", tenantId: await OtherTenantIdAsync(), invoiceStatus: InvoiceStatus.Ready);
        var (owner, csrf) = await SignInAsync(host, fixture, MembershipRole.Owner);
        using (owner)
        {
            string[] routes = ["submit-jobs", "marketplace-delivery-jobs", "delivery-retry-jobs", "cancellation-jobs"];
            foreach (var route in routes)
            {
                var foreign = await CallAsync(owner, csrf, HttpMethod.Post, $"/api/v1/invoices/{other.Invoice!.Id:D}/{route}", new { confirmed = true }, ifMatch: 1);
                Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), (foreign.Status, foreign.Code));
                Assert.Equal("Fatura kaydı bulunamadı.", foreign.Json.GetProperty("title").GetString());
                var unknown = await CallAsync(owner, csrf, HttpMethod.Post, $"/api/v1/invoices/{Guid.NewGuid():D}/{route}", new { confirmed = true }, ifMatch: 1);
                Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), (unknown.Status, unknown.Code));
                Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(owner, csrf, HttpMethod.Post, $"/api/v1/invoices/{production.Invoice!.Id:D}/{route}", new { confirmed = true }, ifMatch: 1, withKey: false)).Status);
            }
            var submitPath = $"/api/v1/invoices/{production.Invoice!.Id:D}/submit-jobs";
            var cancelPath = $"/api/v1/invoices/{production.Invoice.Id:D}/cancellation-jobs";
            // The version is asked for (428) only once the invoice is found; the cancellation asks for the confirmation first.
            var blind = await CallAsync(owner, csrf, HttpMethod.Post, submitPath, new { confirmed = false });
            Assert.Equal(((HttpStatusCode)428, "PRECONDITION_REQUIRED"), (blind.Status, blind.Code));
            var unconfirmed = await CallAsync(owner, csrf, HttpMethod.Post, cancelPath, new { confirmed = false }, ifMatch: 1);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "EXPLICIT_CONFIRMATION_REQUIRED"), (unconfirmed.Status, unconfirmed.Code));
            var unconfirmedBlind = await CallAsync(owner, csrf, HttpMethod.Post, cancelPath, new { confirmed = false });
            Assert.Equal("EXPLICIT_CONFIRMATION_REQUIRED", unconfirmedBlind.Code);
            var confirmedBlind = await CallAsync(owner, csrf, HttpMethod.Post, cancelPath, new { confirmed = true });
            Assert.Equal(((HttpStatusCode)428, "PRECONDITION_REQUIRED"), (confirmedBlind.Status, confirmedBlind.Code));
            // A stage provider takes no confirmation.
            var stageBlind = await CallAsync(owner, csrf, HttpMethod.Post, $"/api/v1/invoices/{stage.Invoice!.Id:D}/cancellation-jobs", new { confirmed = false });
            Assert.Equal(((HttpStatusCode)428, "PRECONDITION_REQUIRED"), (stageBlind.Status, stageBlind.Code));

            // Found and past the checks, the service decides; its answer is passed on whole.
            var observed = new List<string>();
            foreach (var route in new[] { "marketplace-delivery-jobs", "delivery-retry-jobs", "cancellation-jobs" })
            {
                var answered = await CallAsync(owner, csrf, HttpMethod.Post, $"/api/v1/invoices/{production.Invoice.Id:D}/{route}", new { confirmed = true }, ifMatch: 1);
                observed.Add($"{route}={(int)answered.Status} {(answered.Status == HttpStatusCode.Accepted ? "" : answered.Code)}");
            }
            // (submit-jobs is left out: its service reads a connection through an order join no known-path entry names yet.)
            Assert.Equal(["marketplace-delivery-jobs=409 INVOICE_STATE_INVALID", "delivery-retry-jobs=409 INVOICE_DELIVERY_RETRY_NOT_APPLICABLE", "cancellation-jobs=409 INVOICE_STATE_INVALID"], observed);
        }
    }
}
