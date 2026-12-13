using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// İşlem Takibi reads two rows by an id that the database does not tie to the tenant: a job's ConnectionId (no foreign key) and a
// variant option assignment's OptionId (no foreign key). A job of tenant A that names tenant B's connection, and an assignment of
// tenant A that names tenant B's option, show nothing of B (13 Dec 2026: both reads had no tenant condition of their own).
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task JobDetail_ShowsNeitherTheMarketplaceOfAForeignConnection_NorTheLabelOfAForeignOption()
    {
        var tenant = NewTenant("job-foreign-rows");
        var other = NewTenant("job-foreign-rows-other");
        var foreignConnection = NewQuestionConnection(other);
        foreignConnection.PlatformCode = "PTTAVM";
        var now = fixture.Now;
        Product NewProduct(Guid tenantId) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "Kazak", Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var product = NewProduct(tenant.Id);
        var foreignProduct = NewProduct(other.Id);
        var variant = new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProductId = product.Id,
            Sku = "FOREIGN-ROWS-1",
            SkuNormalized = "FOREIGN-ROWS-1",
            Barcode = "FOREIGN-ROWS-1",
            BarcodeNormalized = "FOREIGN-ROWS-1",
            OptionSignature = "-",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        ProductOption Option(Guid tenantId, Guid productId, string label, int sortOrder) =>
            new() { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = productId, Label = label, NormalizedKey = label.ToUpperInvariant(), SortOrder = sortOrder };
        var colour = Option(tenant.Id, product.Id, "Renk", 0);
        var size = Option(tenant.Id, product.Id, "Beden", 1);
        var foreignOption = Option(other.Id, foreignProduct.Id, "Yabanci", 2);
        ProductOptionValue Value(ProductOption option, string label) =>
            new() { Id = Guid.CreateVersion7(), TenantId = option.TenantId, OptionId = option.Id, Label = label, NormalizedKey = label.ToUpperInvariant() };
        var red = Value(colour, "Kırmızı");
        var large = Value(size, "L");
        var job = NewJob(tenant.Id);
        job.JobType = MarketplaceJobTypes.ProductUpdate;
        job.ConnectionId = foreignConnection.Id;
        job.PayloadJson = $$"""{"productId":"{{product.Id:D}}"}""";
        job.Status = JobStatus.Succeeded;
        job.Stamped();

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.AddRange(tenant, other);
            setup.PlatformConnections.Add(foreignConnection);
            setup.Products.AddRange(product, foreignProduct);
            setup.ProductVariants.Add(variant);
            setup.ProductOptions.AddRange(colour, size, foreignOption);
            setup.ProductOptionValues.AddRange(red, large);
            setup.VariantOptionValues.AddRange(
                new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, OptionId = colour.Id, OptionValueId = red.Id },
                // The tenant's own value under another tenant's option id (no foreign key holds OptionId to the tenant).
                new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, OptionId = foreignOption.Id, OptionValueId = large.Id });
            setup.IntegrationJobs.Add(job);
            setup.JobVariantResults.Add(new JobVariantResult { Id = Guid.CreateVersion7(), TenantId = tenant.Id, JobId = job.Id, VariantId = variant.Id, Barcode = "FOREIGN-ROWS-1", Status = JobVariantResultPolicy.Sent, RecordedAt = now });
            await setup.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var service = new JobOperationsService(db, fixture.TimeProvider);
        var detail = (await service.GetAsync(tenant.Id, job.Id, CancellationToken.None)).Value!;
        var listed = Assert.Single(await service.ListAsync(tenant.Id, new JobListQuery(), CancellationToken.None), x => x.Id == job.Id);

        // The marketplace comes from the job type alone, as for a job without a connection, never from B's connection.
        Assert.Equal(JobOperationsService.Marketplace(job.JobType), detail.Job.Marketplace);
        Assert.Equal(JobOperationsService.Marketplace(job.JobType), listed.Marketplace);
        Assert.NotEqual(JobOperationsService.Marketplace(job.JobType, "PTTAVM"), listed.Marketplace);
        // The variant's own option shows; the assignment under B's option shows nothing of B.
        var options = Assert.Single(detail.VariantResults!.Items).Options;
        Assert.NotNull(options);
        Assert.Contains("Kırmızı", options, StringComparison.Ordinal);
        Assert.DoesNotContain("Yabanci", options, StringComparison.Ordinal);
    }
}
