using System.Security.Cryptography;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Alerts;
using MarketplaceHub.Infrastructure.Backups;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The host's 15-minute WAL deltas (wal-archive.sh delta) as it publishes them: offsite-extra/wal-delta/<time>-<first>-<last>.tar.age,
// SHA256SUMS over every *.age file and .verified written last.
internal static class WalDeltaHost
{
    public static string Directory(TempBackupRoot root) => Path.Combine(root.Path, BackupSetDirectory.ExtraFolder, WalDeltaRules.PartName);

    public static string Name(int hour, int minute, int first, int last) => $"20261212T{hour:00}{minute:00}00Z-0000000100000000{first:X8}-0000000100000000{last:X8}.tar.age";

    public static byte[] Age(string body) => [.. "age-encryption.org/v1\n-> X25519 stub\n"u8.ToArray(), .. System.Text.Encoding.UTF8.GetBytes(body)];

    // Adds files (and removes the named ones) the way extra_publish_increment does; sums: a different checksum for a file.
    public static void Publish(TempBackupRoot root, (string Name, byte[] Content)[] files, string[]? drop = null, Dictionary<string, string>? sums = null)
    {
        var directory = Directory(root);
        System.IO.Directory.CreateDirectory(directory);
        File.Delete(Path.Combine(directory, BackupSetDirectory.VerifiedMarker));
        foreach (var name in drop ?? []) File.Delete(Path.Combine(directory, name));
        foreach (var (name, content) in files) File.WriteAllBytes(Path.Combine(directory, name), content);
        var lines = System.IO.Directory.EnumerateFiles(directory, "*.age").Select(Path.GetFileName).Order(StringComparer.Ordinal)
            .Select(name => $"{(sums?.GetValueOrDefault(name!) ?? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, name!)))))}  {name}");
        File.WriteAllLines(Path.Combine(directory, "SHA256SUMS"), lines);
        File.WriteAllText(Path.Combine(directory, ".last-shipped"), "000000010000000000000099\n");
        File.WriteAllText(Path.Combine(directory, BackupSetDirectory.VerifiedMarker), "2026-12-12T09:07:00Z\n");
    }
}

public sealed class WalDeltaRulesTests
{
    [Theory]
    [InlineData("20261212T090700Z-000000010000000000000012-000000010000000000000015.tar.age")]
    [InlineData("20261212T090700Z-000000010000000000000012-000000010000000000000012.tar.age")]
    public void ContractNamesAreDeltas(string name) => Assert.True(WalDeltaRules.IsDeltaName(name));

    // Retention deletes only names of this shape: everything else in the owner's Drive is never a delta.
    [Theory]
    [InlineData("20261212T085900Z.tar.age")]
    [InlineData("wal-archive.tar.age")]
    [InlineData("SHA256SUMS")]
    [InlineData(".verified")]
    [InlineData("media-archive__0123456789abcdef0123456789abcdef__0123456789abcdef0123456789abcdef-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef.jpg.age")]
    [InlineData("20261212T090700Z-000000010000000000000012-000000010000000000000015.tar")]
    [InlineData("20261212T090700Z-000000010000000000000012-000000010000000000000015.tar.age.incoming")]
    [InlineData(".20261212T090700Z-000000010000000000000012-000000010000000000000015.tar.age.incoming")]
    [InlineData("20261212T090700Z-000000010000000000000012-000000010000000000000015.tar.age\n")]
    [InlineData("20261212T090700Z-00000001000000000000001a-000000010000000000000015.tar.age")]
    [InlineData("20261212T090700Z-000000010000000000000015-000000010000000000000012.tar.age")]
    [InlineData("20261312T090700Z-000000010000000000000012-000000010000000000000015.tar.age")]
    [InlineData("x20261212T090700Z-000000010000000000000012-000000010000000000000015.tar.age")]
    [InlineData("20261212T090700Z-000000010000000000000012-000000010000000000000015 (1).tar.age")]
    [InlineData("../20261212T090700Z-000000010000000000000012-000000010000000000000015.tar.age")]
    public void AnythingElseIsNoDelta(string name) => Assert.False(WalDeltaRules.IsDeltaName(name));

