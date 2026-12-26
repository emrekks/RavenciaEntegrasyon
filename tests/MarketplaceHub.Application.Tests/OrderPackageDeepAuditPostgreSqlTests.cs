using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Deep audit 2026-10-20 S5, S6, S16: package line allocations are one row per sync event (only the
// latest counts), a settled Hepsiburada package reservation must not block the next package, and a
// resent successful picking answers with the package instead of an error.
[Collection("postgres-integration")]
public sealed class OrderPackageDeepAuditPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task HepsiburadaPackage_CountsOnlyTheLatestAllocationOfLivePackages()
    {
        var seed = await SeedAsync("oa-hb", "HEPSIBURADA", lineQuantity: 3);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                // The package's one allocation (its later read: 1 unit; T2-DO1 keeps one row per package line) and a
                // cancelled package that held 2.
                db.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, PackageId = seed.PackageId, OrderLineId = seed.LineId, AllocatedQuantity = 1, SourceEventId = "HB1:1760000600000" });
                var cancelled = Package(seed, "HB-CANCELLED", ShipmentPackageStatus.Cancelled, "Cancelled");
                db.ShipmentPackages.Add(cancelled);
                db.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, PackageId = cancelled.Id, OrderLineId = seed.LineId, AllocatedQuantity = 2, SourceEventId = "HB-CANCELLED:1760000000000" });
                await db.SaveChangesAsync();
            }
            var port = new RecordingOrderPort();
            await using var service = fixture.CreateContext();

            var result = await NewService(service, port).CreateOrderPackageInstantAsync(seed.TenantId, seed.OrderId, 1, Request(seed.LineId, 2), "oa-hb:create", "oa-hb", CancellationToken.None);

            Assert.Null(result.Error);
            Assert.Equal(2, Assert.Single(port.CreatedPackages).LineItems.Single().Quantity);
            await using var verify = fixture.CreateContext();
            var detail = await NewService(verify, port).OrderAsync(seed.TenantId, seed.OrderId, CancellationToken.None);
            Assert.Equal(1m, Assert.Single(detail.Value!.Lines).AllocatedQuantity);
            // The same key again: the package it made answers. Other lines under it are another package: refused, nothing sent.
            var again = await NewService(verify, port).CreateOrderPackageInstantAsync(seed.TenantId, seed.OrderId, 1, Request(seed.LineId, 2), "oa-hb:create", "oa-hb", CancellationToken.None);
            Assert.Equal("PKG-NEW", again.Value?.PackageNumber);
            var other = await NewService(verify, port).CreateOrderPackageInstantAsync(seed.TenantId, seed.OrderId, 1, Request(seed.LineId, 1), "oa-hb:create", "oa-hb", CancellationToken.None);
            Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (other.Error!.Status, other.Error.Code));
            // So is another carrier, desi or parcel count for the same lines.
            var asked = Request(seed.LineId, 2);
            foreach (var changed in new[] { asked with { Carrier = "Aras" }, asked with { CargoCompany = "AR" }, asked with { Deci = 2 }, asked with { ParcelQuantity = 2 }, asked with { ShippingAddressLabel = "Mağaza" } })
            {
                var refused = await NewService(verify, port).CreateOrderPackageInstantAsync(seed.TenantId, seed.OrderId, 1, changed, "oa-hb:create", "oa-hb", CancellationToken.None);
                Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (refused.Error?.Status, refused.Error?.Code));
            }
            Assert.Single(port.CreatedPackages);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task HepsiburadaPackage_ASettledReservationNoLongerBlocksTheNextPackage()
    {
        var seed = await SeedAsync("oa-res", "HEPSIBURADA", lineQuantity: 2);
        var prefix = $"HEPSIBURADA_PACKAGE_CREATE:{seed.ConnectionId:N}:{seed.OrderId:N}";
        Guid reservationId;
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var reservation = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, EffectType = prefix, IdempotencyKey = prefix, CreatedAt = DateTimeOffset.UtcNow.AddHours(-1), CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-20), Outcome = "UNRESOLVED", ConnectionId = seed.ConnectionId, TargetId = seed.OrderId, Action = "CREATE_PACKAGE", ExpectedValue = "1" };
                reservationId = reservation.Id;
                db.ExternalEffectRecords.Add(reservation);
                await db.SaveChangesAsync();
            }
            var port = new RecordingOrderPort();
            await using var service = fixture.CreateContext();

            var result = await NewService(service, port).CreateOrderPackageInstantAsync(seed.TenantId, seed.OrderId, 1, Request(seed.LineId, 1), "oa-res:create", "oa-res", CancellationToken.None);

            Assert.Null(result.Error);
            await using var verify = fixture.CreateContext();
            var settled = await verify.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == reservationId);
            Assert.Equal(ShipmentService.HepsiburadaPackageReservationSettledKey(prefix, reservationId), settled.IdempotencyKey);
            Assert.True(await verify.ExternalEffectRecords.AnyAsync(x => x.TenantId == seed.TenantId && x.EffectType == $"{prefix}:PKG-NEW" && x.CompletedAt != null));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // The answer never came: the package may exist at Hepsiburada. The same request again, or another one on the order,
    // must not send a second package while nobody knows; the queued check reads the outcome.
    [PostgreSqlTheory]
    [InlineData(AdapterErrorClass.TransientNetwork, null)]
    [InlineData(AdapterErrorClass.Remote5xx, 504)]
    public async Task HepsiburadaPackage_AnUnclearAnswerIsNeverSentAgain(AdapterErrorClass errorClass, int? httpStatus)
    {
        var seed = await SeedAsync("oa-unc", "HEPSIBURADA", lineQuantity: 2);
        try
        {
            var port = new RecordingOrderPort { CreateError = new(errorClass, "HEPSIBURADA_NO_ANSWER", "Yanıt alınamadı.", httpStatus, null, null) };
            async Task<ServiceResult<CreateOrderPackageResult>> CreateAsync(string key)
            {
                await using var db = fixture.CreateContext();
                return await NewService(db, port).CreateOrderPackageInstantAsync(seed.TenantId, seed.OrderId, 1, Request(seed.LineId, 1), key, "oa-unc", CancellationToken.None);
            }

            Assert.Equal(("EXTERNAL_EFFECT_VERIFYING", 409), Refusal(await CreateAsync("oa-unc:create")));
            port.CreateError = null;
            Assert.Equal(("EXTERNAL_EFFECT_AMBIGUOUS", 409), Refusal(await CreateAsync("oa-unc:create")));
            Assert.Equal(("EXTERNAL_EFFECT_AMBIGUOUS", 409), Refusal(await CreateAsync("oa-unc:other")));

            Assert.Single(port.CreatedPackages);
            await using var verify = fixture.CreateContext();
            var effect = await verify.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
            Assert.Null(effect.CompletedAt);
            Assert.True(await verify.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId && x.JobDedupKey == ExternalEffectReconcilePolicy.JobDedupKey(effect.Id)));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Hepsiburada opened the package and the panel has not read it yet: another request on the order would open a second one, so it waits
    // for the order read. The same key again gets the package it opened, or, when the record holds no number, the same refusal.
    [PostgreSqlFact]
    public async Task HepsiburadaPackage_AnOpenedPackageThePanelHasNotReadBlocksTheNextOne()
    {
        var seed = await SeedAsync("oa-back", "HEPSIBURADA", lineQuantity: 2);
        try
        {
            var port = new RecordingOrderPort();
            async Task<ServiceResult<CreateOrderPackageResult>> CreateAsync(string key)
            {
                await using var db = fixture.CreateContext();
                return await NewService(db, port).CreateOrderPackageInstantAsync(seed.TenantId, seed.OrderId, 1, Request(seed.LineId, 1), key, "oa-back", CancellationToken.None);
            }

            Assert.Equal("PKG-NEW", (await CreateAsync("oa-back:create")).Value!.PackageNumber);
            Assert.Equal("PKG-NEW", (await CreateAsync("oa-back:create")).Value!.PackageNumber);
            Assert.Equal(("PACKAGE_CREATE_READBACK_REQUIRED", 409), Refusal(await CreateAsync("oa-back:other")));
            Assert.Single(port.CreatedPackages);

            // A record that was settled without a package number answers its key with the same refusal.
            await using (var db = fixture.CreateContext())
            {
                await db.ExternalEffectRecords.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.EffectType, x => x.EffectType.Replace("PKG-NEW", "")));
                Assert.Equal(1, await db.ExternalEffectRecords.CountAsync(x => x.TenantId == seed.TenantId && x.CompletedAt != null && x.EffectType.EndsWith(":")));
            }
            Assert.Equal(("PACKAGE_CREATE_READBACK_REQUIRED", 409), Refusal(await CreateAsync("oa-back:create")));
            await using (var db = fixture.CreateContext())
                await db.ExternalEffectRecords.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.EffectType, x => x.EffectType + "PKG-NEW"));

            // The order read brought the package: the next one opens.
            await using (var db = fixture.CreateContext())
            {
                db.ShipmentPackages.Add(Package(seed, "PKG-NEW", ShipmentPackageStatus.New, "Open"));
                await db.SaveChangesAsync();
            }
            Assert.Null((await CreateAsync("oa-back:other")).Error);
            Assert.Equal(2, port.CreatedPackages.Count);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task InstantPicking_SendsTheLatestAllocationAndAnswersAResendWithThePackage()
    {
        var seed = await SeedAsync("oa-pick", "TRENDYOL", lineQuantity: 2);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                db.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, PackageId = seed.PackageId, OrderLineId = seed.LineId, AllocatedQuantity = 1, SourceEventId = "TY1:1760000600000" });
                await db.SaveChangesAsync();
            }
            var port = new RecordingOrderPort();
            await using (var first = fixture.CreateContext())
            {
                var result = await NewService(first, port).ProcessShipmentInstantAsync(seed.TenantId, seed.PackageId, 1, "oa-pick:key", "oa-pick", CancellationToken.None);
                Assert.Null(result.Error);
            }
            using (var payload = JsonDocument.Parse(Assert.Single(port.Actions).PayloadJson))
            {
                var line = Assert.Single(payload.RootElement.GetProperty("lines").EnumerateArray());
                Assert.Equal(1, line.GetProperty("quantity").GetInt32());
            }

            // The same request again, with the version the first one answered before it changed the package.
            await using var resend = fixture.CreateContext();
            var replay = await NewService(resend, port).ProcessShipmentInstantAsync(seed.TenantId, seed.PackageId, 1, "oa-pick:key", "oa-pick", CancellationToken.None);

            Assert.Null(replay.Error);
            Assert.Equal("PROCESSING", replay.Value!.Status);
            // Another package under the key: refused, nothing sent for it.
            var second = Package(seed, "oa-pick-2", ShipmentPackageStatus.New, "Created");
            resend.ShipmentPackages.Add(second);
            await resend.SaveChangesAsync();
            var other = await NewService(resend, port).ProcessShipmentInstantAsync(seed.TenantId, second.Id, 1, "oa-pick:key", "oa-pick", CancellationToken.None);
            Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (other.Error!.Status, other.Error.Code));
            Assert.Single(port.Actions);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // S18: live packages only, the latest status change first, paged by (StatusOccurredAt, Id).
    [PostgreSqlFact]
    public async Task ShipmentsPage_ListsLivePackagesNewestFirstAndFiltersByWireStatus()
    {
        var seed = await SeedAsync("oa-shp", "TRENDYOL", lineQuantity: 1);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var parent = Package(seed, "oa-parent", ShipmentPackageStatus.Cancelled, "UnPacked");
                parent.StatusOccurredAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                var child = Package(seed, "oa-child", ShipmentPackageStatus.ReadyToShip, "Invoiced");
                child.OriginExternalPackageId = "oa-parent";
                child.StatusOccurredAt = DateTimeOffset.UtcNow.AddMinutes(-30);
                db.ShipmentPackages.AddRange(parent, child);
                await db.SaveChangesAsync();
            }
            await using var service = fixture.CreateContext();
            var sales = new MarketplaceSalesService(service, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);

            var first = await sales.ShipmentsAsync(seed.TenantId, 1, null, null, CancellationToken.None);
            var second = await sales.ShipmentsAsync(seed.TenantId, 1, first.NextCursor, null, CancellationToken.None);
            var ready = await sales.ShipmentsAsync(seed.TenantId, 10, null, "READY_TO_SHIP", CancellationToken.None);

            Assert.Equal("oa-child", Assert.Single(first.Items).ExternalPackageId);
            Assert.True(first.HasMore);
            Assert.Equal("oa-shp-pkg", Assert.Single(second.Items).ExternalPackageId);
            Assert.False(second.HasMore);
            Assert.Equal("oa-child", Assert.Single(ready.Items).ExternalPackageId);
            await Assert.ThrowsAsync<ArgumentException>(() => sales.ShipmentsAsync(seed.TenantId, 10, null, "LATE", CancellationToken.None));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // S17: only Trendyol packages change carrier here; a resent change answers with the carrier it asked for.
    [PostgreSqlFact]
    public async Task CargoChange_IsTrendyolOnlyAndAResendProjectsTheRecordedCarrier()
    {
        var hepsiburada = await SeedAsync("oa-hbc", "HEPSIBURADA", lineQuantity: 1);
        var trendyol = await SeedAsync("oa-tyc", "TRENDYOL", lineQuantity: 1);
        try
        {
            var port = new RecordingOrderPort();
            await using (var db = fixture.CreateContext())
            {
                var refused = await NewService(db, port).ChangeCargoProviderInstantAsync(hepsiburada.TenantId, hepsiburada.PackageId, 1, new("CHANGE_CARGO_PROVIDER", """{"cargoProvider":"ARASMP"}"""), "oa-hbc:key", "oa-hbc", CancellationToken.None);
                Assert.Equal(422, refused.Error!.Status);
                db.ExternalEffectRecords.Add(new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = trendyol.TenantId, EffectType = "TRENDYOL_INSTANT_CARGO_PROVIDER_CHANGE", IdempotencyKey = "oa-tyc:key", CreatedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow, Outcome = "APPLIED", ConnectionId = trendyol.ConnectionId, TargetId = trendyol.PackageId, Action = "CHANGE_CARGO_PROVIDER", ExpectedValue = "ARASMP" });
                await db.SaveChangesAsync();
            }
            await using var resend = fixture.CreateContext();
            // Another carrier under the key is another request: refused, never answered with the recorded one.
            var other = await NewService(resend, port).ChangeCargoProviderInstantAsync(trendyol.TenantId, trendyol.PackageId, 0, new("CHANGE_CARGO_PROVIDER", """{"cargoProvider":"TEXMP"}"""), "oa-tyc:key", "oa-tyc", CancellationToken.None);
            Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (other.Error!.Status, other.Error.Code));
            // The same carrier on an old version: the recorded change answers.
            var replay = await NewService(resend, port).ChangeCargoProviderInstantAsync(trendyol.TenantId, trendyol.PackageId, 0, new("CHANGE_CARGO_PROVIDER", """{"cargoProvider":"ARASMP"}"""), "oa-tyc:key", "oa-tyc", CancellationToken.None);

            Assert.Null(replay.Error);
            Assert.Equal("ARASMP", replay.Value!.CargoProviderName);
            Assert.Empty(port.Actions);
        }
        finally
        {
            await CleanupAsync(hepsiburada.TenantId);
            await CleanupAsync(trendyol.TenantId);
        }
    }

    // B23's class on the queued package actions: a key answers only for the package and action it queued.
    [PostgreSqlFact]
    public async Task QueuedPackageAction_OneKeyBelongsToOnePackageAndAction()
    {
        var seed = await SeedAsync("oa-key", "TRENDYOL", lineQuantity: 1);
        try
        {
            var other = Package(seed, "oa-key-2", ShipmentPackageStatus.New, "Created");
            await using (var db = fixture.CreateContext()) { db.ShipmentPackages.Add(other); await db.SaveChangesAsync(); }
            async Task<ServiceResult<Guid>> QueueAsync(Guid packageId, string carrier)
            {
                await using var db = fixture.CreateContext();
                return await NewService(db, new RecordingOrderPort()).EnqueueShipmentActionAsync(seed.TenantId, packageId, 1, new("CHANGE_CARGO_PROVIDER", $$"""{"cargoProvider":"{{carrier}}"}"""), "oa-key:key", "oa-key", CancellationToken.None);
            }

            var first = await QueueAsync(seed.PackageId, "ARASMP");
            Assert.True(first.Succeeded, first.Error?.Message);
            Assert.Equal(first.Value, (await QueueAsync(seed.PackageId, "ARASMP")).Value);
            foreach (var refused in new[] { await QueueAsync(other.Id, "ARASMP"), await QueueAsync(seed.PackageId, "TEXMP") })
                Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (refused.Error!.Status, refused.Error.Code));
            await using var verify = fixture.CreateContext();
            Assert.Equal(1, await verify.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // The same class on the label and the label test: the key names its package and what was asked of it.
    [PostgreSqlFact]
    public async Task LabelAndProbeKeys_BelongToTheirPackageAndRequest()
    {
        var seed = await SeedAsync("oa-lab", "TRENDYOL", lineQuantity: 1);
        try
        {
            var actor = Guid.CreateVersion7();
            var other = Package(seed, "oa-lab-2", ShipmentPackageStatus.New, "Created");
            await using (var db = fixture.CreateContext())
            {
                db.ShipmentPackages.Add(other);
                await db.SaveChangesAsync();
                await db.Orders.Where(x => x.Id == seed.OrderId).ExecuteUpdateAsync(set => set.SetProperty(x => x.CustomerSnapshotJson, "{\"micro\":false}"));
                await db.ShipmentPackages.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.CargoTrackingNumber, "7260001").SetProperty(x => x.CargoProviderExternalId, "ARASMP"));
            }
            var port = new RecordingOrderPort();
            async Task<ServiceResult<Guid>> Ask(Func<MarketplaceSalesService, Task<ServiceResult<Guid>>> ask) { await using var db = fixture.CreateContext(); return await ask(NewService(db, port)); }
            Task<ServiceResult<Guid>> Label(Guid package, int boxes) => Ask(sales => sales.EnqueueCommonLabelAsync(seed.TenantId, package, 1, boxes, 2m, "oa-lab:label", "oa-lab", CancellationToken.None));
            Task<ServiceResult<Guid>> Probe(Guid package, decimal volume) =>
                Ask(sales => sales.EnqueueLabelCapabilityProbeAsync(seed.TenantId, actor, package, 1, MarketplaceCapabilities.LabelRead, 1, volume, "oa-lab:probe", "oa-lab", CancellationToken.None));
            static void Holds(ServiceResult<Guid> first, ServiceResult<Guid> again, params ServiceResult<Guid>[] others)
            {
                Assert.True(first.Succeeded, first.Error?.Message);
                Assert.Equal(first.Value, again.Value);
                Assert.All(others, other => Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (other.Error!.Status, other.Error.Code)));
            }

            Holds(await Label(seed.PackageId, 1), await Label(seed.PackageId, 1), await Label(other.Id, 1), await Label(seed.PackageId, 2));
            Holds(await Probe(seed.PackageId, 10m), await Probe(seed.PackageId, 10m), await Probe(other.Id, 10m), await Probe(seed.PackageId, 11m));
            Assert.Empty(port.Actions);
            await using var verify = fixture.CreateContext();
            Assert.Equal(2, await verify.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId && (x.JobType == MarketplaceJobTypes.CommonLabel || x.JobType == MarketplaceJobTypes.CapabilityProbe)));
        }
        finally
        {
            await using (var db = fixture.CreateContext()) await db.ShipmentDocumentAttempts.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await CleanupAsync(seed.TenantId);
        }
    }

    private static (string?, int?) Refusal<T>(ServiceResult<T> result) => (result.Error?.Code, result.Error?.Status);

    private static OrderPackageCreateRequest Request(Guid lineId, int quantity) =>
        new("PKG-BARCODE", "HX", "HepsiJet", "Panel", 1, 1, "Depo", "Standart", [new(lineId, quantity)]);

    private MarketplaceSalesService NewService(AppDbContext db, IOrderPort port) =>
        // A Hepsiburada test environment meets the write switches like a live connection (owner decision, 10 Dec 2026): the server flag and the seeded connection's own switch are on.
        new(db, null!, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), null!, port, null!, null!, TimeProvider.System);

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid OrderId, Guid PackageId, Guid LineId);

    private static ShipmentPackage Package(Seed seed, string externalId, ShipmentPackageStatus status, string rawStatus) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.TenantId,
        ConnectionId = seed.ConnectionId,
        OrderId = seed.OrderId,
        ExternalPackageId = externalId,
        Status = status,
        RawStatus = rawStatus,
        StatusOccurredAt = DateTimeOffset.UtcNow.AddHours(-2),
        MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Version = 1
    };

    private async Task<Seed> SeedAsync(string code, string platform, decimal lineQuantity)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..20], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "STAGE", DisplayName = code, ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}" };
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = $"{code}-order",
            OrderNumber = $"{code}-order",
            Currency = "TRY",
            GrossAmount = 100m,
            NetAmount = 100m,
            OrderedAt = now.AddHours(-3),
            LastRemoteModifiedAt = now.AddHours(-3),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "NEW",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "4242", Sku = "OA-1", TitleSnapshot = "Derin inceleme", OrderedQuantity = lineQuantity, UnitPrice = 50m, VatRate = 20m, RawStatus = "Open" };
        var seed = new Seed(tenant.Id, connection.Id, order.Id, Guid.Empty, line.Id);
        var package = Package(seed, $"{code}-pkg", ShipmentPackageStatus.New, "Created");
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Shipment, IntervalSeconds = 0, Enabled = true, Version = 1 });
        db.Orders.Add(order);
        db.OrderLines.Add(line);
        db.ShipmentPackages.Add(package);
        await db.SaveChangesAsync();
        return seed with { PackageId = package.Id };
    }

    // Jobs, attempts and outbox rows go before the tenant: the lease tests in the same database take any pending job.
    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ExternalEffectRecords.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderStatusHistory.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class RecordingOrderPort : IOrderPort
    {
        public List<PackageActionCommand> Actions { get; } = [];
        public List<CreateOrderPackageCommand> CreatedPackages { get; } = [];
        public AdapterError? CreateError { get; set; }

        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken)
        {
            Actions.Add(command);
            return Task.FromResult(AdapterResult<PackageActionResult>.Success(new(command.ExternalPackageId, "Picking", null)));
        }
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyList<RemotePackageableLine>>.Success([new(externalLineItemId, 3)]));
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken)
        {
            CreatedPackages.Add(command);
            return Task.FromResult(CreateError is { } error ? AdapterResult<CreateOrderPackageResult>.Failure(error) : AdapterResult<CreateOrderPackageResult>.Success(new("PKG-NEW")));
        }
        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
