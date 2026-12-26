using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// 25-2 (review of 26 Dec 2026): the panel keeps 34 and 34" (inches) under one value, which may be mapped to the marketplace's 34 and to its
// 34". What a variant goes as is told by its own size, on every marketplace that maps values: never 34 trousers as 34 inches.
[Collection("postgres-integration")]
public sealed class InchSizeSendPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Plain = "34";
    private const string Inch = "34\"";
    private const string Stops = "OPTION_VALUE_MAPPING_REQUIRED";
    private const string Unmapped = "ATTRIBUTE_VALUE_MAPPING_REQUIRED";
    private static readonly string[] Platforms = ["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA"];

    // The panel's value, the marketplace values it is mapped to (oldest first), the sizes of the card's two variants, and what they go as
    // (or the refusal).
    public static TheoryData<string, string, string, string, string> Cases()
    {
        var data = new TheoryData<string, string, string, string, string>();
        foreach (var platform in Platforms)
        {
            foreach (var panel in new[] { Plain, Inch })
            {
                foreach (var mapped in new[] { $"{Plain}|{Inch}", $"{Inch}|{Plain}" })
                {
                    data.Add(platform, panel, mapped, $"{Plain}|M", $"{Plain}|M");
                    data.Add(platform, panel, mapped, $"{Inch}|M", $"{Inch}|M");
                    data.Add(platform, panel, mapped, $"{Plain}|{Inch}", $"{Plain}|{Inch}");
                }
            }
            // One mapped alone: the size written like it goes, the other one stops instead of going as it.
            data.Add(platform, Inch, Plain, $"{Plain}|M", $"{Plain}|M");
            data.Add(platform, Inch, Inch, $"{Plain}|M", Stops);
            data.Add(platform, Plain, Inch, $"{Inch}|M", $"{Inch}|M");
            data.Add(platform, Plain, Plain, $"{Inch}|M", Stops);
            data.Add(platform, Inch, "34 inç", $"{Plain}|M", Stops);
            // Alone in the card, a size mapped to the other spelling stops while the marketplace lists its own (AListWithoutTheOwnSize for the rest).
            data.Add(platform, Inch, Plain, $"{Inch}|M", Stops);
            data.Add(platform, Plain, Inch, $"{Plain}|M", Stops);
            data.Add(platform, Inch, $"34 inç|{Plain}", $"{Inch}|M", "34 inç|M");
            data.Add(platform, Inch, Plain, $"{Plain}|{Inch}", Unmapped);
            data.Add(platform, Plain, Plain, $"{Plain}|{Inch}", Stops);
        }
        return data;
    }

    [PostgreSqlTheory]
    [MemberData(nameof(Cases))]
    public Task AVariantGoesAsItsOwnSize(string platform, string panel, string mapped, string sizes, string expected) => SendAsync(platform, panel, mapped, sizes, expected, custom: false, held: false);

    // The marketplace's list does not have the size as the variant writes it (or only as a closed value): the owner's mapping goes.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", Inch, Plain)]
    [InlineData("TRENDYOL", Plain, Inch)]
    [InlineData("HEPSIBURADA", Inch, Plain)]
    [InlineData("N11", Inch, Plain)]
    [InlineData("PAZARAMA", Inch, Plain)]
    public Task AListWithoutTheOwnSize_KeepsTheOwnersMapping(string platform, string own, string mapped) => SendAsync(platform, own, mapped, $"{own}|M", $"{mapped}|M", custom: false, held: false, closed: own);

    // Free text is no way round it: the field has the value, only the mapping is missing.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    public Task AFreeTextField_StopsWhileTheOwnSizeIsListed(string platform) => SendAsync(platform, Inch, Plain, $"{Inch}|M", Stops, custom: true, held: false);

    // A field that takes free text gets the variant's own size, not the panel value's spelling, when no value is mapped for it.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    public Task AFreeTextField_TakesTheVariantsOwnSize(string platform) => SendAsync(platform, Inch, Inch, $"{Plain}|M", $"{Plain}|M", custom: true, held: false);

    // The variant holds Beden as an attribute too, under the panel's one value.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public Task AnAttributeHeldBesideTheOption_DoesNotChangeTheSize(string platform) => SendAsync(platform, Inch, $"{Plain}|{Inch}", $"{Plain}|{Inch}", $"{Plain}|{Inch}", custom: false, held: true);

    // The publish window's check runs the same rule: the size that cannot go is one finding, on its field and with where it is mapped, and
    // the card's other finding is still listed beside it.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public Task TheCheckNamesTheSize_AndTheOtherFindings(string platform) => SendAsync(platform, Inch, Inch, $"{Plain}|M", "", custom: false, held: false, check: true);

    // The same for a size mapped only to the other spelling while the marketplace lists its own; free text is no way round it in the check either.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", Inch, Plain, false)]
    [InlineData("HEPSIBURADA", Inch, Plain, false)]
    [InlineData("N11", Inch, Plain, false)]
    [InlineData("PAZARAMA", Inch, Plain, false)]
    [InlineData("TRENDYOL", Plain, Inch, false)]
    [InlineData("HEPSIBURADA", Plain, Inch, true)]
    [InlineData("N11", Plain, Inch, true)]
    public Task TheCheckNamesTheSizeTheMarketplaceLists_AndTheOtherFindings(string platform, string own, string mapped, bool custom) =>
        SendAsync(platform, own, mapped, $"{own}|M", "", custom, held: false, check: true);

    private async Task SendAsync(string platform, string panel, string mapped, string sizes, string expected, bool custom, bool held, string? closed = null, bool check = false)
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var connection = seeded.Connections.Single(x => x.PlatformCode == platform);
        var (tenantId, card, now) = (seeded.Tenant.Id, seeded.Cards[0], fixture.Now);
        var field = platform == "PAZARAMA" ? Guid.CreateVersion7().ToString() : "3001";
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var fields = await db.ReferenceSnapshots.AsNoTracking().SingleAsync(x => x.ConnectionId == connection.Id && x.ResourceType == "CATEGORY_ATTRIBUTES");
        ReferenceItem Item(Guid snapshotId, string type, string externalId, string name, bool active = true) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connection.Id,
            SnapshotId = snapshotId,
            ResourceType = type,
            ExternalId = externalId,
            Name = name,
            NormalizedName = name.ToUpperInvariant(),
            Path = name,
            IsLeaf = true,
            IsActive = active,
            PayloadHash = externalId,
            AllowsCustomValue = custom
        };
        db.ReferenceItems.Add(Item(fields.Id, "CATEGORY_ATTRIBUTES", field, "Beden"));
        var values = new ReferenceSnapshot
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connection.Id,
            ResourceType = "ATTRIBUTE_VALUES",
            ScopeExternalId = $"{fields.ScopeExternalId}/{field}",
            SourceVersion = "values",
            ContentHash = $"hash-{field}",
            FetchedAt = now,
            IsCurrent = true,
            ItemCount = 4
        };
        db.ReferenceSnapshots.Add(values);
        var remote = new[] { Plain, Inch, "M", "34 inç" }.Select((name, index) => (Name: name, Id: platform == "PAZARAMA" ? Guid.CreateVersion7().ToString() : $"{9100 + index}")).ToDictionary(x => x.Name, x => x.Id);
        db.ReferenceItems.AddRange(remote.Select(x => Item(values.Id, "ATTRIBUTE_VALUES", x.Value, x.Key, x.Key != closed)));

        var size = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenantId, Code = "BEDEN-INCH", Name = "Beden", DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now, Version = 1 };
        AttributeValue Value(string name) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, AttributeId = size.Id, Value = name, NormalizedValue = name, Version = 1 };
        var (own, medium) = (Value(panel), Value("M"));
        db.AttributeDefinitions.Add(size);
        db.AttributeValues.AddRange(own, medium);
        db.AttributeMappings.Add(new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, SnapshotId = fields.Id, LocalId = size.Id, ScopeExternalId = fields.ScopeExternalId, ExternalId = field, Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        void Map(AttributeValue value, string name, int minute) => db.AttributeValueMappings.Add(new AttributeValueMapping { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, SnapshotId = values.Id, LocalId = value.Id, ScopeExternalId = values.ScopeExternalId, ExternalId = remote[name], Status = "VERIFIED", VerifiedAt = now.AddMinutes(minute), Version = 1 });
        Map(medium, "M", 0);
        foreach (var (name, index) in mapped.Split('|').Select((name, index) => (name, index))) Map(own, name, index);

        var option = new ProductOption { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = card.Id, Label = "Beden", NormalizedKey = "BEDEN" };
        db.ProductOptions.Add(option);
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == card.Id).OrderBy(x => x.SortOrder).ToListAsync();
        foreach (var (variant, label) in variants.Zip(sizes.Split('|')))
        {
            var optionValue = new ProductOptionValue { Id = Guid.CreateVersion7(), TenantId = tenantId, OptionId = option.Id, Label = label, NormalizedKey = label };
            db.ProductOptionValues.Add(optionValue);
            db.VariantOptionValues.Add(new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variant.Id, OptionId = option.Id, OptionValueId = optionValue.Id });
            if (held) db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = card.Id, VariantId = variant.Id, AttributeId = size.Id, ValueId = (label == "M" ? medium : own).Id, Version = 1 });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var settings = new ConfigurationBuilder().Build();
        if (check)
        {
            await db.ProductModels.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Title, new string('a', 300)));
            await db.ChannelListingProfiles.Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.TitleOverride, new string('a', 300)));
            var run = new PublicationDryRun(new Dictionary<Guid, ChannelOffer>(), new PublicationSharedReads());
            _ = platform switch
            {
                "TRENDYOL" => await new ProductPublicationComposer(db, settings, run.Shared).BuildAsync(tenantId, card.Id, connection.Id, CancellationToken.None, run: run),
                "HEPSIBURADA" => await new HepsiburadaProductPublicationComposer(db, settings, run.Shared).BuildAsync(tenantId, card.Id, connection.Id, CancellationToken.None, run: run),
                "N11" => await new N11ProductPublicationComposer(db, settings, run.Shared).BuildAsync(tenantId, card.Id, connection.Id, CancellationToken.None, run: run),
                _ => await new PazaramaProductPublicationComposer(db, settings, run.Shared).BuildAsync(tenantId, card.Id, connection.Id, CancellationToken.None, run: run)
            };
            await transaction.RollbackAsync();
            Assert.Equal([Stops, "PRODUCT_TITLE_INVALID"], run.Refusals.Select(x => x.Code).Order(StringComparer.Ordinal));
            var gap = PublicationGapCatalog.Of(run.Refusals.Single(x => x.Code == Stops), null, null);
            Assert.Equal((PublicationGapFixes.AttributeMapping, field, "Beden", (Guid?)own.Id, sizes.Split('|')[0]), (gap.Fix, gap.ExternalAttributeId, gap.AttributeName, gap.LocalValueId, gap.ValueName));
            Assert.Contains($"bu beden panelde '{panel}' değeriyle duruyor", gap.Message, StringComparison.Ordinal);
            return;
        }
        var built = platform switch
        {
            "TRENDYOL" => await new ProductPublicationComposer(db, settings).BuildAsync(tenantId, card.Id, connection.Id, CancellationToken.None),
            "HEPSIBURADA" => await new HepsiburadaProductPublicationComposer(db, settings).BuildAsync(tenantId, card.Id, connection.Id, CancellationToken.None),
            "N11" => await new N11ProductPublicationComposer(db, settings).BuildAsync(tenantId, card.Id, connection.Id, CancellationToken.None),
            _ => await new PazaramaProductPublicationComposer(db, settings).BuildAsync(tenantId, card.Id, connection.Id, CancellationToken.None)
        };
        await transaction.RollbackAsync();

        if (!built.Succeeded)
        {
            Assert.Equal(expected, built.Error!.Code);
            return;
        }
        var names = remote.ToDictionary(x => x.Value, x => x.Key);
        using var payload = JsonDocument.Parse(built.Value!.PayloadJson);
        Assert.Equal(expected, string.Join('|', variants.Select(variant => Sent(payload.RootElement, variant, field, names))));
    }

    // What the variant's item carries in the size field: the marketplace value's name, or the free text.
    private static string Sent(JsonElement payload, ProductVariant variant, string field, Dictionary<string, string> names)
    {
        var item = Objects(payload).Single(x => x.EnumerateObject().Any(property => property.Name is "merchantSku" or "stockCode" && property.Value.ToString() == variant.Sku));
        if (item.TryGetProperty(field, out var text)) return text.GetString()!;
        var sent = Assert.Single(item.GetProperty("attributes").EnumerateArray(), x => (x.TryGetProperty("attributeId", out var id) || x.TryGetProperty("id", out id)) && id.ToString() == field);
        var id = new[] { "attributeValueId", "valueId" }.Select(name => sent.TryGetProperty(name, out var value) ? value.ToString() : "").FirstOrDefault(value => value.Length > 0);
        return id is not null ? names[id] : new[] { "customAttributeValue", "customValue" }.Select(name => sent.TryGetProperty(name, out var value) ? value.ToString() : "").First(value => value.Length > 0);
    }

    private static IEnumerable<JsonElement> Objects(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().SelectMany(property => Objects(property.Value)).Prepend(element),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Objects),
        _ => []
    };
}