    [Theory]
    [InlineData("2026-12-12T09:09:59Z", "2026-12-12T08:55:00Z")]
    [InlineData("2026-12-12T09:10:00Z", "2026-12-12T09:10:00Z")]
    [InlineData("2026-12-12T09:24:59Z", "2026-12-12T09:10:00Z")]
    [InlineData("2026-12-12T09:25:00Z", "2026-12-12T09:25:00Z")]
    [InlineData("2026-12-12T00:05:00Z", "2026-12-11T23:55:00Z")]
    public void TurnsStartThreeMinutesAfterTheHostTimer(string now, string turn) =>
        Assert.Equal(DateTimeOffset.Parse(turn, System.Globalization.CultureInfo.InvariantCulture), WalDeltaRules.TurnOf(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void RetentionTakesOnlyOldDeltaNamesThisCopierSent()
    {
        var gone = WalDeltaHost.Name(8, 7, 0x10, 0x12);
        var later = WalDeltaHost.Name(9, 7, 0x13, 0x14);
        var foreign = WalDeltaHost.Name(7, 7, 0x0E, 0x0F);
        var kept = WalDeltaHost.Name(9, 22, 0x15, 0x15);
        var at = new DateTimeOffset(2026, 12, 12, 10, 10, 0, TimeSpan.Zero);
        var previous = new Dictionary<string, DateTimeOffset> { [gone] = at.AddHours(-1), [kept] = at.AddHours(-2) };
        var tombstones = WalDeltaRules.Tombstones(previous, [gone, later, foreign, kept, "notes.txt"], new HashSet<string> { kept }, at);
        Assert.Equal([foreign, gone, later], tombstones.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(at.AddHours(-1), tombstones[gone]);
        Assert.Equal(at, tombstones[later]);
        var sent = new Dictionary<string, OffsiteBackupSettingsService.WalDeltaSent> { [gone] = new(), [later] = new(), [kept] = new() };
        Assert.Empty(WalDeltaRules.Deletable(tombstones, sent, null));
        Assert.Equal([gone], WalDeltaRules.Deletable(tombstones, sent, at));
        Assert.Equal([gone, later], WalDeltaRules.Deletable(tombstones, sent, at.AddSeconds(1)));
        Assert.Empty(WalDeltaRules.Deletable(new Dictionary<string, DateTimeOffset> { ["notes.txt"] = at.AddDays(-9) }, new Dictionary<string, OffsiteBackupSettingsService.WalDeltaSent> { ["notes.txt"] = new() }, at));
    }

    [Fact]
    public void AFolderBeingPublishedIsNotRead()
    {
        using var root = new TempBackupRoot();
        Assert.Null(WalDeltaHostFolder.Read(WalDeltaHost.Directory(root)));
        var name = WalDeltaHost.Name(9, 7, 0x12, 0x15);
        WalDeltaHost.Publish(root, [(name, WalDeltaHost.Age("delta"))]);
        File.WriteAllText(Path.Combine(WalDeltaHost.Directory(root), WalDeltaHost.Name(9, 22, 0x16, 0x16)), "not listed yet");
        var folder = WalDeltaHostFolder.Read(WalDeltaHost.Directory(root))!;
        Assert.Equal([name], folder.Files.Select(file => file.Name));
        Assert.Equal(2, folder.Names.Count);
        File.Delete(Path.Combine(WalDeltaHost.Directory(root), BackupSetDirectory.VerifiedMarker));
        Assert.Null(WalDeltaHostFolder.Read(WalDeltaHost.Directory(root)));
    }

    // Switched off (the default), the loop returns before anything: no scope, no database, no Drive.
    [Theory]
    [InlineData(null, null)]
    [InlineData("false", null)]
    [InlineData("true", "false")]
    public async Task SwitchedOffTheLoopMakesNoCall(string? walDelta, string? offsite)
    {
        var values = new Dictionary<string, string?>();
        if (walDelta is not null) values[OffsiteWalDeltaWorkerService.EnabledKey] = walDelta;
        if (offsite is not null) values["OffsiteBackup:Enabled"] = offsite;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var scopes = new CountingScopeFactory();
        using var service = new OffsiteWalDeltaWorkerService(scopes, configuration, TimeProvider.System, NullLogger<OffsiteWalDeltaWorkerService>.Instance);
        await service.StartAsync(CancellationToken.None);
        // The loop ends by itself (it does not wait for a stop).
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(service.ExecuteTask.IsCompletedSuccessfully);
        await service.StopAsync(CancellationToken.None);
        Assert.Equal(0, scopes.Created);
        Assert.False(OffsiteWalDeltaWorkerService.IsEnabled(configuration));
    }

    [Fact]
    public void TheSwitchIsOnOnlyWhenSet() =>
        Assert.True(OffsiteWalDeltaWorkerService.IsEnabled(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [OffsiteWalDeltaWorkerService.EnabledKey] = "true" }).Build()));

    private sealed class CountingScopeFactory : IServiceScopeFactory
    {
        public int Created { get; private set; }
        public IServiceScope CreateScope() { Created++; throw new InvalidOperationException("no scope expected"); }
    }
}

[Collection("postgres-integration")]
public sealed class OffsiteWalDeltaPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string ClientId = "123456789-abcdefghijklmnop.apps.googleusercontent.com";
    private const string ClientSecret = "GOCSPX-test-secret-0001";
    private const string RedirectUri = "https://panel.example.invalid/settings/google-drive-callback";
    private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();

