using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// RestoreVariantOptionLinks on PostgreSQL: a variant whose colour and size links an old save deleted gets them back from its own
// signature, only the missing ones and only where its card has exactly that option and value; every doubtful variant stays as it is,
// a second run adds nothing, and nothing but the links and the audit log is written. The database of the fixture was migrated from
// empty, so the step has already run on no rows at all.
[Collection("postgres-integration")]
public sealed class RestoreVariantOptionLinksPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string AuditAction = "VARIANT_OPTION_LINKS_RESTORED";

    [PostgreSqlFact]
    public async Task Adds_only_the_missing_links_a_signature_names_beyond_doubt()
    {
        await using var seed = fixture.CreateContext();
        var card = new Card(seed, fixture.Now, "Renk", "Mavi", "Bordo", "Siyah - Beyaz", "Beden", "M", "XL", "34\"", "s", "S");
        var otherTenant = new Card(seed, fixture.Now, "Renk", "Haki", "Beden", "5XL");
        var colourAttribute = card.Attribute("Renk", "Mavi", "Bordo");

        var both = card.Variant("Renk: Mavi | Beden: M");
        var noAttribute = card.Variant("Renk: Siyah - Beyaz | Beden: XL");
        var sizeOnly = card.Variant("Renk: Bordo | Beden: XL", ("Renk", "Bordo"));
        var whole = card.Variant("Renk: Mavi | Beden: XL", ("Renk", "Mavi"), ("Beden", "XL"));
        var agreeing = card.Variant("Renk: Bordo | Beden: M");
        card.Assign(agreeing, colourAttribute, "Bordo");

        var inchLost = card.Variant("Renk: Mavi | Beden: 34");
        var twoSpellings = card.Variant("Renk: Mavi | Beden: S");
        var otherCase = card.Variant("Renk: mavi | Beden: M");
        var valueOfAnotherTenant = card.Variant("Renk: Haki | Beden: M");
        var unreadable = card.Variant("Mavi / M");
        var oldForm = card.Variant("RENK=MAVI|BEDEN=M");
        var halfUnreadable = card.Variant("Renk: Mavi | M");
        var optionTwice = card.Variant("Renk: Mavi | Renk: Bordo");
        var linkSaysOther = card.Variant("Renk: Mavi | Beden: M", ("Renk", "Bordo"));
        var attributeSaysOther = card.Variant("Renk: Mavi | Beden: M");
        card.Assign(attributeSaysOther, colourAttribute, "Bordo");
        await seed.SaveChangesAsync();

        try
        {
            var before = await UntouchedAsync(card.TenantId);
            var linksBefore = await LinksAsync(card.TenantId);

            // Twice in one transaction, as a migration runs, then once more on its own.
            await using (var db = fixture.CreateContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await RunAsync(db);
                await RunAsync(db);
                await transaction.CommitAsync();
            }
            var linksAfter = await LinksAsync(card.TenantId);
            await using (var db = fixture.CreateContext()) await RunAsync(db);

            string Of(ProductVariant variant) => string.Join(", ", linksAfter.Values.Where(x => x.VariantId == variant.Id).Select(card.Name).Order(StringComparer.Ordinal));
            Assert.Equal("Beden=M, Renk=Mavi", Of(both));
            Assert.Equal("Beden=XL, Renk=Siyah - Beyaz", Of(noAttribute));
            Assert.Equal("Beden=XL, Renk=Bordo", Of(sizeOnly));
            Assert.Equal("Beden=XL, Renk=Mavi", Of(whole));
            Assert.Equal("Beden=M, Renk=Bordo", Of(agreeing));
            Assert.All(new[] { inchLost, twoSpellings, otherCase, valueOfAnotherTenant, unreadable, oldForm, halfUnreadable, optionTwice, attributeSaysOther }, variant => Assert.Equal("", Of(variant)));
            Assert.Equal("Renk=Bordo", Of(linkSaysOther));

            // The links that were there are the same rows, and a third run adds none.
            Assert.All(linksBefore, link => Assert.Equal(link.Value, linksAfter[link.Key]));
            Assert.Equal(linksAfter, await LinksAsync(card.TenantId));
            // Variants, cards, options, attributes, jobs and events are as they were (UpdatedAt and Version too).
            Assert.Equal(before, await UntouchedAsync(card.TenantId));

            await using var check = fixture.CreateContext();
            var audits = await check.AuditLogs.AsNoTracking().Where(x => x.TenantId == card.TenantId && x.Action == AuditAction).ToListAsync();
            Assert.Equal(new[] { both, noAttribute, sizeOnly, agreeing }.Select(x => x.Id.ToString()).Order(), audits.Select(x => x.TargetId).Order());
            Assert.Contains("(1 bağ)", audits.Single(x => x.TargetId == sizeOnly.Id.ToString()).Reason, StringComparison.Ordinal);
            Assert.Contains("(2 bağ)", audits.Single(x => x.TargetId == both.Id.ToString()).Reason, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var tenantId in new[] { card.TenantId, otherTenant.TenantId }) await DeleteAsync(tenantId);
        }
    }

    [Fact]
    public void The_way_back_changes_nothing() => Assert.Empty(new RestoreVariantOptionLinks().DownOperations);

    private static async Task RunAsync(AppDbContext db)
    {
        foreach (var operation in new RestoreVariantOptionLinks().UpOperations) await db.Database.ExecuteSqlRawAsync(Assert.IsType<SqlOperation>(operation).Sql);
    }

    private sealed record Link(Guid VariantId, Guid OptionId, Guid OptionValueId);

    private async Task<Dictionary<Guid, Link>> LinksAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.VariantOptionValues.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.Id, x => new Link(x.VariantId, x.OptionId, x.OptionValueId));
    }

    private async Task<string> UntouchedAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return JsonSerializer.Serialize(new
        {
            Variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).ToListAsync(),
            Cards = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).ToListAsync(),
            Options = await db.ProductOptions.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).ToListAsync(),
            Values = await db.ProductOptionValues.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).ToListAsync(),
            Attributes = await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).ToListAsync(),
            Jobs = await db.IntegrationJobs.CountAsync(x => x.TenantId == tenantId),
            Events = await db.IntegrationOutboxEvents.CountAsync(x => x.TenantId == tenantId),
        });
    }

    private async Task DeleteAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.AuditLogs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.VariantOptionValues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductOptionValues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductOptions.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductAttributeAssignments.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AttributeValues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AttributeDefinitions.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductVariants.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Products.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    // One tenant with one card; names lists the options (Renk, Beden), each followed by its values.
    private sealed class Card
    {
        private readonly AppDbContext db;
        private readonly DateTimeOffset now;
        private readonly Guid productId = Guid.CreateVersion7();
        private readonly Dictionary<string, Guid> options = [];
        private readonly Dictionary<(string Option, string Value), Guid> values = [];
        private readonly Dictionary<(Guid Attribute, string Value), Guid> attributeValues = [];
        private int variants;

        public Card(AppDbContext db, DateTimeOffset now, params string[] names)
        {
            (this.db, this.now) = (db, now);
            db.Tenants.Add(new Tenant { Id = TenantId, Code = $"option-links-{TenantId:N}", DisplayName = "option-links", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
            db.Products.Add(new Product { Id = productId, TenantId = TenantId, Title = "Bluz", Description = "Bluz", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 7 });
            var option = "";
            foreach (var name in names)
            {
                if (name is "Renk" or "Beden")
                {
                    option = name;
                    db.ProductOptions.Add(new ProductOption { Id = options[name] = Guid.CreateVersion7(), TenantId = TenantId, ProductId = productId, Label = name, NormalizedKey = name.ToUpperInvariant() });
                }
                // The key as an old row may hold it, so S and s stand side by side.
                else db.ProductOptionValues.Add(new ProductOptionValue { Id = values[(option, name)] = Guid.CreateVersion7(), TenantId = TenantId, OptionId = options[option], Label = name, NormalizedKey = name });
            }
        }

        public Guid TenantId { get; } = Guid.CreateVersion7();

        public ProductVariant Variant(string signature, params (string Option, string Value)[] links)
        {
            var code = $"OPT-{++variants}";
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = TenantId, ProductId = productId, Sku = code, SkuNormalized = code, OptionSignature = signature, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 3 };
            db.ProductVariants.Add(variant);
            foreach (var (option, value) in links)
                db.VariantOptionValues.Add(new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = TenantId, VariantId = variant.Id, OptionId = options[option], OptionValueId = values[(option, value)] });
            return variant;
        }

        public Guid Attribute(string name, params string[] names)
        {
            var id = Guid.CreateVersion7();
            db.AttributeDefinitions.Add(new AttributeDefinition { Id = id, TenantId = TenantId, Code = $"attr-{id:N}", Name = name, DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now });
            foreach (var value in names)
                db.AttributeValues.Add(new AttributeValue { Id = attributeValues[(id, value)] = Guid.CreateVersion7(), TenantId = TenantId, AttributeId = id, Value = value, NormalizedValue = value });
            return id;
        }

        public void Assign(ProductVariant variant, Guid attribute, string value) =>
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = TenantId, ProductId = productId, VariantId = variant.Id, AttributeId = attribute, ValueId = attributeValues[(attribute, value)], Version = 1 });

        public string Name(Link link) => string.Join("", values.Where(x => x.Value == link.OptionValueId && options[x.Key.Option] == link.OptionId).Select(x => $"{x.Key.Option}={x.Key.Value}"));
    }
}
