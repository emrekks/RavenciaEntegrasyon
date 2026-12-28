using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace MarketplaceHub.Application.Tests;

// A tenant with one row of every kind of tenant row in the model (and an active store of every marketplace), each holding what its
// foreign keys need and otherwise plain values: enough for a pass over "every tenant" to find something wherever it looks. A new entity is
// in it by itself. Meant shapes a loop acts on are given in Set; everything else is filler no test may read a meaning into.
internal static class TenantWorld
{
    private static readonly string[] Platforms = ["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"];

    // Values a loop looks for, by Entity.Property.
    private static readonly Dictionary<string, Func<DateTimeOffset, object>> Set = new(StringComparer.Ordinal)
    {
        ["Product.Status"] = _ => ProductStatus.Active,
        ["MarketplaceInvoiceReferenceHistory.InvoiceNumber"] = _ => "X",
        ["Order.CustomerSnapshotJson"] = _ => """{"firstName":"Test","lastName":"Alıcı"}""",
        ["InventoryItem.Reserved"] = _ => 0m,
        ["ChannelOffer.Status"] = _ => "ACTIVE",
        ["ChannelOffer.Currency"] = _ => "TRY",
        ["ChannelOffer.VatInclusion"] = _ => "INCLUDED",
        ["ChannelOffer.RoundingMode"] = _ => "HALF_EVEN",
        ["OperationalIssue.Status"] = _ => IssueStatus.Open,
        ["FullStockReconcileRun.Status"] = _ => "RUNNING",
        ["FullStockReconcileRun.PlannedJson"] = _ => "[]",
        ["FullStockReconcileSchedule.Frequency"] = _ => "DAILY",
        ["FullStockReconcileSchedule.Enabled"] = _ => true,
        ["FullStockReconcileSchedule.Mode"] = _ => "DIFF",
        ["WebhookSubscription.Status"] = _ => "ACTIVE",
        ["ExternalEffectRecord.Status"] = _ => "OUTCOME_UNKNOWN",
        ["ExternalEffectRecord.SentAt"] = now => now.AddHours(-2),
        ["ChannelListingProfile.DesiredStatus"] = _ => "ACTIVE",
        ["ChannelListingProfile.ActualStatus"] = _ => "WAITING_APPROVAL",
        ["ShipmentPackage.RawStatus"] = _ => "open",
        ["CategoryMapping.ScopeExternalId"] = _ => "",
        ["BrandMapping.ScopeExternalId"] = _ => "",
        ["AttributeMapping.ScopeExternalId"] = _ => "",
        ["AttributeValueMapping.ScopeExternalId"] = _ => "",
        ["InventoryItem.LocationCode"] = _ => "MAIN",
        ["AdReportFile.CampaignsJson"] = _ => "[]",
        ["PromotionOfferFile.RowsJson"] = _ => "[]",
        ["PushDevice.Environment"] = _ => "PRODUCTION",
        ["PanelNotification.Severity"] = _ => "error",
        ["Invoice.Status"] = _ => InvoiceStatus.Completed,
        ["LegalEntityProfile.Status"] = _ => "ACTIVE",
    };

    // A world that can be told from another one: every row of it has the id Id (so any address given that id finds a row, whatever the
    // address reads), its texts begin with Mark, and what two sellers can really share (barcode, order number …) has the same value in both.
    internal sealed record Named(Guid Id, string Mark);

    internal const string SharedKey = "8690000000017";
    private static readonly HashSet<string> SharedKeys = new(StringComparer.Ordinal)
    {
        "Barcode", "Sku", "SkuSnapshot", "BarcodeSnapshot", "StockCode", "MerchantSku", "ModelCode", "OrderNumber", "ExternalOrderNumber", "ExternalOrderId", "ExternalPackageId", "PackageNumber", "InvoiceNumber", "ExternalClaimId",
        "ExternalProductId", "ExternalVariantId", "ExternalQuestionId", "ExternalListingId"
    };

    public static async Task<Guid> SeedAsync(AppDbContext db, DateTimeOffset now, Named? named = null)
    {
        var tenant = PushTestData.NewTenant();
        var user = PushTestData.NewUser();
        if (named is not null)
        {
            (tenant.Id, tenant.DisplayName, user.Id, user.DisplayName) = (named.Id, $"{named.Mark}Firma", named.Id, $"{named.Mark}Kullanici");
            user.UserName = user.Email = $"{named.Mark.ToLowerInvariant()}@example.invalid";
            user.NormalizedUserName = user.NormalizedEmail = user.Email.ToUpperInvariant();
        }
        db.Tenants.Add(tenant);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var made = new Dictionary<IEntityType, object>
        {
            [db.Model.FindEntityType(typeof(Tenant))!] = tenant,
            [db.Model.FindEntityType(typeof(ApplicationUser))!] = user,
        };
        var connections = Platforms.Append("TRENDYOL_EFATURAM").Select(platform => new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = platform,
            ExternalStoreId = $"{Guid.NewGuid():N}"[..20],
            Status = "ACTIVE",
            ApiVersion = platform == "TRENDYOL" ? "V2" : "V1",
            SettingsJson = """{"ExternalWritesEnabled":true,"UserAgentIdentity":"1 - Test"}"""
        }).ToList();
        if (named is not null)
        {
            (connections[0].Id, connections[0].PublicId) = (named.Id, named.Id);
            foreach (var connection in connections) (connection.DisplayName, connection.ExternalStoreId) = ($"{named.Mark}{connection.PlatformCode}", $"{named.Mark}{connection.ExternalStoreId}"[..20]);
        }
        db.PlatformConnections.AddRange(connections);
        await db.SaveChangesAsync();
        made[db.Model.FindEntityType(typeof(PlatformConnection))!] = connections[0];