    [PostgreSqlFact]
    public async Task Copier_SendsEachDeltaOnceByteForByte_SkipsAFolderBeingPublished_NeverSendsAMismatch()
    {
        await using var db = fixture.CreateContext();
        var (service, google, clock, tenantId) = await ConnectedAsync(db);
        using var root = new TempBackupRoot();
        var copier = Copier(service, google, root, clock);

        // Nothing published yet (the host flag is off): no Drive call at all.
        var calls = google.Calls;
        Assert.Equal(WalDeltaRunResult.NotPublished, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal(calls, google.Calls);

        var first = WalDeltaHost.Name(9, 7, 0x12, 0x15);
        var second = WalDeltaHost.Name(9, 22, 0x16, 0x16);
        WalDeltaHost.Publish(root, [(first, WalDeltaHost.Age("delta one")), (second, WalDeltaHost.Age("delta two"))]);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        var folder = google.ChildFolders[WalDeltaRules.DriveFolderName];
        Assert.Equal([first, second], google.ChildFiles[folder].Keys.Order(StringComparer.Ordinal));
        Assert.Equal(File.ReadAllBytes(Path.Combine(WalDeltaHost.Directory(root), first)), google.Uploaded[first]);
        Assert.DoesNotContain(google.Uploaded.Keys, name => name is "SHA256SUMS" or ".verified" or ".last-shipped");
        // The set copies' folder holds no delta.
        Assert.DoesNotContain(google.Files.Keys, WalDeltaRules.IsDeltaName);
        var state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Equal((clock.Now, (string?)null, 2), (state.WalDeltaLastSuccessAt, state.WalDeltaLastError, state.WalDeltaOnDrive));
        Assert.Equal([first, second], state.WalDeltaSent!.Keys.Order(StringComparer.Ordinal));

        // The next turn sends nothing again.
        clock.Now = clock.Now.AddMinutes(15);
        var uploads = google.Uploaded.Count;
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal(uploads, google.Uploaded.Count);

        // The host is publishing (.verified removed): the turn is skipped without a Drive call and without an error.
        File.Delete(Path.Combine(WalDeltaHost.Directory(root), BackupSetDirectory.VerifiedMarker));
        calls = google.Calls;
        Assert.Equal(WalDeltaRunResult.NotPublished, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal(calls, google.Calls);
        Assert.Null((await service.LoadAsync(tenantId, CancellationToken.None)).State.WalDeltaLastError);

        // A file that does not match SHA256SUMS, or is not age-encrypted, is never sent; the turn records why.
        var mismatch = WalDeltaHost.Name(9, 37, 0x17, 0x17);
        var plain = WalDeltaHost.Name(9, 52, 0x18, 0x18);
        clock.Now = clock.Now.AddMinutes(15);
        WalDeltaHost.Publish(root, [(mismatch, WalDeltaHost.Age("delta three")), (plain, "plain WAL bytes"u8.ToArray())], sums: new() { [mismatch] = new string('0', 64) });
        Assert.Equal(WalDeltaRunResult.Failed, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.False(google.Uploaded.ContainsKey(mismatch));
        Assert.False(google.Uploaded.ContainsKey(plain));
        state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Contains("sağlama", state.WalDeltaLastError, StringComparison.Ordinal);
        Assert.Contains("age", state.WalDeltaLastError, StringComparison.Ordinal);
        Assert.NotEqual(clock.Now, state.WalDeltaLastSuccessAt);
    }

    [PostgreSqlFact]
    public async Task Copier_RetriesAFailedUploadNextTurn_RemovesABrokenSameNamedCopy_AndKeepsToItsTimeBudget()
    {
        await using var db = fixture.CreateContext();
        var (service, google, clock, tenantId) = await ConnectedAsync(db);
        using var root = new TempBackupRoot();
        var copier = Copier(service, google, root, clock);
        var first = WalDeltaHost.Name(9, 7, 0x12, 0x15);
        WalDeltaHost.Publish(root, [(first, WalDeltaHost.Age("delta one"))]);

        // Drive full: nothing is stored, the error is recorded, the next turn tries again.
        google.UploadFails = new GoogleDriveException("DRIVE_QUOTA_EXCEEDED", "Google Drive alanı dolu: Drive'da yer açın ya da saklama süresini kısaltın.");
        Assert.Equal(WalDeltaRunResult.Failed, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        var folder = google.ChildFolders[WalDeltaRules.DriveFolderName];
        Assert.Empty(google.ChildFiles[folder]);
        var state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Contains("dolu", state.WalDeltaLastError, StringComparison.Ordinal);
        Assert.Null(state.WalDeltaLastSuccessAt);
        Assert.Null(state.WalDeltaSent);

        // A broken same-named object (a half upload of another client) is not taken for the file; it goes once the good one is there.
        google.UploadFails = null;
        google.ChildFiles[folder][first] = new DriveObject("broken", first, 5, "deadbeef");
        clock.Now = clock.Now.AddMinutes(15);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Contains("broken", google.Deleted);
        Assert.Equal(File.ReadAllBytes(Path.Combine(WalDeltaHost.Directory(root), first)).Length, google.ChildFiles[folder][first].Size);
        state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Equal((clock.Now, (string?)null), (state.WalDeltaLastSuccessAt, state.WalDeltaLastError));

        // The record was lost: a same-named Drive copy with exactly the file's bytes counts as sent, nothing goes twice.
        await service.MutateStateAsync(tenantId, value => { value.WalDeltaSent = null; return true; }, CancellationToken.None);
        var uploads = google.Uploaded.Count;
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal(uploads, google.Uploaded.Count);
        Assert.True((await service.LoadAsync(tenantId, CancellationToken.None)).State.WalDeltaSent!.ContainsKey(first));

        // Past the time budget no new upload starts: the rest waits for the next turn, which is no error.
        var second = WalDeltaHost.Name(9, 22, 0x16, 0x16);
        var third = WalDeltaHost.Name(9, 37, 0x17, 0x17);
        WalDeltaHost.Publish(root, [(second, WalDeltaHost.Age("delta two")), (third, WalDeltaHost.Age("delta three"))]);
        var lastSuccess = clock.Now;
        clock.Now = clock.Now.AddMinutes(15);
        google.BeforeUpload = () => clock.Now += OffsiteWalDeltaCopier.UploadBudget;
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.ChildFiles[folder].ContainsKey(second));
        Assert.False(google.ChildFiles[folder].ContainsKey(third));
        state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Equal((lastSuccess, (string?)null), (state.WalDeltaLastSuccessAt, state.WalDeltaLastError));
        google.BeforeUpload = null;
        clock.Now = clock.Now.AddMinutes(15);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.ChildFiles[folder].ContainsKey(third));
        Assert.Equal(clock.Now, (await service.LoadAsync(tenantId, CancellationToken.None)).State.WalDeltaLastSuccessAt);
    }

    // A delta the host dropped (a newer base backup) goes from Drive only once the newest set copy on Drive carries a WAL archive
    // shipped after the drop was seen; never a file this copier did not send, never a name outside the delta pattern.
    [PostgreSqlFact]
    public async Task Retention_RemovesOnlyDeltasANewerBaseOnDriveReplaced_AndOnlyItsOwnDeltaNamedFiles()
    {
        await using var db = fixture.CreateContext();
        var (service, google, clock, tenantId) = await ConnectedAsync(db);
        using var root = new TempBackupRoot();
        var copier = Copier(service, google, root, clock);
        var old = WalDeltaHost.Name(8, 7, 0x10, 0x12);
        var current = WalDeltaHost.Name(9, 7, 0x13, 0x15);
        WalDeltaHost.Publish(root, [(old, WalDeltaHost.Age("old")), (current, WalDeltaHost.Age("current"))]);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        var folder = google.ChildFolders[WalDeltaRules.DriveFolderName];
        var foreign = WalDeltaHost.Name(7, 7, 0x0E, 0x0F);
        google.ChildFiles[folder][foreign] = new DriveObject("foreign", foreign, 10, "00");
        google.ChildFiles[folder]["notes.txt"] = new DriveObject("notes", "notes.txt", 10, "00");

        // A new base backup on the host: the old delta is dropped there at 10:10.
        clock.Now = new DateTimeOffset(2026, 12, 12, 10, 10, 0, TimeSpan.Zero);
        WalDeltaHost.Publish(root, [], drop: [old]);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.ChildFiles[folder].ContainsKey(old), "no set copy with a newer WAL archive on Drive yet");
        Assert.Equal(clock.Now, (await service.LoadAsync(tenantId, CancellationToken.None)).State.WalDeltaTombstones![old]);

        // The full copy at 21:30 carries the WAL archive shipped at 20:45 (the live layout: extra/wal/wal-archive.tar.age).
        root.WriteSet("20261212T205900Z");
        var walPart = Path.Combine(root.Path, BackupSetDirectory.ExtraFolder, "wal");
        Directory.CreateDirectory(walPart);
        var archive = WalDeltaHost.Age("base and wal");
        File.WriteAllBytes(Path.Combine(walPart, "wal-archive.tar.age"), archive);
        File.WriteAllText(Path.Combine(walPart, "SHA256SUMS"), $"{Convert.ToHexStringLower(SHA256.HashData(archive))}  wal-archive.tar.age\n");
        File.WriteAllText(Path.Combine(walPart, BackupSetDirectory.VerifiedMarker), "ok");
        File.SetLastWriteTimeUtc(Path.Combine(walPart, "wal-archive.tar.age"), new DateTime(2026, 12, 12, 20, 45, 30, DateTimeKind.Utc));
        clock.Now = new DateTimeOffset(2026, 12, 12, 21, 30, 0, TimeSpan.Zero);
        var full = new OffsiteBackupCopier(service, google, new MarkingEncryptor(), new BackupSetDirectory(root.Path), new PanelNotificationService(db, clock),
            new AlertEmailSettingsService(db, protection, clock), new RecordingAlertSender(), clock, NullLogger<OffsiteBackupCopier>.Instance);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await full.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 20, 45, 30, TimeSpan.Zero), (await service.LoadAsync(tenantId, CancellationToken.None)).State.LastWalShippedAt);
        Assert.DoesNotContain(WalDeltaRules.PartName, System.Text.Encoding.UTF8.GetString(google.Uploaded["20261212T205900Z.tar.age"]), StringComparison.Ordinal);

