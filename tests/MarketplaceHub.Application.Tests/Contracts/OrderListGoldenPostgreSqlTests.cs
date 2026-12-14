using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The order list (OrderQueryService.OrdersAsync) pinned as a golden before the method is broken into stages (method split
// plan, 14 Dec 2026): every page of every sort walked by its cursor, an offset page, the cursor refusals, and for each
// call the SQL statements it sends in order (their text with positional parameters, as OrderFilterSqlGoldenTests does)
// plus the rows it answers (every field of the view; ids as <id:n> in order of first appearance). The seed covers the
// row rules the method assembles: split and cancelled packages, a Shopify remainder package, invoices of an active and a
// passive provider with confirmed deliveries, shipped history, an exchange resend, a hand-added resend, an unverified
// Hepsiburada order without a package, an N11 order and an order of a passive store. A fixed clock keeps it readable.
[Collection("postgres-integration")]
public sealed partial class OrderListGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task EveryPageOfEverySort_MatchesTheGolden()
    {
        var tenantId = await SeedAsync();
        var statements = new List<string>();
        var calls = new List<object>();
        try
        {
            var recorder = new SqlRecorder();
            // One codec for the whole walk: a cursor is read with the key that wrote it.
            var cursors = new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System);
            async Task<PageResult<OrderListView>?> Call(string name, int limit, int page, string? after, OrderListQuery query)
            {
                await using var db = fixture.CreateContextWith(recorder);
                var service = new MarketplaceSalesService(db, cursors, new ConfigurationBuilder().Build(),
                    null!, null!, null!, null!, new FixedClock(Now));
                recorder.Commands.Clear();
                PageResult<OrderListView>? result = null;
                string? refusal = null;
                try { result = await service.OrdersAsync(tenantId, limit, page, after, query, CancellationToken.None); }
                catch (ArgumentException exception) { refusal = $"{exception.GetType().Name}: {exception.Message}"; }
                var sql = new List<int>();
                foreach (var command in recorder.Commands)
                {
                    var index = statements.IndexOf(command);
                    if (index < 0) { statements.Add(command); index = statements.Count - 1; }
                    sql.Add(index);
                }
                calls.Add(new
                {
                    Name = name,
                    Limit = limit,
                    Page = page,
                    Refusal = refusal,
                    Sql = sql,
                    result?.TotalCount,
                    result?.HasMore,
                    HasNext = result?.NextCursor is not null,
                    result?.SupportedFilters,
                    result?.Items
                });
                return result;
            }

            foreach (var sort in new string?[] { null, "DATE_ASC", "DUE_ASC", "DUE_DESC", "SHIP_ASC", "SHIP_DESC" })
            {
                string? after = null;
                var pageNumber = 0;
                do
                {
                    pageNumber++;
                    var result = await Call($"{sort ?? "default"} page {pageNumber}", 3, 1, after, new OrderListQuery(Sort: sort));
                    after = result?.NextCursor;
                } while (after is not null && pageNumber < 6);
            }
            await Call("offset page 2", 3, 2, null, new OrderListQuery());
            await Call("offset page 9", 3, 9, null, new OrderListQuery());
            await Call("tab NEW", 10, 1, null, new OrderListQuery(Status: "NEW"));
            await Call("search", 10, 1, null, new OrderListQuery(Search: "ayşe"));
            var dateCursor = (await Call("cursor source", 2, 1, null, new OrderListQuery()))?.NextCursor;
            await Call("cursor of another sort", 2, 1, dateCursor, new OrderListQuery(Sort: "DUE_ASC"));
            await Call("cursor garbage", 2, 1, "not-a-cursor", new OrderListQuery());
            await Call("cursor with page", 2, 4, dateCursor, new OrderListQuery());

            var golden = Normalize(new { Calls = calls, Statements = statements.Select(text => text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')).ToList() }, tenantId);
            ContractFixture.MatchesGolden("Orders/order-list.golden.json", golden);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // Ids become <id:n> in order of first appearance (the tenant <tenant>), so the golden reads the same on every run.
    // The one thing normalised besides ids: a row's lines are put in stock-code order. The list reads an order's lines without
    // an ORDER BY (LoadOrderListRelatedAsync), so PostgreSQL returns them in its storage order, which differed between the
    // local cluster and CI's; the set of lines and every field of each line stay pinned.
    private static JsonNode Normalize(object value, Guid tenantId)
    {
        var tree = JsonSerializer.SerializeToNode(value, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })!;
        foreach (var call in tree["Calls"]!.AsArray())
            foreach (var item in call!["Items"]?.AsArray() ?? [])
                if (item!["Lines"] is JsonArray lines)
                {
                    var ordered = lines.Select(line => line!.DeepClone()).OrderBy(line => (string?)line["Sku"], StringComparer.Ordinal).ToList();
                    lines.Clear();
                    foreach (var line in ordered) lines.Add(line);
                }
        var json = tree.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [tenantId.ToString("D")] = "<tenant>" };
        json = GuidPattern().Replace(json, match =>
        {
            if (!names.TryGetValue(match.Value, out var name)) names[match.Value] = name = $"<id:{names.Count}>";
            return name;
        });
        return JsonNode.Parse(json)!;
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();

    [GeneratedRegex("@[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex ParameterPattern();

    // The statement text with each parameter as @p<n> in order of first appearance (EF names them after the C# variable).
    private static string PositionalParameters(string sql)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        return ParameterPattern().Replace(sql, match =>
        {
            if (!names.TryGetValue(match.Value, out var token)) names[match.Value] = token = $"@p{names.Count}";
            return token;
        });
    }

    private sealed class SqlRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(PositionalParameters(command.CommandText));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(PositionalParameters(command.CommandText));
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private async Task<Guid> SeedAsync()
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"olg-{Guid.NewGuid():N}"[..20], DisplayName = "olg", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        PlatformConnection Connection(string platform, string name, string status = "ACTIVE") => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = name,
            ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12],
            Status = status,
            ApiVersion = "V1",
            SettingsJson = "{}"
        };
        var trendyol = Connection("TRENDYOL", "Trendyol Mağaza");
        var hepsiburada = Connection("HEPSIBURADA", "HB Mağaza");
        var n11 = Connection("N11", "N11 Mağaza", "VERIFIED");
        var shopify = Connection("SHOPIFY", "Shopify Mağaza");
        var passive = Connection("TRENDYOL", "Kapalı Mağaza", "DISABLED");
        var provider = Connection("TRENDYOL_EFATURAM", "E-Faturam");
        var passiveProvider = Connection("TRENDYOL_EFATURAM", "Eski E-Faturam", "DISABLED");
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "olg-profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = Now, UpdatedAt = Now };

        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(trendyol, hepsiburada, n11, shopify, passive, provider, passiveProvider);
        db.LegalEntityProfiles.Add(profile);
        db.InvoicePolicies.Add(policy);

        Order AddOrder(PlatformConnection connection, string number, string derived, double hoursAgo, DateTimeOffset? dueAt = null, string customer = "{}",
            string? storeFront = null, DateTimeOffset? labelPrintedAt = null)
        {
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                ExternalOrderId = number,
                OrderNumber = number,
                Currency = "TRY",
                GrossAmount = 120m,
                DiscountAmount = 20m,
                NetAmount = 100m,
                OrderedAt = Now.AddHours(-hoursAgo),
                LastRemoteModifiedAt = Now.AddHours(-hoursAgo),
                ShipmentDueAt = dueAt,
                CustomerSnapshotJson = customer,
                ShipmentAddressSnapshotJson = "{\"city\":\"İzmir\",\"district\":\"Bornova\"}",
                InvoiceAddressSnapshotJson = "{}",
                DerivedStatus = derived,
                StoreFrontCode = storeFront,
                LabelPrintedAt = labelPrintedAt,
                CreatedAt = Now,
                UpdatedAt = Now,
                Version = 1
            }.Derived();
            db.Orders.Add(order);
            return order;
        }
        void AddLine(Order order, string sku, decimal ordered, decimal cancelled = 0m, string source = "{}", string? barcode = null)
        {
            db.OrderLines.Add(new OrderLine
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                OrderId = order.Id,
                ExternalLineId = $"{order.OrderNumber}-{sku}",
                Sku = sku,
                Barcode = barcode,
                TitleSnapshot = $"Ürün {sku}",
                OrderedQuantity = ordered,
                CancelledQuantity = cancelled,
                UnitPrice = 50m,
                VatRate = 20m,
                RawStatus = "Created",
                SourceSnapshotJson = source
            });
        }
        ShipmentPackage AddPackage(Order order, string external, ShipmentPackageStatus status, double hoursAgo, string? cargo = null, string? tracking = null, string? invoiceUrl = null)
        {
            var package = new ShipmentPackage
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = order.ConnectionId,
                OrderId = order.Id,
                ExternalPackageId = external,
                Status = status,
                RawStatus = status.ToString(),
                StatusOccurredAt = Now.AddHours(-hoursAgo),
                CargoProviderExternalId = cargo,
                CargoTrackingNumber = tracking,
                MarketplaceInvoiceUrl = invoiceUrl,
                MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown,
                CreatedAt = Now,
                UpdatedAt = Now,
                Version = 1
            };
            db.ShipmentPackages.Add(package);
            return package;
        }
        void AddShipped(Order order, ShipmentPackage package, double hoursAgo) =>
            db.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, PackageId = package.Id, CanonicalStatus = "SHIPPED", RawStatus = "Shipped", SourceEventId = $"olg:{Guid.NewGuid():N}", OccurredAt = Now.AddHours(-hoursAgo), RecordedAt = Now.AddHours(-hoursAgo) });
        Invoice AddInvoice(Order order, ShipmentPackage? package, PlatformConnection invoiceProvider, InvoiceStatus status, double hoursAgo)
        {
            var invoice = new Invoice
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                OrderId = order.Id,
                PackageId = package?.Id,
                ProviderConnectionId = invoiceProvider.Id,
                LegalEntityProfileId = profile.Id,
                InvoicePolicyId = policy.Id,
                InvoiceType = "EARSIVFATURA",
                SequencePurpose = "SALE",
                Status = status,
                Currency = "TRY",
                TaxExclusiveTotal = 100m,
                TaxTotal = 20m,
                PayableTotal = 120m,
                Note = "olg",
                IdempotencyKey = $"olg-invoice:{Guid.NewGuid():N}",
                InvoiceNumber = status == InvoiceStatus.Completed ? $"OLG2026{order.OrderNumber}" : null,
                IssuedAt = status == InvoiceStatus.Completed ? Now.AddHours(-hoursAgo) : null,
                CreatedAt = Now.AddHours(-hoursAgo),
                UpdatedAt = Now.AddHours(-hoursAgo)
            };
            db.Invoices.Add(invoice);
            return invoice;
        }
        void AddDeliveryState(Invoice invoice, ShipmentPackage package, string status) =>
            db.MarketplaceDeliveryStates.Add(new MarketplaceDeliveryState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InvoiceId = invoice.Id, ConnectionId = package.ConnectionId, PackageId = package.Id, AttemptNumber = 1, ExternalIdempotencyKey = $"olg-{Guid.NewGuid():N}", RequestHash = "h", DeliveryType = "LINK", Status = status, CreatedAt = Now.AddHours(-1), UpdatedAt = Now.AddHours(-1) });
        void AddDeliveryAttempt(Invoice invoice, ShipmentPackage package, string status) =>
            db.MarketplaceDeliveries.Add(new MarketplaceDelivery { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InvoiceId = invoice.Id, ConnectionId = package.ConnectionId, PackageId = package.Id, AttemptNumber = 1, IdempotencyKey = $"olg-{Guid.NewGuid():N}", RequestHash = "h", DeliveryType = "LINK", Status = status, CreatedAt = Now.AddHours(-1) });

        // Trendyol, new, one line partly cancelled and one whole: invoice of its package, delivery confirmed by its state.
        var newOrder = AddOrder(trendyol, "OLG-1", "NEW", 1, dueAt: Now.AddHours(20), customer: "{\"customerFirstName\":\"Ayşe\",\"customerLastName\":\"Yılmaz\",\"identityNumber\":\"12345678901\"}");
        AddLine(newOrder, "A", 2, 1);
        AddLine(newOrder, "B", 1, 1, barcode: "869000000001");
        var newPackage = AddPackage(newOrder, "OLG-1-P", ShipmentPackageStatus.New, 1, cargo: "ARAS", tracking: "T-1");
        var newInvoice = AddInvoice(newOrder, newPackage, provider, InvoiceStatus.Completed, 0.5);
        AddDeliveryState(newInvoice, newPackage, "CONFIRMED");

        // Trendyol, shipped: an order-level invoice, its delivery confirmed by an attempt only; shipped two hours ago.
        var shippedOrder = AddOrder(trendyol, "OLG-2", "SHIPPED", 5, dueAt: Now.AddHours(-2));
        AddLine(shippedOrder, "C", 1);
        var shippedPackage = AddPackage(shippedOrder, "OLG-2-P", ShipmentPackageStatus.Shipped, 2, cargo: "YURTICI", tracking: "T-2", invoiceUrl: "https://example.invalid/invoice/2.pdf");
        AddShipped(shippedOrder, shippedPackage, 2);
        var orderInvoice = AddInvoice(shippedOrder, null, provider, InvoiceStatus.Completed, 3);
        AddDeliveryAttempt(orderInvoice, shippedPackage, "CONFIRMED");

        // Trendyol, delivered, split: the delivered package and a cancelled one; an exchange resend with a tracking link; an
        // invoice of a passive provider, which the list does not read.
        var deliveredOrder = AddOrder(trendyol, "OLG-3", "DELIVERED", 50, dueAt: Now.AddHours(-30));
        AddLine(deliveredOrder, "D", 2);
        var deliveredPackage = AddPackage(deliveredOrder, "OLG-3-P", ShipmentPackageStatus.Delivered, 10, cargo: "ARAS", tracking: "T-3");
        AddPackage(deliveredOrder, "OLG-3-X", ShipmentPackageStatus.Cancelled, 9);
        AddShipped(deliveredOrder, deliveredPackage, 40);
        AddShipped(deliveredOrder, deliveredPackage, 30);
        AddInvoice(deliveredOrder, deliveredPackage, passiveProvider, InvoiceStatus.Completed, 20);
        db.ReturnClaims.Add(new ReturnClaim
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = trendyol.Id,
            OrderId = deliveredOrder.Id,
            ExternalClaimId = "olg-claim",
            Status = ReturnClaimStatus.Rejected,
            RawStatus = "Rejected",
            CustomerRequest = ReturnCustomerRequestPolicy.Change,
            ReasonCode = "WRONGCHANGEREQUEST",
            ReplacementPackageId = "OLG-3-R",
            ReplacementCargoProviderName = "Aras",
            ReplacementCargoTrackingNumber = "R-3",
            ReplacementCargoTrackingLink = "https://example.invalid/track/R-3",
            CreatedAt = Now,
            UpdatedAt = Now
        });

        // Hepsiburada: a new order without a package (unverified while it is that young) and a processing one with a package.
        var unverified = AddOrder(hepsiburada, "OLG-4", "NEW", 3);
        AddLine(unverified, "E", 1);
        var hbProcessing = AddOrder(hepsiburada, "OLG-5", "PROCESSING", 7, dueAt: Now.AddHours(5));
        AddLine(hbProcessing, "F", 3);
        AddPackage(hbProcessing, "OLG-5-P", ShipmentPackageStatus.Processing, 6, cargo: "HEPSIJET", tracking: "T-5");
        AddInvoice(hbProcessing, null, provider, InvoiceStatus.Draft, 6);

        // N11, processing, past its deadline: the N11 order info block.
        var n11Order = AddOrder(n11, "OLG-6", "PROCESSING", 30, dueAt: Now.AddHours(-1), labelPrintedAt: Now.AddHours(-4));
        AddLine(n11Order, "G", 1, source: "{\"shipmentInfo\":{\"campaignNumber\":\"KMP-1\"}}");
        AddPackage(n11Order, "OLG-6-P", ShipmentPackageStatus.Processing, 29);

        // Shopify: the "order:..:remainder" placeholder package is never listed.
        var shopifyOrder = AddOrder(shopify, "OLG-7", "NEW", 11);
        AddLine(shopifyOrder, "H", 2);
        AddPackage(shopifyOrder, "order:OLG-7:remainder", ShipmentPackageStatus.New, 11);
        AddPackage(shopifyOrder, "OLG-7-F", ShipmentPackageStatus.New, 10);

        // Trendyol, cancelled, with a hand-added resend already shipped.
        var cancelledOrder = AddOrder(trendyol, "OLG-8", "CANCELLED", 70, storeFront: "AZ");
        AddLine(cancelledOrder, "I", 1, 1);
        AddPackage(cancelledOrder, "OLG-8-P", ShipmentPackageStatus.Cancelled, 69);
        db.ManualResends.Add(new ManualResend { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = cancelledOrder.Id, CreatedAt = Now.AddHours(-2), ShippedAt = Now.AddHours(-1), UpdatedAt = Now.AddHours(-1) });

        // An order of a passive store is not listed.
        var passiveOrder = AddOrder(passive, "OLG-9", "NEW", 2);
        AddLine(passiveOrder, "J", 1);

        await db.SaveChangesAsync();
        return tenant.Id;
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveryStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveries.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Invoices.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.LegalEntityProfiles.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ManualResends.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderStatusHistory.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
