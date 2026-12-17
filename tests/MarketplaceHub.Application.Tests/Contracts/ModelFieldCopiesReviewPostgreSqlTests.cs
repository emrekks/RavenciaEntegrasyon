using System.Data.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// KATALOG-14 D5 step B2b, review of 27 Nov 2026: the editor's after-commit model write puts back no value another save
// wrote (1) and a save that fails after the copy columns were held back is applied by a retry in the same context (2).
[Collection("postgres-integration")]
public sealed class ModelFieldCopiesReviewPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private CatalogService Service(AppDbContext db) => CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));

    // 1: the editor saves the model's fields (FamilySharedFields); right after its commit another session (Toplu Değer Ata on
    // another colour) gives the model warranty 6; the editor's after-commit write keeps it. Before the fix it wrote every
    // field from the card as the editor had loaded it, so the warranty went back to 24.
    [PostgreSqlFact]
    public async Task TheEditorsAfterCommitWrite_PutsBackNoValueAnotherSaveWrote()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var other = new AfterFirstCommit(async () =>
        {
            await using var db = fixture.CreateContext();
            var bulk = await Service(db).BulkSetFieldAsync(seeded.Tenant.Id, new BulkProductFieldCommand([seeded.Cards[1].Id], BulkProductFields.WarrantyMonths, "6", Overwrite: true), CancellationToken.None);
            Assert.True(bulk.Succeeded, bulk.Error?.Message);
        });
        await using (var editor = fixture.CreateContextWith(other))
        {
            var shown = (await Service(editor).GetProductAsync(seeded.Tenant.Id, seeded.Cards[0].Id, CancellationToken.None)).Value!;
            editor.ChangeTracker.Clear();
            other.Armed = true;
            var saved = await Service(editor).UpdateProductAsync(seeded.Tenant.Id, shown.Id, shown.Version, new UpdateProductCommand(shown.Title, "Editörün açıklaması", shown.BrandId, shown.CategoryId,
                WarrantyMonths: shown.WarrantyMonths, VatRate: shown.VatRate, VatInclusion: shown.VatInclusion, DeliveryDays: shown.DeliveryDays, FamilySharedFields: ProductFamilySharedFields.All), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
            Assert.True(other.Ran);
        }
        await using var check = fixture.CreateContext();
        var model = await check.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seeded.Tenant.Id);
        Assert.Equal(("Editörün açıklaması", (int?)6), (model.Description, model.WarrantyMonths));
        Assert.NotNull(model.FieldsSavedAt);
    }

    // 2: a save that fails after EF held back the copy columns (here the model write) is applied by a retry in the same
    // context. Before the fix the retry saw no change and the owner's description was lost.
    [PostgreSqlFact]
    public async Task AFailedSave_IsAppliedByARetryInTheSameContext()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var failing = new FailOnce(sql => sql.Contains("UPDATE catalog.product_models", StringComparison.Ordinal) && sql.Contains("\"Description\"", StringComparison.Ordinal));
        await using var db = fixture.CreateContextWith(failing);
        var card = await db.Products.SingleAsync(x => x.Id == seeded.Cards[0].Id);
        db.GiveModelDescription(card, "Yeniden denenen açıklama");
        card.Version++;
        failing.Armed = true;
        await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
        Assert.True(failing.Failed);
        await db.SaveChangesAsync();
        await using var check = fixture.CreateContext();
        Assert.Equal("Yeniden denenen açıklama", (await check.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seeded.Tenant.Id)).Description);
        Assert.All(await EffectiveCatalog.Products(check).Where(x => x.TenantId == seeded.Tenant.Id).ToListAsync(), x => Assert.Equal("Yeniden denenen açıklama", x.Description));
    }

    // 3 (KATALOG-14 D5 step C): an editor save gives its card's model only the fields it changes. Another save of the model
    // writes the warranty after the editor read the model's values but before its save locks the
    // model rows; the editor changes only the description, so the model keeps the other save's warranty. A save that gave
    // every field of its form would put the warranty it read (24) back.
    [PostgreSqlFact]
    public async Task AnEditorSave_GivesOnlyWhatItChanges_AndKeepsAFieldAnotherSaveWroteMeanwhile()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var other = new BeforeModelLock(async () =>
        {
            await using var db = fixture.CreateContext();
            await db.ProductModels.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.WarrantyMonths, 6).SetProperty(x => x.Version, x => x.Version + 1));
        });
        await using (var editor = fixture.CreateContextWith(other))
        {
            var shown = (await Service(editor).GetProductAsync(seeded.Tenant.Id, seeded.Cards[0].Id, CancellationToken.None)).Value!;
            Assert.Equal(24, shown.WarrantyMonths);
            editor.ChangeTracker.Clear();
            other.Armed = true;
            var saved = await Service(editor).UpdateProductAsync(seeded.Tenant.Id, shown.Id, shown.Version, new UpdateProductCommand(shown.Title, "Editörün açıklaması", shown.BrandId, shown.CategoryId,
                WarrantyMonths: shown.WarrantyMonths, VatRate: shown.VatRate, VatInclusion: shown.VatInclusion, DeliveryDays: shown.DeliveryDays), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
            Assert.True(other.Ran);
        }
        await using var check = fixture.CreateContext();
        var model = await check.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seeded.Tenant.Id);
        Assert.Equal(("Editörün açıklaması", (int?)6), (model.Description, model.WarrantyMonths));
    }

    // Runs the action once, right before the save locks the model rows (ProductModelLinkCapture.LockPendingModelsAsync).
    private sealed class BeforeModelLock(Func<Task> action) : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Armed && !Ran && command.CommandText.Contains("catalog.product_models", StringComparison.Ordinal) && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
            {
                Ran = true;
                await action();
            }
            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class AfterFirstCommit(Func<Task> action) : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public bool Ran { get; private set; }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Armed && !Ran)
            {
                Ran = true;
                await action();
            }
            await base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    private sealed class FailOnce(Func<string, bool> matches) : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public bool Failed { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && !Failed && matches(command.CommandText))
            {
                Failed = true;
                throw new InvalidOperationException("Test: the model write failed once.");
            }
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