        // That set copy is gone from Drive (deleted by hand): nothing is removed.
        var setCopy = google.Files["20261212T205900Z.tar.age"];
        google.Files.Remove("20261212T205900Z.tar.age");
        clock.Now = clock.Now.AddMinutes(10);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.ChildFiles[folder].ContainsKey(old));

        // With it on Drive the old delta goes; the current one, a delta-named file it did not send and any other name stay.
        google.Files["20261212T205900Z.tar.age"] = setCopy;
        clock.Now = clock.Now.AddMinutes(15);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal([foreign, current, "notes.txt"], google.ChildFiles[folder].Keys.Order(StringComparer.Ordinal));
        var state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Equal([current], state.WalDeltaSent!.Keys);
        Assert.Equal([foreign], state.WalDeltaTombstones!.Keys);
        Assert.Equal(2, state.WalDeltaOnDrive);
    }

    // The turn takes the off-site copy's advisory lock (OFFSITE1): while the full set copy (or another worker) holds it, the
    // turn is skipped and the copier is not even created.
    [PostgreSqlFact]
    public async Task Tick_SkipsTheTurnWhileTheOffsiteLockIsHeld()
    {
        var created = 0;
        await using var provider = new ServiceCollection()
            .AddScoped(_ => fixture.CreateContext())
            .AddScoped<OffsiteWalDeltaCopier>(_ => { created++; throw new InvalidOperationException("copier created"); })
            .BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        await using var holder = new NpgsqlConnection(PostgreSqlTenantIsolationFixture.ConnectionString());
        await holder.OpenAsync();
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", holder))
        {
            take.Parameters.AddWithValue("key", OffsiteBackupWorkerService.LockKey);
            await take.ExecuteScalarAsync();
        }
        Assert.Equal(WalDeltaRunResult.Locked, await OffsiteWalDeltaWorkerService.TickAsync(scopes, CancellationToken.None));
        Assert.Equal(0, created);
        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", holder))
        {
            release.Parameters.AddWithValue("key", OffsiteBackupWorkerService.LockKey);
            await release.ExecuteScalarAsync();
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => OffsiteWalDeltaWorkerService.TickAsync(scopes, CancellationToken.None));
        Assert.Equal(1, created);
    }

    private static OffsiteWalDeltaCopier Copier(OffsiteBackupSettingsService service, FakeGoogleDrive google, TempBackupRoot root, OffsiteClock clock) =>
        new(service, google, new BackupSetDirectory(root.Path), clock, NullLogger<OffsiteWalDeltaCopier>.Instance);

    private async Task<(OffsiteBackupSettingsService Service, FakeGoogleDrive Google, OffsiteClock Clock, Guid TenantId)> ConnectedAsync(AppDbContext db)
    {
        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        db.Tenants.Add(new Tenant { Id = id, Code = $"waldelta-{id:N}"[..30], DisplayName = "WAL delta", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        var owner = Guid.CreateVersion7();
        var clock = new OffsiteClock(new DateTimeOffset(2026, 12, 12, 9, 10, 0, TimeSpan.Zero));
        var google = new FakeGoogleDrive();
        var service = new OffsiteBackupSettingsService(db, protection, google, clock);
        await service.SaveAsync(id, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "Ravencia Yedek", 14, 12, ClientId, ClientSecret), null, CancellationToken.None);
        var (url, _) = await service.BeginAuthorizationAsync(id, owner, RedirectUri, "t", CancellationToken.None);
        var state = Uri.UnescapeDataString(new Uri(url!).Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2)).Single(part => part[0] == "state")[1]);
        Assert.Null((await service.CompleteAuthorizationAsync(id, owner, "code", state, null, "t", CancellationToken.None)).Error);
        return (service, google, clock, id);
    }

    private static async Task<OffsiteBackupRunContext> ContextAsync(OffsiteBackupSettingsService service, Guid tenantId)
    {
        var (settings, state) = await service.LoadAsync(tenantId, CancellationToken.None);
        return service.RunContext(tenantId, settings, state).Context!;
    }
}