        // The first value a check constraint allows, by table column (the constraints are in the design-time model only).
        var allowed = db.GetService<IDesignTimeModel>().Model.GetEntityTypes().SelectMany(type => type.GetCheckConstraints()
            .SelectMany(check => Regex.Matches(check.Sql, "\"(\\w+)\" (?:IN \\(|= )'([^']+)'").Select(match => (Key: $"{type.ClrType.Name}.{match.Groups[1].Value}", Value: match.Groups[2].Value))))
            .GroupBy(x => x.Key).ToDictionary(x => x.Key, x => x.First().Value, StringComparer.Ordinal);
        var refused = new List<string>();
        foreach (var type in InOrder(db.Model))
        {
            if (made.ContainsKey(type)) continue;
            var row = Activator.CreateInstance(type.ClrType, nonPublic: true)!;
            Fill(type, row, tenant.Id, made, allowed, now, named);
            if (row is Order order) OrderSnapshots.Derive(order);
            db.Add(row);
            try { await db.SaveChangesAsync(); made[type] = row; if (row is Product) made[db.Model.FindEntityType(typeof(ProductModel))!] = await db.ProductModels.SingleAsync(model => model.TenantId == tenant.Id); }
            catch (Exception exception) when (exception is DbUpdateException or InvalidOperationException)
            {
                refused.Add($"{type.ClrType.Name}: {(exception.InnerException ?? exception).Message.ReplaceLineEndings(" ")}");
                db.Entry(row).State = EntityState.Detached;
            }
        }
        if (refused.Count > 0) throw new InvalidOperationException($"Give the values these need in {nameof(TenantWorld)}.{nameof(Set)}:{Environment.NewLine}{string.Join(Environment.NewLine, refused)}");
        // The jobs the sweeps look for: each way a job ends or waits, on the first store and on none.
        foreach (var status in Enum.GetValues<JobStatus>())
            foreach (var (type, connection) in new[] { (MarketplaceJobTypes.ProductSync, connections[0].Id), (MarketplaceJobTypes.PriceInventorySync, connections[0].Id), (MarketplaceJobTypes.ProductUpdate, connections[1].Id), (InvoicingJobTypes.InvoiceDueScan, (Guid?)null) })
            {
                var job = JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, connection, type, "{}", $"world:{status}:{type}", "test", now.AddHours(-1)));
                job.Status = status;
                job.CreatedAt = now.AddHours(-2);
                if (status == JobStatus.Leased) (job.LeaseTokenHash, job.LeaseExpiresAt, job.HeartbeatAt, job.AttemptCount) = ("x", now.AddMinutes(-10), now.AddMinutes(-20), 1);
                if (status is JobStatus.Succeeded or JobStatus.Dead or JobStatus.ManualReview or JobStatus.Cancelled) job.CompletedAt = now.AddHours(-1);
            }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return tenant.Id;
    }

    // Every tenant row's kind, its principals first.
    private static List<IEntityType> InOrder(IModel model)
    {
        var (ordered, seen) = (new List<IEntityType>(), new HashSet<IEntityType>());
        void Visit(IEntityType type)
        {
            if (!seen.Add(type)) return;
            foreach (var key in type.GetForeignKeys().Where(key => key.IsRequired && key.PrincipalEntityType != type)) Visit(key.PrincipalEntityType);
            ordered.Add(type);
        }
        // Saving a card makes its model (ProductModelLinkCapture); a model without a card does not stay.
        seen.Add(model.FindEntityType(typeof(ProductModel))!);
        Visit(model.FindEntityType(typeof(Product))!);
        foreach (var type in model.GetEntityTypes().Where(type => !type.IsOwned() && !type.ClrType.IsAbstract && type.FindPrimaryKey() is not null && type.FindProperty("TenantId") is not null)) Visit(type);
        return ordered;
    }

    private static void Fill(IEntityType type, object row, Guid tenantId, Dictionary<IEntityType, object> made, Dictionary<string, string> allowed, DateTimeOffset now, Named? named)
    {
        foreach (var property in type.GetProperties().Where(property => property.PropertyInfo is { CanWrite: true }))
        {
            var info = property.PropertyInfo!;
            var plain = Nullable.GetUnderlyingType(info.PropertyType) ?? info.PropertyType;
            if (property.Name == "TenantId") info.SetValue(row, tenantId);
            else if (Set.TryGetValue($"{type.ClrType.Name}.{property.Name}", out var value)) info.SetValue(row, value(now));
            else if (Principal(property) is { } key && made.TryGetValue(key.PrincipalEntityType, out var principal))
                info.SetValue(row, key.PrincipalKey.Properties[key.Properties.ToList().IndexOf(property)].PropertyInfo!.GetValue(principal));
            else if (named is not null && plain == typeof(Guid) && property.IsPrimaryKey() && type.FindPrimaryKey()!.Properties.Count == 1) info.SetValue(row, made.Keys.Any(other => other.GetRootType() == type.GetRootType()) ? Guid.CreateVersion7() : named.Id);
            else if (named is not null && plain == typeof(string) && Marked(type, property, named, allowed) is { } text) info.SetValue(row, text);
            else if (property.IsNullable || Nullable.GetUnderlyingType(info.PropertyType) is not null) continue;
            else if (Loose(property.Name, made) is { } id) info.SetValue(row, id);
            else if (plain == typeof(Guid)) info.SetValue(row, named?.Id ?? Guid.CreateVersion7());
            else if (plain == typeof(string) && allowed.TryGetValue($"{type.ClrType.Name}.{property.Name}", out var first)) info.SetValue(row, first);
            else if (plain == typeof(string)) { if (string.IsNullOrEmpty((string?)info.GetValue(row))) info.SetValue(row, Text(property)); }
            else if (plain == typeof(DateTimeOffset)) info.SetValue(row, now.AddDays(-3));
            else if (plain == typeof(DateOnly)) info.SetValue(row, DateOnly.FromDateTime(now.UtcDateTime.AddDays(-3)));
            else if (plain == typeof(byte[])) info.SetValue(row, new byte[] { 1 });
            else if (plain == typeof(decimal) || plain == typeof(int) || plain == typeof(long)) { if (Convert.ToDecimal(info.GetValue(row)) == 0m && !property.IsPrimaryKey()) info.SetValue(row, Convert.ChangeType(1, plain)); }
        }
    }

    // Free text only: a code, a status, a JSON document or a short field keeps the plain filler.
    private static string? Marked(IEntityType type, IProperty property, Named named, Dictionary<string, string> allowed)
    {
        if (SharedKeys.Contains(property.Name)) return SharedKey;
        if (allowed.ContainsKey($"{type.ClrType.Name}.{property.Name}") || property.Name.EndsWith("Json", StringComparison.Ordinal) || property.GetColumnType() == "jsonb") return null;
        // These two hold exactly one value, and their foreign key has it already.
        if (type.ClrType == typeof(ProductAttributeAssignment) || type.ClrType == typeof(ProductModelAttribute) || NotText.IsMatch(property.Name)) return null;
        var text = $"{named.Mark}{type.ClrType.Name}{property.Name}";
        var length = property.GetMaxLength() ?? int.MaxValue;
        return length < named.Mark.Length + 3 ? null : text.Length <= length ? text : text[..length];
    }

    private static readonly Regex NotText = new("(Status|State|Kind|Type|Code|Currency|Mode|Hash|Sha256|Digest|Ciphertext|Nonce|Url|Locale|Severity|Priority|Reason|Result|Outcome|Action|Environment|Frequency|Lane|Stage|Phase|Version|Cursor|Token|Stamp)$", RegexOptions.CultureInvariant);

    private static IForeignKey? Principal(IProperty property) => property.GetContainingForeignKeys().FirstOrDefault(key => key.PrincipalEntityType != property.DeclaringType && (key.Properties.Count == 1 || property.Name != "TenantId"));

    // An id the model holds no foreign key for, by its name.
    private static object? Loose(string name, Dictionary<IEntityType, object> made)
    {
        var entity = name switch { "ConnectionId" => typeof(PlatformConnection), "VariantId" => typeof(ProductVariant), "ProductId" => typeof(Product), "OrderId" => typeof(Order), "JobId" => typeof(IntegrationJob), "UserId" => typeof(ApplicationUser), _ => null };
        return entity is null ? null : made.FirstOrDefault(row => row.Key.ClrType == entity).Value is { } found ? entity.GetProperty("Id")!.GetValue(found) : null;
    }

    private static string Text(IProperty property)
    {
        if (property.Name.EndsWith("Json", StringComparison.Ordinal) || property.GetColumnType() == "jsonb") return "{}";
        var text = property.GetMaxLength() is { } length and < 32 ? "x" : $"{Guid.NewGuid():N}";
        return property.Name == "Currency" ? "TRY" : text;
    }
}
