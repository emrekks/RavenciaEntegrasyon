using System.Security.Cryptography;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Alerts;
using MarketplaceHub.Infrastructure.Backups;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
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
        var now = at.AddHours(12);
        Assert.Empty(WalDeltaRules.Deletable(tombstones, sent, null, now));
        Assert.Equal([gone], WalDeltaRules.Deletable(tombstones, sent, at, now));
        Assert.Equal([gone, later], WalDeltaRules.Deletable(tombstones, sent, at.AddSeconds(1), now));
        // T > S: a drop seen after the ship (the ship may hold the older base) is never deleted.
        Assert.Empty(WalDeltaRules.Deletable(tombstones, sent, at.AddHours(-1), now));
        Assert.Empty(WalDeltaRules.Deletable(new Dictionary<string, DateTimeOffset> { ["notes.txt"] = at.AddDays(-9) }, new Dictionary<string, OffsiteBackupSettingsService.WalDeltaSent> { ["notes.txt"] = new() }, at, now));
        // The clock was set back: a ship time or a tombstone in the future stops every deletion.
        Assert.Empty(WalDeltaRules.Deletable(tombstones, sent, now.AddMinutes(1), now));
        Assert.Empty(WalDeltaRules.Deletable(tombstones, sent, at.AddSeconds(1), at.AddMinutes(-1)));
    }

    // The full copier records the ship time retention keys on only while it moves forward and is not in the future.
    [Fact]
    public void AShipTimeThatGoesBackOrLiesAheadIsNotRecorded()
    {
        var now = new DateTimeOffset(2026, 12, 12, 21, 30, 0, TimeSpan.Zero);
        var shipped = now.AddMinutes(-45);
        Assert.Equal((shipped, shipped), OffsiteBackupCopier.ShippedAtToRecord(shipped, null, now));
        Assert.Equal((shipped, shipped), OffsiteBackupCopier.ShippedAtToRecord(shipped, shipped, now));
        Assert.Equal(((DateTimeOffset?)null, shipped), OffsiteBackupCopier.ShippedAtToRecord(shipped.AddHours(-12), shipped, now));
        Assert.Equal(((DateTimeOffset?)null, shipped), OffsiteBackupCopier.ShippedAtToRecord(now.AddMinutes(5), shipped, now));
        Assert.Equal(((DateTimeOffset?)null, shipped), OffsiteBackupCopier.ShippedAtToRecord(null, shipped, now));
        Assert.Equal((now, now), OffsiteBackupCopier.ShippedAtToRecord(now, shipped, now));
    }

    // Old code (before the WAL delta fields) and new code read each other's state rows: unknown fields are ignored, missing
    // ones are empty. An old writer drops the new fields; the copier then re-finds its Drive copies by name, size and MD5.
    [Fact]
    public void StateRowsOfOldAndNewCodeReadEachOther()
    {
        const string old = """{"connectionId":"0193f3b2-0000-7000-8000-000000000001","lastSet":"20261212T085900Z","lastSize":10,"lastMd5":"ab","consecutiveFailures":0}""";
        var row = new MarketplaceHub.Domain.TenantSetting { Key = OffsiteBackupSettingsService.StateKey, ValueJson = old };
        var state = OffsiteBackupSettingsService.ReadState(row)!;
        Assert.Equal("20261212T085900Z", state.LastSet);
        Assert.Null(state.WalDeltaSent);
        Assert.Null(state.LastWalShippedAt);
        Assert.Null(state.WalDeltaStaleSince);
        state.WalDeltaSent = new() { ["x"] = new() { Size = 5, Md5 = "cd" } };
        state.LastWalShippedAt = new DateTimeOffset(2026, 12, 12, 8, 45, 0, TimeSpan.Zero);
        var json = System.Text.Json.JsonSerializer.Serialize(state);
        var asOld = System.Text.Json.JsonSerializer.Deserialize<OldState>(json)!;
        Assert.Equal(("20261212T085900Z", 10L), (asOld.LastSet, asOld.LastSize));
        var again = OffsiteBackupSettingsService.ReadState(new MarketplaceHub.Domain.TenantSetting { Key = OffsiteBackupSettingsService.StateKey, ValueJson = json })!;
        Assert.Equal(5, again.WalDeltaSent!["x"].Size);
        Assert.Equal(state.LastWalShippedAt, again.LastWalShippedAt);
    }

    private sealed class OldState
    {
        [System.Text.Json.Serialization.JsonPropertyName("lastSet")] public string? LastSet { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("lastSize")] public long? LastSize { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("consecutiveFailures")] public int ConsecutiveFailures { get; set; }
    }

    [Fact]
    public void TheLimitsAreTheDocumentedOnes()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), OffsiteWalDeltaCopier.UploadBudget);
        Assert.Equal(TimeSpan.FromMinutes(60), OffsiteWalDeltaCopier.FileTimeout);
        Assert.True(WalDeltaRules.StaleAfter > OffsiteWalDeltaCopier.UploadBudget + OffsiteWalDeltaCopier.FileTimeout);
    }

    // The notice stands only while the worker still checks and the deltas are stale.
    [Fact]
    public void TheStaleNoticeStandsOnlyWhileTheWorkerChecks()
    {
        var now = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        var state = new OffsiteBackupSettingsService.State { WalDeltaStaleSince = now.AddHours(-1), WalDeltaStaleCheckedAt = now.AddMinutes(-10), WalDeltaLastError = "Google'a ulaşılamadı." };
        var notice = MarketplaceHub.Infrastructure.Persistence.AttentionNoticeService.WalDeltaStaleNotice(state, now)!;
        Assert.Equal((AttentionNoticePolicy.OffsiteBackupFailingCode, "offsite-backup-wal-delta"), (notice.Code, notice.Key));
        Assert.Contains("Google'a ulaşılamadı.", notice.Message, StringComparison.Ordinal);
        Assert.Null(MarketplaceHub.Infrastructure.Persistence.AttentionNoticeService.WalDeltaStaleNotice(state, now.AddHours(2)));
        Assert.Null(MarketplaceHub.Infrastructure.Persistence.AttentionNoticeService.WalDeltaStaleNotice(new OffsiteBackupSettingsService.State(), now));
    }

    // The nightly full copy's reserve (OPS-004): the last copy + 10 %, nothing without a copy; sizes as the panel shows them.
    [Fact]
    public void TheFullCopyReserveIsTheLastCopyPlusTenPercent()
    {
        Assert.Equal(0, OffsiteBackupRules.SetCopyReserve(null));
        Assert.Equal(0, OffsiteBackupRules.SetCopyReserve(0));
        Assert.Equal(1_100, OffsiteBackupRules.SetCopyReserve(1_000));
        Assert.Equal(1_346_065_873, OffsiteBackupRules.SetCopyReserve(1_223_696_248));
        Assert.Equal("1,1 GB", OffsiteBackupRules.FormatSize(1_223_696_248));
        Assert.Equal("512 KB", OffsiteBackupRules.FormatSize(524_288));
        Assert.Equal("0 B", OffsiteBackupRules.FormatSize(-5));
    }

    // Drive's about.storageQuota: figures are int64 strings; no limit means unlimited storage; an unreadable figure is no number.
    [Fact]
    public void TheStorageQuotaIsReadAsGoogleDocumentsIt()
    {
        var limited = GoogleDriveApi.ParseQuota(new() { Limit = "16106127360", Usage = "14500000000", UsageInDrive = "14000000000", UsageInDriveTrash = "200000000" });
        Assert.Equal((16_106_127_360L, 14_500_000_000L, 14_000_000_000L, 200_000_000L), (limited.Limit!.Value, limited.Usage, limited.UsageInDrive, limited.UsageInDriveTrash));
        Assert.Equal(1_606_127_360L, limited.Free);
        var unlimited = GoogleDriveApi.ParseQuota(new() { Usage = "5" });
        Assert.Null(unlimited.Limit);
        Assert.Null(unlimited.Free);
        Assert.Equal((long?)0, new DriveStorageQuota(10, 25, 0, 0).Free);
        Assert.Throws<GoogleDriveException>(() => GoogleDriveApi.ParseQuota(null));
        Assert.Throws<GoogleDriveException>(() => GoogleDriveApi.ParseQuota(new() { Limit = "", Usage = "5" }));
        Assert.Throws<GoogleDriveException>(() => GoogleDriveApi.ParseQuota(new() { Limit = "10" }));
    }

    // A read marks Drive short while less is free than the next full copy needs; unlimited storage never is.
    [Fact]
    public void AStorageReadMarksDriveShortUntilThereIsRoomAgain()
    {
        var now = new DateTimeOffset(2026, 12, 19, 21, 5, 0, TimeSpan.Zero);
        var state = new OffsiteBackupSettingsService.State { LastSize = 1_000 };
        OffsiteBackupSettingsService.RecordDriveQuota(state, new DriveStorageQuota(10_000, 9_000, 8_000, 100), now);
        Assert.Equal((10_000L, 9_000L, 8_000L, 100L, now, now), (state.DriveQuotaLimit!.Value, state.DriveQuotaUsage!.Value, state.DriveQuotaUsageInDrive!.Value, state.DriveQuotaUsageInTrash!.Value, state.DriveQuotaCheckedAt!.Value, state.DriveSpaceShortSince!.Value));
        OffsiteBackupSettingsService.RecordDriveQuota(state, new DriveStorageQuota(10_000, 9_000, 8_000, 0), now.AddDays(1));
        Assert.Equal(now, state.DriveSpaceShortSince);
        OffsiteBackupSettingsService.RecordDriveQuota(state, new DriveStorageQuota(10_000, 8_900, 8_000, 0), now.AddDays(2));
        Assert.Null(state.DriveSpaceShortSince);
        OffsiteBackupSettingsService.RecordDriveQuota(state, new DriveStorageQuota(null, 99_999, 0, 0), now.AddDays(3));
        Assert.Null(state.DriveSpaceShortSince);
        Assert.Null(state.DriveQuotaLimit);
    }

    // The bell: deltas held for space while the worker still runs turns, or a recent storage read that is short; the stale
    // notice gives way to it while the deltas are held.
    [Fact]
    public void TheDriveSpaceNoticeStandsWhileDeltasWaitOrDriveIsShort()
    {
        var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var held = new OffsiteBackupSettingsService.State
        {
            WalDeltaSpaceHeldSince = now.AddHours(-2),
            WalDeltaLastRunAt = now.AddMinutes(-5),
            WalDeltaLastError = WalDeltaRules.SpaceHeldMessage(3, 300_000_000, 1_000_000_000, 1_346_065_873),
        };
        var notice = MarketplaceHub.Infrastructure.Persistence.AttentionNoticeService.DriveSpaceNotice(held, now)!;
        Assert.Equal(("offsite-backup-drive-space", "Drive Alanı Yetmiyor", AttentionNoticePolicy.OffsiteBackupFailingCode), (notice.Key, notice.Title, notice.Code));
        Assert.Contains("3 WAL artığı", notice.Message, StringComparison.Ordinal);
        Assert.Contains("tam yedek önceliklidir", notice.Message, StringComparison.Ordinal);
        Assert.Null(MarketplaceHub.Infrastructure.Persistence.AttentionNoticeService.DriveSpaceNotice(held, now.AddHours(2)));

        var shortOne = new OffsiteBackupSettingsService.State { LastSize = 1_223_696_248, DriveQuotaLimit = 16_106_127_360, DriveQuotaUsage = 15_000_000_000, DriveQuotaCheckedAt = now.AddHours(-15), DriveSpaceShortSince = now.AddDays(-1) };
        notice = MarketplaceHub.Infrastructure.Persistence.AttentionNoticeService.DriveSpaceNotice(shortOne, now)!;
        Assert.Contains("gece tam yedeği yaklaşık 1,3 GB istiyor", notice.Message, StringComparison.Ordinal);
        Assert.Null(MarketplaceHub.Infrastructure.Persistence.AttentionNoticeService.DriveSpaceNotice(shortOne, now.AddHours(12)));
        Assert.Null(MarketplaceHub.Infrastructure.Persistence.AttentionNoticeService.DriveSpaceNotice(new OffsiteBackupSettingsService.State(), now));
    }

    // The three nights measured on 18-20 Dec 2026 (1.22, 1.49, 1.89 GB) against the 11.3 GB then free: full in four nights.
    [Fact]
    public void GrowingSetsAreProjectedUntilDriveIsFull()
    {
        long[] measured = [1_223_696_248, 1_493_356_184, 1_889_870_504];
        Assert.Equal(4, OffsiteBackupRules.NightsUntilFull(16_106_127_360 - 4_800_077_496, measured));
        Assert.Equal(2, OffsiteBackupRules.NightsUntilFull(5_000_000_000, measured));
        Assert.Equal(1, OffsiteBackupRules.NightsUntilFull(1_000_000_000, measured));
        Assert.Null(OffsiteBackupRules.NightsUntilFull(null, measured));
        Assert.Null(OffsiteBackupRules.NightsUntilFull(5_000_000_000, []));
        // Flat or shrinking sets never grow beyond flat; one sample is flat.
        Assert.Equal(7, OffsiteBackupRules.NightsUntilFull(5_500_000_000, [1_000_000_000, 900_000_000]));
        Assert.Null(OffsiteBackupRules.NightsUntilFull(100_000_000_000, [1_000_000_000]));
    }

    [Fact]
    public void ASetCopyRecordsItsPartsAndTheStorageReadWarnsTwoNightsAhead()
    {
        var now = new DateTimeOffset(2026, 12, 21, 21, 5, 0, TimeSpan.Zero);
        var state = new OffsiteBackupSettingsService.State();
        long[] sizes = [1_000_000_000, 1_200_000_000, 1_440_000_000, 1_728_000_000, 2_073_600_000];
        for (var night = 0; night < sizes.Length; night++)
            OffsiteBackupSettingsService.RecordSetSize(state, $"2026121{night}T203000Z", sizes[night], new Dictionary<string, long> { ["database.dump"] = 400, ["extra/wal/wal-archive.tar.age"] = sizes[night] - 400 }, now);
        Assert.Equal(OffsiteBackupRules.RecentSetSamples, state.RecentSets!.Count);
        Assert.Equal(sizes[^1], state.RecentSets[^1].Size);
        Assert.Equal(2_073_600_000 - 400, state.LastParts!["extra/wal/wal-archive.tar.age"]);
        OffsiteBackupSettingsService.RecordSetSize(state, "20261214T203000Z", sizes[^1], new Dictionary<string, long>(), now);
        Assert.Equal(OffsiteBackupRules.RecentSetSamples, state.RecentSets.Count);

        state.LastSize = sizes[^1];
        OffsiteBackupSettingsService.RecordDriveQuota(state, new DriveStorageQuota(16_000_000_000, 8_000_000_000, 8_000_000_000, 0), now);
        Assert.Null(state.DriveFullSoonSince);
        Assert.True(state.DriveNightsLeft > OffsiteBackupRules.FullWarningNights);
        OffsiteBackupSettingsService.RecordDriveQuota(state, new DriveStorageQuota(16_000_000_000, 11_500_000_000, 11_500_000_000, 0), now.AddDays(1));
        Assert.Equal(now.AddDays(1), state.DriveFullSoonSince);
        var notice = MarketplaceHub.Infrastructure.Persistence.AttentionNoticeService.DriveSpaceNotice(state, now.AddDays(1))!;
        Assert.Equal("Drive Alanı Yetmiyor", notice.Title);
        Assert.Contains("gece içinde dolacak", notice.Message, StringComparison.Ordinal);
        OffsiteBackupSettingsService.RecordDriveQuota(state, new DriveStorageQuota(16_000_000_000, 4_000_000_000, 4_000_000_000, 0), now.AddDays(2));
        Assert.Null(state.DriveFullSoonSince);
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
    [InlineData("", null)]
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

        void ShipWal(string body, DateTime shippedAt)
        {
            var walPart = Path.Combine(root.Path, BackupSetDirectory.ExtraFolder, "wal");
            Directory.CreateDirectory(walPart);
            var archive = WalDeltaHost.Age(body);
            File.WriteAllBytes(Path.Combine(walPart, "wal-archive.tar.age"), archive);
            File.WriteAllText(Path.Combine(walPart, "SHA256SUMS"), $"{Convert.ToHexStringLower(SHA256.HashData(archive))}  wal-archive.tar.age\n");
            File.WriteAllText(Path.Combine(walPart, BackupSetDirectory.VerifiedMarker), "ok");
            File.SetLastWriteTimeUtc(Path.Combine(walPart, "wal-archive.tar.age"), shippedAt);
        }
        var full = new OffsiteBackupCopier(service, google, new MarkingEncryptor(), new BackupSetDirectory(root.Path), new PanelNotificationService(db, clock),
            new AlertEmailSettingsService(db, protection, clock), new RecordingAlertSender(), clock, NullLogger<OffsiteBackupCopier>.Instance);

        // T > S: a set copy sent at 10:20 carries the WAL archive shipped at 08:45, before the drop was seen (10:10). That ship
        // may hold the older base backup the dropped delta still belongs to: nothing goes.
        root.WriteSet("20261212T085900Z");
        ShipWal("morning base and wal", new DateTime(2026, 12, 12, 8, 45, 30, DateTimeKind.Utc));
        clock.Now = new DateTimeOffset(2026, 12, 12, 10, 20, 0, TimeSpan.Zero);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await full.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        clock.Now = clock.Now.AddMinutes(5);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.ChildFiles[folder].ContainsKey(old), "the ship is older than the drop");

        // The full copy at 21:30 carries the WAL archive shipped at 20:45 (the live layout: extra/wal/wal-archive.tar.age).
        root.WriteSet("20261212T205900Z");
        ShipWal("evening base and wal", new DateTime(2026, 12, 12, 20, 45, 30, DateTimeKind.Utc));
        clock.Now = new DateTimeOffset(2026, 12, 12, 21, 30, 0, TimeSpan.Zero);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await full.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        var shipped = new DateTimeOffset(2026, 12, 12, 20, 45, 30, TimeSpan.Zero);
        Assert.Equal(shipped, (await service.LoadAsync(tenantId, CancellationToken.None)).State.LastWalShippedAt);
        Assert.DoesNotContain(WalDeltaRules.PartName, System.Text.Encoding.UTF8.GetString(google.Uploaded["20261212T205900Z.tar.age"]), StringComparison.Ordinal);
        // A run that finds the same copy on Drive (AlreadyPresent) writes the same ship time again.
        await service.MutateStateAsync(tenantId, value => { value.LastWalShippedAt = null; return true; }, CancellationToken.None);
        Assert.Equal(OffsiteBackupRunResult.AlreadyPresent, await full.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal(shipped, (await service.LoadAsync(tenantId, CancellationToken.None)).State.LastWalShippedAt);

        // The backup folder cannot be listed (the set copy cannot be seen): nothing is removed.
        google.FolderListFails = new GoogleDriveException("DRIVE_HTTP_500", "Drive klasörü listelenemedi (HTTP 500).");
        clock.Now = clock.Now.AddMinutes(5);
        Assert.Equal(WalDeltaRunResult.Failed, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.ChildFiles[folder].ContainsKey(old));
        google.FolderListFails = null;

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

    // One file may take FileTimeout (60 minutes; shortened here): past it the upload stops, nothing is recorded as sent and the
    // next turn sends the file again.
    [PostgreSqlFact]
    public async Task Copier_StopsAnUploadPastItsFileTimeout_AndSendsItNextTurn()
    {
        await using var db = fixture.CreateContext();
        var (service, google, clock, tenantId) = await ConnectedAsync(db);
        using var root = new TempBackupRoot();
        var copier = new OffsiteWalDeltaCopier(service, google, new BackupSetDirectory(root.Path), clock, NullLogger<OffsiteWalDeltaCopier>.Instance) { FileLimit = TimeSpan.FromMilliseconds(200) };
        var first = WalDeltaHost.Name(9, 7, 0x12, 0x15);
        WalDeltaHost.Publish(root, [(first, WalDeltaHost.Age("delta one"))]);
        google.UploadDelay = TimeSpan.FromSeconds(30);
        Assert.Equal(WalDeltaRunResult.Failed, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        var folder = google.ChildFolders[WalDeltaRules.DriveFolderName];
        Assert.Empty(google.ChildFiles[folder]);
        var state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Contains("süresinde bitmedi", state.WalDeltaLastError, StringComparison.Ordinal);
        Assert.Null(state.WalDeltaSent);
        google.UploadDelay = TimeSpan.Zero;
        clock.Now = clock.Now.AddMinutes(15);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.ChildFiles[folder].ContainsKey(first));
    }

    // While the copy is on: no full turn for StaleAfter raises one Error line (then once an hour) and the panel notice, which
    // goes after a full turn. An invalid Google authorization is marked like the full copy does: no more turns, its own notice.
    [PostgreSqlFact]
    public async Task Freshness_StaleDeltasLogAnErrorAndRaiseANotice_AnInvalidAuthorizationStopsTheTurns()
    {
        await using var db = fixture.CreateContext();
        // The host marker is one row per database: changed only inside this transaction, rolled back at the end.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.BootstrapStates.Where(x => x.Key == OffsiteBackupSettingsService.HostBootstrapKey).ExecuteDeleteAsync();
        var (service, google, clock, tenantId) = await ConnectedAsync(db);
        clock.Now = DateTimeOffset.UtcNow;
        var owner = Guid.CreateVersion7();
        var email = $"waldelta-owner-{owner:N}@example.invalid";
        db.Users.Add(new ApplicationUser
        {
            Id = owner,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            DisplayName = "WAL delta owner",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ForcePasswordChange = false,
            CreatedAt = clock.Now,
            UpdatedAt = clock.Now
        });
        db.BootstrapStates.Add(new BootstrapState { Key = OffsiteBackupSettingsService.HostBootstrapKey, CompletedAt = clock.Now, TenantId = tenantId, OwnerUserId = owner, ConfigurationFingerprint = "test" });
        await db.SaveChangesAsync();
        using var root = new TempBackupRoot();
        var logger = new ErrorCountingLogger();
        var copier = new OffsiteWalDeltaCopier(service, google, new BackupSetDirectory(root.Path), clock, logger);
        var watching = clock.Now;
        async Task<bool> NoticeAsync() => (await new AttentionNoticeService(db).ListAsync(tenantId, CancellationToken.None)).Any(notice => notice.Key == "offsite-backup-wal-delta");

        Assert.False(await copier.CheckFreshnessAsync(watching, CancellationToken.None));
        clock.Now = watching + WalDeltaRules.StaleAfter + TimeSpan.FromMinutes(1);
        Assert.True(await copier.CheckFreshnessAsync(watching, CancellationToken.None));
        Assert.Equal(1, logger.Errors);
        Assert.True(await NoticeAsync());
        // Not every turn: the next Error line comes an hour later.
        clock.Now = clock.Now.AddMinutes(15);
        Assert.True(await copier.CheckFreshnessAsync(watching, CancellationToken.None));
        Assert.Equal(1, logger.Errors);
        clock.Now = clock.Now.AddMinutes(50);
        Assert.True(await copier.CheckFreshnessAsync(watching, CancellationToken.None));
        Assert.Equal(2, logger.Errors);

        // A full turn: up to date again, the marks and the notice go.
        var first = WalDeltaHost.Name(9, 7, 0x12, 0x15);
        WalDeltaHost.Publish(root, [(first, WalDeltaHost.Age("delta one"))]);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(CancellationToken.None));
        Assert.False(await copier.CheckFreshnessAsync(watching, CancellationToken.None));
        var state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), (state.WalDeltaStaleSince, state.WalDeltaStaleCheckedAt));
        Assert.False(await NoticeAsync());

        // Google refuses the authorization: the same mark the full copy sets; no further turn calls Google, no stale alarm on top.
        google.AuthorizationInvalid = true;
        WalDeltaHost.Publish(root, [(WalDeltaHost.Name(9, 22, 0x16, 0x16), WalDeltaHost.Age("delta two"))]);
        Assert.Equal(WalDeltaRunResult.Failed, await copier.RunAsync(CancellationToken.None));
        Assert.NotNull((await service.LoadAsync(tenantId, CancellationToken.None)).State.AuthInvalidAt);
        var calls = google.Calls;
        Assert.Equal(WalDeltaRunResult.NotConfigured, await copier.RunAsync(CancellationToken.None));
        Assert.Equal(calls, google.Calls);
        clock.Now = clock.Now.AddHours(5);
        Assert.False(await copier.CheckFreshnessAsync(watching, CancellationToken.None));
        Assert.Contains(await new AttentionNoticeService(db).ListAsync(tenantId, CancellationToken.None), notice => notice.Code == AttentionNoticePolicy.OffsiteBackupFailingCode && notice.Key == AttentionNoticePolicy.OffsiteBackupKey);
        await transaction.RollbackAsync();
    }

    private sealed class ErrorCountingLogger : Microsoft.Extensions.Logging.ILogger<OffsiteWalDeltaCopier>
    {
        public int Errors { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Error) Errors++;
        }
    }

    // The nightly full copy comes first (OPS-004): a delta goes only while the free space left after it still holds the full
    // copy's reserve (the last copy + 10 %); the rest waits, in order, with the space notice's mark and the storage figures
    // recorded. Room again sends them; a storage read that fails sends nothing.
    [PostgreSqlFact]
    public async Task Copier_HoldsDeltasBackWhileTheyWouldEatTheFullCopysReserve()
    {
        await using var db = fixture.CreateContext();
        var (service, google, clock, tenantId) = await ConnectedAsync(db);
        using var root = new TempBackupRoot();
        var copier = Copier(service, google, root, clock);
        await service.MutateStateAsync(tenantId, value => { value.LastSize = 1_000; return true; }, CancellationToken.None);
        var first = WalDeltaHost.Name(9, 7, 0x12, 0x15);
        var second = WalDeltaHost.Name(9, 22, 0x16, 0x16);
        WalDeltaHost.Publish(root, [(first, WalDeltaHost.Age("delta one")), (second, WalDeltaHost.Age("delta two"))]);
        long Size(string name) => new FileInfo(Path.Combine(WalDeltaHost.Directory(root), name)).Length;

        // Room for the reserve (1 100 bytes) and the first delta, one byte short of the second.
        var free = 1_100 + Size(first) + Size(second) - 1;
        google.Quota = new DriveStorageQuota(100_000, 100_000 - free, 90_000, 0);
        Assert.Equal(WalDeltaRunResult.Failed, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        var folder = google.ChildFolders[WalDeltaRules.DriveFolderName];
        Assert.Equal([first], google.ChildFiles[folder].Keys.Order(StringComparer.Ordinal));
        Assert.Equal(1, google.QuotaCalls);
        var state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        var heldSince = clock.Now;
        Assert.Equal(heldSince, state.WalDeltaSpaceHeldSince);
        Assert.Contains("Google Drive alanı yetmiyor: 1 WAL artığı", state.WalDeltaLastError, StringComparison.Ordinal);
        Assert.Equal((100_000L, 100_000L - free, clock.Now), (state.DriveQuotaLimit!.Value, state.DriveQuotaUsage!.Value, state.DriveQuotaCheckedAt!.Value));
        Assert.Null(state.WalDeltaLastSuccessAt);
        Assert.True(state.WalDeltaSent!.ContainsKey(first));

        // Still short: nothing more goes, the mark keeps its first time.
        clock.Now = clock.Now.AddMinutes(15);
        google.Quota = new DriveStorageQuota(100_000, 100_000 - (1_100 + Size(second) - 1), 90_000, 0);
        Assert.Equal(WalDeltaRunResult.Failed, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.False(google.ChildFiles[folder].ContainsKey(second));
        Assert.Equal(heldSince, (await service.LoadAsync(tenantId, CancellationToken.None)).State.WalDeltaSpaceHeldSince);

        // Unlimited storage: the delta goes and the mark goes.
        clock.Now = clock.Now.AddMinutes(15);
        google.Quota = new DriveStorageQuota(null, 100_000, 90_000, 0);
        Assert.Equal(WalDeltaRunResult.Done, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.ChildFiles[folder].ContainsKey(second));
        state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Equal(((DateTimeOffset?)null, (string?)null, (DateTimeOffset?)clock.Now), (state.WalDeltaSpaceHeldSince, state.WalDeltaLastError, state.WalDeltaLastSuccessAt));
        Assert.Null(state.DriveQuotaLimit);

        // The storage cannot be read: nothing is sent (the full copy's room is unknown), the next turn tries again.
        var third = WalDeltaHost.Name(9, 37, 0x17, 0x17);
        WalDeltaHost.Publish(root, [(third, WalDeltaHost.Age("delta three"))]);
        google.QuotaFails = new GoogleDriveException("DRIVE_HTTP_500", "Drive alanı okunamadı (HTTP 500).");
        clock.Now = clock.Now.AddMinutes(15);
        Assert.Equal(WalDeltaRunResult.Failed, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.False(google.ChildFiles[folder].ContainsKey(third));
        Assert.Contains("Drive alanı okunamadı", (await service.LoadAsync(tenantId, CancellationToken.None)).State.WalDeltaLastError, StringComparison.Ordinal);
    }

    // The turn takes the off-site copy's advisory lock (OFFSITE1). A lock held only briefly (the other worker's turn or tick
    // ending) is waited for and the turn runs; one held for the whole wait (the full set copy runs) skips the turn without
    // creating the copier, so nothing runs twice.
    [PostgreSqlFact]
    public async Task Tick_WaitsOutABriefLockHold_SkipsTheTurnWhileTheFullCopyHoldsIt()
    {
        var created = 0;
        await using var provider = new ServiceCollection()
            .AddScoped(_ => fixture.CreateContext())
            .AddScoped<OffsiteWalDeltaCopier>(_ => { created++; throw new InvalidOperationException("copier created"); })
            .BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();

        // Held for the whole wait: skipped after waiting, copier never made.
        await using (var holder = await OffsiteLockHolder.TakeAsync())
        {
            var started = DateTimeOffset.UtcNow;
            Assert.Equal(WalDeltaRunResult.Locked, await OffsiteWalDeltaWorkerService.TickAsync(scopes, TimeSpan.FromSeconds(3), CancellationToken.None));
            Assert.True(DateTimeOffset.UtcNow - started >= TimeSpan.FromSeconds(2.5));
            Assert.Equal(0, created);
        }

        // Held for a moment when the turn starts: the turn waits and runs.
        var brief = await OffsiteLockHolder.TakeAsync();
        var release = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(1)); await brief.DisposeAsync(); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => OffsiteWalDeltaWorkerService.TickAsync(scopes, TimeSpan.FromSeconds(15), CancellationToken.None));
        await release;
        Assert.Equal(1, created);

        // Free: runs at once.
        await Assert.ThrowsAsync<InvalidOperationException>(() => OffsiteWalDeltaWorkerService.TickAsync(scopes, TimeSpan.Zero, CancellationToken.None));
        Assert.Equal(2, created);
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
