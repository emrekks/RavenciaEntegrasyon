using System.IO.Compression;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Kalıcı Olarak Sil (TenantDeletionService) in a database of its own with two whole workspaces, a row of every kind in each: what is asked for,
// when it begins, and that exactly the closed workspace's rows, files and people are gone afterwards.
public sealed class TenantDeletionPostgreSqlTests : IAsyncLifetime
{
    private static readonly Guid Host = Guid.Parse("0198ff00-0000-7000-8000-00000000d001"), Leaving = Guid.Parse("0198ff00-0000-7000-8000-00000000d002");
    private readonly string database = $"mh_tenant_delete_{Guid.NewGuid():N}"[..40];
    private readonly Clock time = new(DateTimeOffset.UtcNow);
    private readonly Marketplace marketplace = new();
    private string? admin;
    private string connection = "";
    private DeletionHost host = null!;

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"))) return;
        var own = new NpgsqlConnectionStringBuilder(PostgreSqlTenantIsolationFixture.ConnectionString());
        admin = new NpgsqlConnectionStringBuilder(own.ConnectionString) { Database = "postgres", Pooling = false }.ConnectionString;
        own.Database = database;
        connection = own.ConnectionString;
        await using (var server = new NpgsqlConnection(admin))
        {
            await server.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", server);
            await create.ExecuteNonQueryAsync();
        }
        await using (var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options))
        {
            await db.Database.MigrateAsync();
            await TenantWorld.SeedAsync(db, DateTimeOffset.UtcNow, new(Host, "Kalan"));
            await HostMarker.SetAsync(db, Host);
            await TenantWorld.SeedAsync(db, DateTimeOffset.UtcNow, new(Leaving, "Giden"));
        }
        host = new DeletionHost(connection, marketplace);
    }

    public async Task DisposeAsync()
    {
        if (admin is null) return;
        host.Dispose();
        NpgsqlConnection.ClearAllPools();
        await using var server = new NpgsqlConnection(admin);
        await server.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", server);
        await drop.ExecuteNonQueryAsync();
    }

    [PostgreSqlFact]
    public async Task ExactlyTheClosedWorkspaceGoes_AndItsNameAndItsRecordStay()
    {
        await AddPeopleAsync();
        var everybody = await UsersAsync();
        var (hook, shopifyHook) = await WebhooksAsync();
        var (theirs, others) = (await FileAsync(Leaving), await FileAsync(Host));
        await CloseAsync();
        await EndRunningJobsAsync(time.GetUtcNow());
        var before = await OthersAsync();
        var service = Service();
        Assert.Equal(PlatformTenantChange.Done, await service.RequestAsync(Leaving, Host, " GidenFirma ", "Sözleşme bitti", "test", default));
        var closedAt = time.GetUtcNow();

        time.Advance(TimeSpan.FromHours(8));
        await service.AdvanceAsync(closedAt.AddHours(7), default);

        Assert.Empty(await LeftAsync());
        Assert.Equal(before, await OthersAsync());
        await using var db = NewDb();
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(row => row.Id == Leaving);
        Assert.Equal(("GidenFirma", RecordStatus.Disabled, time.GetUtcNow()), (tenant.DisplayName, tenant.Status, tenant.DeletedAt!.Value));
        // The account of the workspace alone is gone; the ones that belong elsewhere as well, or manage the installation, are not.
        Assert.Equal([Leaving], everybody.Except(await UsersAsync()));
        Assert.False(File.Exists(theirs) || Directory.Exists(Path.GetDirectoryName(theirs)));
        Assert.True(File.Exists(others));
        // The webhooks went while the stores' passwords were there; the one the marketplace would not remove is named.
        Assert.Equal([hook], marketplace.Deleted);
        Assert.Equal([shopifyHook], marketplace.Refused);
        var history = await db.AuditLogs.AsNoTracking().Where(row => row.TenantId == Leaving).OrderBy(row => row.Id).ToListAsync();
        Assert.Contains("SHOPIFY", history.Single(row => row.Action == TenantLifecycleService.WebhooksLeftAction).Reason, StringComparison.Ordinal);
        Assert.Equal(TenantLifecycleService.DeletedAction, history[^1].Action);
        Assert.Equal("Sözleşme bitti", history.Single(row => row.Action == TenantLifecycleService.DeletionRequestedAction).Reason);
        var notice = await db.PanelNotifications.AsNoTracking().SingleAsync(row => row.ClientKey == $"platform:deleted:{Leaving:N}");
        Assert.Equal(Host, notice.TenantId);

        // Over: neither the next pass, nor a taking back, nor a reopening does anything; a pass from the start again (one that broke off) ends the same.
        await service.AdvanceAsync(time.GetUtcNow(), default);
        Assert.Equal(PlatformTenantChange.BeingDeleted, await service.CancelAsync(Leaving, Host, "vazgeçtik", "test", default));
        Assert.Equal(TenantReopenResult.BeingDeleted, await ReopenAsync());
        Assert.Equal(history.Count, await db.AuditLogs.CountAsync(row => row.TenantId == Leaving));
        await db.Tenants.Where(row => row.Id == Leaving).ExecuteUpdateAsync(set => set.SetProperty(row => row.DeletedAt, (DateTimeOffset?)null));
        await service.AdvanceAsync(null, default);
        Assert.NotNull(await db.Tenants.AsNoTracking().Where(row => row.Id == Leaving).Select(row => row.DeletedAt).SingleAsync());
        Assert.Equal(before, await OthersAsync());
    }

    [PostgreSqlFact]
    public async Task ItBeginsOnlyWithABackupTakenAfterTheClosing_AndCanBeTakenBackUntilThen()
    {
        Assert.Equal(PlatformTenantChange.DeletionIsOff, await Service(on: false).RequestAsync(Leaving, Host, "GidenFirma", "deneme", "test", default));
        var service = Service();
        Assert.Equal(PlatformTenantChange.NotClosed, await service.RequestAsync(Leaving, Host, "GidenFirma", "deneme", "test", default));
        Assert.Equal(PlatformTenantChange.Own, await service.RequestAsync(Host, Leaving, "KalanFirma", "deneme", "test", default));
        Assert.Equal(PlatformTenantChange.NotFound, await service.RequestAsync(Guid.CreateVersion7(), Host, "GidenFirma", "deneme", "test", default));
        await CloseAsync();
        Assert.Equal(PlatformTenantChange.WrongName, await service.RequestAsync(Leaving, Host, "gidenfirma", "deneme", "test", default));
        Assert.Equal(PlatformTenantChange.Already, await service.CancelAsync(Leaving, Host, "yok", "test", default));
        Assert.Equal(PlatformTenantChange.Done, await service.RequestAsync(Leaving, Host, "GidenFirma", "deneme", "test", default));
        Assert.Equal(PlatformTenantChange.Already, await service.RequestAsync(Leaving, Host, "GidenFirma", "deneme", "test", default));
        var closedAt = time.GetUtcNow();
        time.Advance(TimeSpan.FromHours(30));

        // No backup known, one from before the closing, one that is too old to be the last night's, and the switch turned off meanwhile.
        foreach (var backup in new DateTimeOffset?[] { null, closedAt.AddMinutes(-1), closedAt, closedAt.AddHours(3) }) await service.AdvanceAsync(backup, default);
        await Service(on: false).AdvanceAsync(closedAt.AddHours(29), default);
        Assert.Equal((true, false), await AskedAndBegunAsync());
        // A write that began before the closing is still to record its answer.
        await using (var db = NewDb())
        {
            Assert.True(await db.IntegrationJobs.AnyAsync(job => job.TenantId == Leaving && job.Status == JobStatus.Leased));
            await service.AdvanceAsync(closedAt.AddHours(29), default);
            Assert.Equal((true, false), await AskedAndBegunAsync());
            // It has, but later than the backup began: the backup lacks it.
            await EndRunningJobsAsync(closedAt.AddHours(29).AddMinutes(1));
            await service.AdvanceAsync(closedAt.AddHours(29), default);
            Assert.Equal((true, false), await AskedAndBegunAsync());
            // One that went back to the queue instead has no end, only its event.
            var back = await db.IntegrationJobs.AsNoTracking().FirstAsync(job => job.TenantId == Leaving);
            await db.IntegrationJobs.Where(job => job.TenantId == Leaving).ExecuteUpdateAsync(set => set.SetProperty(job => job.CompletedAt, (DateTimeOffset?)null));
            JobStateMachine.Publish(db, back, closedAt.AddHours(29).AddMinutes(1));
            await db.SaveChangesAsync();
            await service.AdvanceAsync(closedAt.AddHours(29), default);
            Assert.Equal((true, false), await AskedAndBegunAsync());
            Assert.True(await db.Orders.AnyAsync(order => order.TenantId == Leaving));
        }

        Assert.Equal(TenantReopenResult.BeingDeleted, await ReopenAsync());
        Assert.Equal(PlatformTenantChange.Done, await service.CancelAsync(Leaving, Host, "Vazgeçti", "test", default));
        Assert.Equal((false, false), await AskedAndBegunAsync());
        time.Advance(TimeSpan.FromMinutes(5));
        await service.AdvanceAsync(closedAt.AddHours(29), default);
        Assert.Equal((false, false), await AskedAndBegunAsync());
        Assert.Equal(TenantReopenResult.Reopened, await ReopenAsync());

        // What an earlier deletion left on the workspace (a release that was rolled back does not know the columns) is not carried by a closing.
        await using (var db = NewDb())
            await db.Tenants.Where(row => row.Id == Leaving).ExecuteUpdateAsync(set => set.SetProperty(row => row.DeletionRequestedAt, closedAt).SetProperty(row => row.DeletionStartedAt, closedAt));
        await CloseAsync();
        Assert.Equal((false, false), await AskedAndBegunAsync());
        // Nor does it ever reach the installation's own.
        await using (var db = NewDb())
        {
            await db.Tenants.Where(row => row.Id == Host).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RecordStatus.Disabled).SetProperty(row => row.DeletionRequestedAt, closedAt).SetProperty(row => row.DeletionStartedAt, closedAt));
            await service.AdvanceAsync(time.GetUtcNow(), default);
            Assert.True(await db.Orders.AnyAsync(order => order.TenantId == Host));
        }
    }

    [PostgreSqlFact]
    public async Task AnAccountAnotherWorkspaceInvitesMeanwhileStays()
    {
        await AskAsync();
        await using var other = NewDb();
        await using var inviting = await other.Database.BeginTransactionAsync();
        other.TenantInvitations.Add(new TenantInvitation { Id = Guid.CreateVersion7(), TenantId = Host, UserId = Leaving, Role = MembershipRole.ReadOnly, Email = "davet@example.invalid", DisplayName = "Davetli", InvitedByUserId = Host, CreatedAt = DateTimeOffset.UtcNow });
        await other.SaveChangesAsync();

        var deletion = Service().AdvanceAsync(time.GetUtcNow().AddHours(-1), default);
        await using (var watch = NewDb())
            for (var turn = 0; !deletion.IsCompleted && turn < 300 && await watch.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE NOT granted").SingleAsync() == 0; turn++) await Task.Delay(100);
        Assert.False(deletion.IsCompleted);
        await inviting.CommitAsync();
        await deletion;

        Assert.Contains(Leaving, await UsersAsync());
        await using var db = NewDb();
        Assert.True(await db.TenantInvitations.AnyAsync(row => row.TenantId == Host && row.UserId == Leaving));
        Assert.NotNull(await db.Tenants.AsNoTracking().Where(row => row.Id == Leaving).Select(row => row.DeletedAt).SingleAsync());
    }

    [PostgreSqlFact]
    public async Task ItWaitsForAnArchiveOnItsWay_AndOneThatTookTooLongDoesNotEndAsAWholeOne()
    {
        await AskAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var export = scope.ServiceProvider.GetRequiredService<TenantExport>();
        Assert.Equal(PlatformTenantChange.Done, (await export.BeginAsync(Leaving, Host, "test", default)).Outcome);
        await using (var db = NewDb())
            await db.AuditLogs.Where(row => row.TenantId == Leaving && row.Action == TenantLifecycleService.ExportedAction).ExecuteUpdateAsync(set => set.SetProperty(row => row.CreatedAt, time.GetUtcNow()));
        time.Advance(TenantDeletionService.ExportTakes - TimeSpan.FromMinutes(1));
        await Service().AdvanceAsync(time.GetUtcNow(), default);
        Assert.Equal((true, false), await AskedAndBegunAsync());

        time.Advance(TimeSpan.FromMinutes(2));
        await Service().AdvanceAsync(time.GetUtcNow(), default);
        Assert.Equal((true, true), await AskedAndBegunAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => export.WriteAsync(Leaving, new MemoryStream(), default));
        Assert.Equal(PlatformTenantChange.BeingDeleted, (await export.BeginAsync(Leaving, Host, "test", default)).Outcome);
    }

    [PostgreSqlFact]
    public async Task TheWebhooksGoBeforeTheStoresPasswords()
    {
        await using var db = NewDb();
        var order = (await TenantDeletionService.InOrderAsync(db, default)).Select(table => table.Name).ToList();
        Assert.InRange(order.IndexOf(TenantTables.Webhooks), 0, order.IndexOf("integration.platform_credentials") - 1);
    }

    [PostgreSqlFact]
    public async Task ItsArchiveHoldsItsOrdersItsInvoicesAndTheirPdfs()
    {
        var content = "%PDF-1.4 fatura"u8.ToArray();
        var storage = host.Services.GetRequiredService<IPrivateFileStorage>();
        var path = await storage.SaveAsync(Leaving, "fatura.pdf", "application/pdf", new MemoryStream(content), 1024, default);
        await using (var db = NewDb())
        {
            await db.Orders.Where(row => row.TenantId == Leaving).ExecuteUpdateAsync(set => set.SetProperty(row => row.OrderNumber, "TY-1001").SetProperty(row => row.DerivedStatus, "READY_TO_SHIP").SetProperty(row => row.CustomerSnapshotJson, """{"customerFirstName":"Ayşe","customerLastName":"Deneme"}"""));
            await db.OrderLines.Where(row => row.TenantId == Leaving).ExecuteUpdateAsync(set => set.SetProperty(row => row.TitleSnapshot, "Keten Gömlek"));
            await db.Invoices.Where(row => row.TenantId == Leaving).ExecuteUpdateAsync(set => set.SetProperty(row => row.InvoiceNumber, "ABC2026000000001"));
            var document = await db.InvoiceDocuments.SingleAsync(row => row.TenantId == Leaving);
            var file = await db.FileAssets.SingleAsync(row => row.Id == document.FileAssetId);
            (file.MimeType, file.RelativePath, file.Sha256) = ("application/pdf", path, "first");
            // A document whose file is not on the disk any more is told, and does not end the archive.
            var lost = (FileAsset)db.Entry(file).CurrentValues.ToObject();
            (lost.Id, lost.RelativePath, lost.Sha256) = (Guid.CreateVersion7(), path + "x", "second");
            var second = (InvoiceDocument)db.Entry(document).CurrentValues.ToObject();
            (second.Id, second.FileAssetId, second.DocumentType, second.Sha256) = (Guid.CreateVersion7(), lost.Id, "XML", "second");
            db.AddRange(lost, second);
            await db.SaveChangesAsync();
        }
        await using var scope = host.Services.CreateAsyncScope();
        var export = scope.ServiceProvider.GetRequiredService<TenantExport>();
        Assert.Equal(PlatformTenantChange.NotClosed, (await export.BeginAsync(Leaving, Host, "test", default)).Outcome);
        await CloseAsync();
        Assert.Equal(PlatformTenantChange.Done, (await export.BeginAsync(Leaving, Host, "test", default)).Outcome);
        using var output = new MemoryStream();
        await export.WriteAsync(Leaving, output, default);

        using var archive = new ZipArchive(output);
        Assert.Equal(["Dosyası Bulunamayan Faturalar.txt", "Fatura PDF/ABC2026000000001.pdf", "Faturalar.xlsx", "Siparişler.xlsx", "Ürünler.xlsx"], archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
        Assert.Equal(content, await BytesAsync(archive.GetEntry("Fatura PDF/ABC2026000000001.pdf")!));
        foreach (var (book, cells) in new[] { ("Siparişler.xlsx", new[] { "TY-1001", "Ayşe Deneme", "Kargoya Hazır", "Keten Gömlek" }), ("Faturalar.xlsx", ["ABC2026000000001", "TY-1001", "Trendyol"]) })
        {
            using var parts = new ZipArchive(new MemoryStream(await BytesAsync(archive.GetEntry(book)!)));
            var text = "";
            foreach (var part in parts.Entries.Where(part => part.FullName.EndsWith(".xml", StringComparison.Ordinal))) text += Encoding.UTF8.GetString(await BytesAsync(part));
            Assert.All(cells, cell => Assert.Contains(cell, text, StringComparison.Ordinal));
            Assert.DoesNotContain("Kalan", text, StringComparison.Ordinal);
        }
    }

    private static async Task<byte[]> BytesAsync(ZipArchiveEntry entry)
    {
        using var copy = new MemoryStream();
        await using (var stream = await entry.OpenAsync()) await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private TenantDeletionService Service(bool on = true) => new(host.Services.GetRequiredService<IServiceScopeFactory>(), time,
        new ConfigurationBuilder().AddConfiguration(host.Services.GetRequiredService<IConfiguration>()).AddInMemoryCollection(new Dictionary<string, string?> { [TenantDeletionService.EnabledKey] = on ? "true" : "false" }).Build(),
        NullLogger<TenantDeletionService>.Instance);

    private AppDbContext NewDb() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);

    private async Task CloseAsync()
    {
        await using var scope = host.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(Leaving);
        await new TenantLifecycleService(scope.ServiceProvider.GetRequiredService<AppDbContext>(), time).CloseAsync(Leaving, Host, "Ayrıldı", "test", default);
    }

    // Closed and asked to be deleted, eight hours ago.
    private async Task AskAsync()
    {
        await CloseAsync();
        await EndRunningJobsAsync(time.GetUtcNow());
        Assert.Equal(PlatformTenantChange.Done, await Service().RequestAsync(Leaving, Host, "GidenFirma", "deneme", "test", default));
        time.Advance(TimeSpan.FromHours(8));
    }

    private async Task EndRunningJobsAsync(DateTimeOffset at)
    {
        await using var db = NewDb();
        await db.IntegrationJobs.Where(job => job.TenantId == Leaving && job.Status == JobStatus.Leased).ExecuteUpdateAsync(set => set.SetProperty(job => job.Status, JobStatus.Succeeded).SetProperty(job => job.CompletedAt, at));
    }

    private async Task<TenantReopenResult> ReopenAsync()
    {
        await using var scope = host.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(Leaving);
        return await new TenantLifecycleService(scope.ServiceProvider.GetRequiredService<AppDbContext>(), time).ReopenAsync(Leaving, Host, "Döndü", "test", default);
    }

    private async Task<(bool Asked, bool Begun)> AskedAndBegunAsync()
    {
        await using var db = NewDb();
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(row => row.Id == Leaving);
        return (tenant.DeletionRequestedAt is not null, tenant.DeletionStartedAt is not null);
    }

    // Three more people of the workspace: one who works in the host's as well, one it has invited, and one who manages the installation.
    private async Task AddPeopleAsync()
    {
        await using var db = NewDb();
        var now = DateTimeOffset.UtcNow;
        var users = Enumerable.Range(0, 3).Select(_ => PushTestData.NewUser()).ToArray();
        db.Users.AddRange(users);
        db.TenantMemberships.AddRange(users.Select(user => Member(Leaving, user.Id, now)));
        db.TenantMemberships.Add(Member(Host, users[0].Id, now));
        db.TenantInvitations.Add(new TenantInvitation { Id = Guid.CreateVersion7(), TenantId = Host, UserId = users[1].Id, Role = MembershipRole.ReadOnly, Email = "davet@example.invalid", DisplayName = "Davetli", InvitedByUserId = Host, CreatedAt = now });
        // One who was taken off the list counts as well: his acts are still in its records.
        db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = users[2].Id, CreatedAt = now, RevokedAt = now });
        await db.SaveChangesAsync();
    }

    private async Task<List<Guid>> UsersAsync()
    {
        await using var db = NewDb();
        return await db.Users.AsNoTracking().Select(user => user.Id).ToListAsync();
    }

    private static TenantMembership Member(Guid tenant, Guid user, DateTimeOffset now) => new() { Id = Guid.CreateVersion7(), TenantId = tenant, UserId = user, Role = MembershipRole.Owner, CreatedAt = now, UpdatedAt = now };

    private async Task<(string Trendyol, string Shopify)> WebhooksAsync()
    {
        await using var db = NewDb();
        var first = await db.WebhookSubscriptions.SingleAsync(row => row.TenantId == Leaving);
        first.ExternalSubscriptionId = "hook-trendyol";
        var shopify = await db.PlatformConnections.Where(row => row.TenantId == Leaving && row.PlatformCode == PlatformCodes.Shopify).Select(row => row.Id).SingleAsync();
        var second = (WebhookSubscription)db.Entry(first).CurrentValues.ToObject();
        (second.Id, second.ConnectionId, second.RouteTokenHash, second.ExternalSubscriptionId) = (Guid.CreateVersion7(), shopify, "other", "hook-shopify");
        db.WebhookSubscriptions.Add(second);
        await db.SaveChangesAsync();
        return ("hook-trendyol", "hook-shopify");
    }

    private async Task<string> FileAsync(Guid tenant)
    {
        var storage = host.Services.GetRequiredService<IPrivateFileStorage>();
        var path = await storage.SaveAsync(tenant, "fatura.pdf", "application/pdf", new MemoryStream([1, 2, 3]), 10, default);
        return Path.Combine(host.Services.GetRequiredService<IConfiguration>()["Storage:Root"]!, path);
    }

    // An archive a one-off step of a release left is on the live database alone.
    private static async Task<List<TenantTables.Table>> TablesAsync(NpgsqlConnection server)
    {
        var there = new List<TenantTables.Table>();
        foreach (var table in TenantTables.All)
        {
            await using var command = new NpgsqlCommand($"SELECT to_regclass('{table.Name}') IS NOT NULL", server);
            if ((bool)(await command.ExecuteScalarAsync())!) there.Add(table);
        }
        return there;
    }

    // The tables that still hold a row of the workspace, beside its own row and its record.
    private async Task<List<string>> LeftAsync()
    {
        await using var server = new NpgsqlConnection(connection);
        await server.OpenAsync();
        var left = new List<string>();
        foreach (var table in (await TablesAsync(server)).Where(table => table.Key is "tenant" or "connection" or "job" && table.Name != TenantTables.AuditLogs))
        {
            await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table.Name} WHERE {string.Format(null, TenantDeletionService.RowsOf(table), $"'{Leaving}'::uuid")}", server);
            if ((long)(await command.ExecuteScalarAsync())! > 0) left.Add(table.Name);
        }
        return left;
    }

    // Every table's rows that are not the workspace's, as one digest each. Not the host's bell, which is told of the deletion.
    private async Task<Dictionary<string, string>> OthersAsync()
    {
        await using var server = new NpgsqlConnection(connection);
        await server.OpenAsync();
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var table in (await TablesAsync(server)).Where(table => table.Name != "ops.panel_notifications"))
        {
            var theirs = table switch
            {
                { Name: "iam.tenants" or "iam.users" } => "row_data.\"Id\" = {0}",
                { Key: "tenant" or "connection" or "job" } => TenantDeletionService.RowsOf(table),
                { Key: "user" } => "row_data.\"UserId\" = {0}",
                _ => "false"
            };
            await using var command = new NpgsqlCommand($"SELECT count(*) || ':' || coalesce(md5(string_agg(row_data::text, '|' ORDER BY row_data::text)), '') FROM {table.Name} row_data WHERE ({string.Format(null, theirs, $"'{Leaving}'::uuid")}) IS NOT TRUE", server);
            digests[table.Name] = (string)(await command.ExecuteScalarAsync())!;
        }
        return digests;
    }

    private sealed class DeletionHost(string connectionString, Marketplace marketplace) : ApiTestHost(connectionString)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IWebhookRegistrationPort>();
                services.AddScoped<IWebhookRegistrationPort>(provider => new Registrations(marketplace, provider.GetRequiredService<AppDbContext>()));
            });
        }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start.AddTicks(-(start.Ticks % TimeSpan.TicksPerSecond));
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class Marketplace
    {
        public List<string> Deleted { get; } = [];
        public List<string> Refused { get; } = [];
    }

    // As the adapters: the workspace's lock is asked, and a passive store is read as the write found it. Shopify does not answer.
    private sealed class Registrations(Marketplace marketplace, AppDbContext db) : IWebhookRegistrationPort
    {
        public async Task<AdapterResult<bool>> DeleteWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken)
        {
            await TenantGate.EnsureOpenAsync(db, context.TenantId, cancellationToken);
            var store = TenantGate.AsTheWriteFoundIt(db, await db.PlatformConnections.AsNoTracking().SingleAsync(row => row.TenantId == context.TenantId && row.Id == context.ConnectionId, cancellationToken));
            Assert.Equal(ConnectionStatus.Active, store!.Status);
            if (store.PlatformCode == PlatformCodes.Shopify)
            {
                marketplace.Refused.Add(externalId);
                return AdapterResult<bool>.Failure(new(AdapterErrorClass.TransientNetwork, "TEST_REFUSED", "Pazaryeri yanıt vermedi.", 503, null, null));
            }
            marketplace.Deleted.Add(externalId);
            return AdapterResult<bool>.Success(true);
        }

        public Task<AdapterResult<IReadOnlyList<RemoteWebhook>>> ListWebhooksAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<string>> CreateWebhookAsync(AdapterContext context, string url, string username, string password, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> ActivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
