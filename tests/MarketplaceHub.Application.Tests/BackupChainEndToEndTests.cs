using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Infrastructure.Backups;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The whole backup chain on a small synthetic database, every link the production code or script:
//   deploy/backup/backup.sh (pg_dump, SHA256SUMS, pg_restore --list, .verified)
//   -> BackupSetDirectory (the worker's set check and tar) -> AgeCommandEncryptor (the real age binary, a recipient made
//   for this test) -> the Drive upload (FakeGoogleDrive stores the bytes; Google itself is never called)
//   -> the bytes "downloaded" from that store -> deploy/backup/offsite-drill.sh restore (age header, size and MD5 against the
//   worker's record, real age decryption with the private key, tar path checks, SHA256SUMS, comparison with the local set)
//   -> pg_restore (the RUNBOOK-FELAKET command) -> the restored database compared with the source.
// Not exercised: Google's HTTP (OffsiteBackupTests), the Docker plumbing and restore-drill.sh's API/Worker boot (a stub
// "docker" plus tests/ops/backup-chain-restore.sh stand in), the nightly timer. Needs bash, sh, age, age-keygen, pg_dump,
// pg_restore (PostgreSQL 18, the server's major version) and a PostgreSQL server (MARKETPLACEHUB_TEST_CONNECTION, a role that may
// create databases). Where one is missing the tests skip, except when RAVENCIA_BACKUP_CHAIN_REQUIRED=true (Validate's
// backup-chain job), where a missing tool fails them. Run only by that job and locally: Category=BackupChain.
[Trait("Category", "BackupChain")]
public sealed class BackupChainEndToEndTests(BackupChainFixture chain) : IClassFixture<BackupChainFixture>
{
    [BackupChainFact]
    public void Backup_TheSetIsCompleteAndVerifiedBeforeAnythingLeavesTheHost()
    {
        var set = Path.Combine(chain.BackupRoot, chain.SetName);
        foreach (var file in new[] { "database.dump", "private-volumes.tar.gz", "manifest.json", "SHA256SUMS", BackupSetDirectory.VerifiedMarker })
            Assert.True(new FileInfo(Path.Combine(set, file)).Length > 0, file);
        Assert.Contains("database.dump", File.ReadAllText(Path.Combine(set, "SHA256SUMS")), StringComparison.Ordinal);
        Assert.Contains("verified successfully", chain.BackupOutput, StringComparison.Ordinal);
    }

    [BackupChainFact]
    public async Task Chain_DownloadDecryptRestore_RestoredDatabaseEqualsTheSource()
    {
        var restored = await chain.NewRestoreDatabaseAsync();
        var (exit, output) = chain.RunDrill(chain.CopyFile, chain.Identity, restored, withRecord: true);
        Assert.True(exit == 0, output);
        Assert.Contains("size and MD5 match the worker's upload record", output, StringComparison.Ordinal);
        Assert.Contains("SHA256SUMS verified", output, StringComparison.Ordinal);
        Assert.Contains("SHA256SUMS identical", output, StringComparison.Ordinal);
        Assert.Contains("Off-site restore drill passed", output, StringComparison.Ordinal);
        Assert.DoesNotContain("AGE-SECRET-KEY", output, StringComparison.Ordinal);

        var source = await chain.SnapshotAsync(chain.SourceDatabase);
        var target = await chain.SnapshotAsync(restored);
        Assert.Equal(source.Tables, target.Tables);
        Assert.Equal(source.RowCounts, target.RowCounts);
        Assert.Equal(source.Checksums, target.Checksums);
        Assert.Equal(source.Indexes, target.Indexes);
        Assert.Equal(source.Sequences, target.Sequences);
        // Not vacuous: the synthetic database really holds the tables and rows the comparison is about.
        Assert.Equal(3, source.Tables.Count);
        Assert.Equal(BackupChainFixture.ProductRows, source.RowCounts["catalog.products"]);
        Assert.NotEmpty(source.Checksums["catalog.products"]);
    }

    [BackupChainFact]
    public async Task Chain_RolesTheDumpRefersTo_AreMissingInTheNewClusterAndTheRestoreCreatesThemWithTheirGrants()
    {
        // Not built when the server already had such roles (renaming them would touch someone else's) or the test's role may not create any.
        Assert.True(chain.RolesScenario, "The roles scenario was not built: run this on a server without the roles marketplacehub_owner, marketplacehub_app and ravencia_ro, with a role that may create roles.");
        var restored = await chain.NewRestoreDatabaseAsync();
        var (exit, output) = chain.RunDrill(chain.CopyFile, chain.Identity, restored, withRecord: false);
        Assert.True(exit == 0, output);
        // The dump carried column-level GRANTs for the read-only role (secret columns left out) and table GRANTs for the app role.
        var grants = await chain.QueryAsync(restored, """
            SELECT has_column_privilege('ravencia_ro', 'iam.tenants', 'name', 'SELECT')::text || ' '
                || has_column_privilege('ravencia_ro', 'iam.tenants', 'created_at', 'SELECT')::text || ' '
                || has_table_privilege('marketplacehub_app', 'catalog.products', 'INSERT')::text || ' '
                || (SELECT string_agg(rolcanlogin::text, ',' ORDER BY rolname) FROM pg_roles
                    WHERE rolname IN ('marketplacehub_owner', 'marketplacehub_app', 'ravencia_ro'))
            """);
        Assert.Equal("true false true false,false,false", grants);
    }

    [BackupChainFact]
    public async Task Chain_WrongPrivateKey_FailsAndRestoresNothing()
    {
        var restored = await chain.NewRestoreDatabaseAsync();
        var (exit, output) = chain.RunDrill(chain.CopyFile, chain.WrongIdentity, restored, withRecord: false);
        Assert.NotEqual(0, exit);
        Assert.Contains("wrong key or a damaged copy", output, StringComparison.Ordinal);
        Assert.Empty((await chain.SnapshotAsync(restored)).Tables);
    }

    [BackupChainFact]
    public async Task Chain_DamagedMissingOrForeignCopies_StopWithAnExplicitError()
    {
        var bytes = await File.ReadAllBytesAsync(chain.CopyFile);
        var cases = new List<(string Name, byte[] Content, string Message)>();
        var flipped = bytes.ToArray();
        flipped[flipped.Length / 2] ^= 0x01;
        cases.Add(("flipped", flipped, "wrong key or a damaged copy"));
        var header = bytes.ToArray();
        header[header.Length > 400 ? 150 : 30] ^= 0x01;
        cases.Add(("header", header, "wrong key or a damaged copy"));
        cases.Add(("truncated", bytes[..^40], "wrong key or a damaged copy"));
        cases.Add(("cut-in-two", bytes[..(bytes.Length / 2)], "wrong key or a damaged copy"));
        cases.Add(("not-age", Encoding.ASCII.GetBytes("this is not an age file\n"), "is not an age file"));
        cases.Add(("empty", [], "missing or empty"));
        foreach (var (name, content, message) in cases)
        {
            var directory = Path.Combine(chain.WorkDirectory, "damaged-" + name);
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, chain.SetName + ".tar.age");
            await File.WriteAllBytesAsync(file, content);
            var restored = await chain.NewRestoreDatabaseAsync();
            var (exit, output) = chain.RunDrill(file, chain.Identity, restored, withRecord: false);
            Assert.True(exit != 0, $"{name}: a damaged copy must not pass.\n{output}");
            Assert.True(output.Contains(message, StringComparison.Ordinal), $"{name}: expected '{message}'.\n{output}");
            Assert.Empty((await chain.SnapshotAsync(restored)).Tables);
        }

        // The size the worker recorded for the upload no longer matches: stopped before any decryption.
        var shorter = Path.Combine(chain.WorkDirectory, "damaged-record", chain.SetName + ".tar.age");
        Directory.CreateDirectory(Path.GetDirectoryName(shorter)!);
        await File.WriteAllBytesAsync(shorter, bytes[..^40]);
        var (recordExit, recordOutput) = chain.RunDrill(shorter, chain.Identity, await chain.NewRestoreDatabaseAsync(), withRecord: true);
        Assert.NotEqual(0, recordExit);
        Assert.Contains("does not match the worker's upload record", recordOutput, StringComparison.Ordinal);
    }

    [BackupChainFact]
    public async Task Chain_ACopyWhoseContentWasChangedBeforeEncryption_IsCaughtByTheChecksumsAndNotRestored()
    {
        // A validly encrypted copy (the owner's own recipient) of a set whose dump differs from its SHA256SUMS.
        var tamperedRoot = Path.Combine(chain.WorkDirectory, "tampered");
        var tamperedSet = Path.Combine(tamperedRoot, chain.SetName);
        BackupChainFixture.CopyDirectory(Path.Combine(chain.BackupRoot, chain.SetName), tamperedSet);
        await File.AppendAllTextAsync(Path.Combine(tamperedSet, "database.dump"), "tampered");
        var plainTar = Path.Combine(chain.WorkDirectory, "tampered.tar");
        var tar = chain.Run("tar", ["-C", BackupChainFixture.Posix(tamperedRoot), "-cf", BackupChainFixture.Posix(plainTar), chain.SetName]);
        Assert.True(tar.Exit == 0, tar.Output);
        var directory = Path.Combine(chain.WorkDirectory, "tampered-copy");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, chain.SetName + ".tar.age");
        await using (var output = File.Create(file))
            await new AgeCommandEncryptor(chain.AgeExecutable).EncryptAsync(chain.Recipient, async (plain, token) => await plain.WriteAsync(await File.ReadAllBytesAsync(plainTar, token), token), output, CancellationToken.None);

        var restored = await chain.NewRestoreDatabaseAsync();
        var (exit, text) = chain.RunDrill(file, chain.Identity, restored, withRecord: false);
        Assert.NotEqual(0, exit);
        Assert.Contains("do not match its SHA256SUMS", text, StringComparison.Ordinal);
        Assert.Empty((await chain.SnapshotAsync(restored)).Tables);
    }

    [BackupChainFact]
    public async Task Upload_AnIncompleteOrChangedLocalSetIsNeverSent()
    {
        var damages = new Dictionary<string, Action<string>>
        {
            ["dump-changed"] = set => File.AppendAllText(Path.Combine(set, "database.dump"), "x"),
            ["dump-missing"] = set => File.Delete(Path.Combine(set, "database.dump")),
            ["dump-truncated"] = set => File.WriteAllBytes(Path.Combine(set, "database.dump"), File.ReadAllBytes(Path.Combine(set, "database.dump"))[..10]),
            ["sums-missing"] = set => File.Delete(Path.Combine(set, "SHA256SUMS")),
            ["not-marked"] = set => File.Delete(Path.Combine(set, BackupSetDirectory.VerifiedMarker))
        };
        foreach (var (name, damage) in damages)
        {
            var root = Path.Combine(chain.WorkDirectory, "local-" + name);
            BackupChainFixture.CopyDirectory(Path.Combine(chain.BackupRoot, chain.SetName), Path.Combine(root, chain.SetName));
            damage(Path.Combine(root, chain.SetName));
            var (set, notes) = await new BackupSetDirectory(root).OpenNewestVerifiedAsync(CancellationToken.None);
            Assert.True(set is null, $"{name}: the damaged set must not be offered for upload.");
            Assert.True(notes.Any(note => note.StartsWith(chain.SetName, StringComparison.Ordinal)), $"{name}: the reason is named.");
        }
    }

    [BackupChainFact]
    public void Backup_ADatabaseThatCannotBeDumped_LeavesNoSetAndFailsLoudly()
    {
        var root = Path.Combine(chain.WorkDirectory, "backup-failing");
        Directory.CreateDirectory(root);
        var (exit, output) = chain.RunBackup(root, database: "chain_missing_" + Guid.NewGuid().ToString("N")[..8]);
        Assert.NotEqual(0, exit);
        Assert.Empty(Directory.GetDirectories(root, "20*"));
        Assert.Empty(Directory.GetDirectories(root, ".incomplete-*"));
        Assert.DoesNotContain("verified successfully", output, StringComparison.Ordinal);
    }
}

// B20: the fixture's clean-up, without a server or the backup tools (so these run in every unit run).
public sealed class BackupChainFixtureCleanupTests
{
    [Fact]
    public async Task CleaningUpAfterSkippedTestsDeletesNothingAndDoesNotFail() => await new BackupChainFixture().DisposeAsync();

    [Fact]
    public async Task TheFolderWithTheKeysGoesEvenWhenTheRolesCannotBeDropped()
    {
        var folder = Directory.CreateTempSubdirectory("backup-chain-cleanup-").FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "owner-key.txt"), "key");
        // No server was ever set: opening the connection fails before PostgreSQL is reached.
        await Assert.ThrowsAnyAsync<Exception>(() => new BackupChainFixture { WorkDirectory = folder, RolesScenario = true }.DisposeAsync());
        Assert.False(Directory.Exists(folder));
    }
}

public sealed class BackupChainFactAttribute : FactAttribute
{
    public BackupChainFactAttribute()
    {
        if (!BackupChainFixture.Required && BackupChainFixture.MissingRequirement() is { } missing) Skip = missing;
    }
}

public sealed class BackupChainFixture : IAsyncLifetime
{
    public const int ProductRows = 3000;
    private const string DrillAppImage = "sha256:0000000000000000000000000000000000000000000000000000000000000001";
    private static readonly string[] Tools = ["bash", "sh", "age", "age-keygen", "pg_dump", "pg_restore", "psql", "tar", "sha256sum", "md5sum"];

    private readonly List<string> databases = [];
    private NpgsqlConnectionStringBuilder admin = new();

    public static bool Required => string.Equals(Environment.GetEnvironmentVariable("RAVENCIA_BACKUP_CHAIN_REQUIRED"), "true", StringComparison.Ordinal);

    public string WorkDirectory { get; internal set; } = string.Empty;
    public string BackupRoot { get; private set; } = string.Empty;
    public string SetName { get; private set; } = string.Empty;
    public string BackupOutput { get; private set; } = string.Empty;
    public string SourceDatabase { get; private set; } = string.Empty;
    // True when the source database carries GRANTs for the production roles and those roles are gone from the cluster
    // before every restore, as in a new cluster.
    public bool RolesScenario { get; internal set; }
    private static readonly string[] DumpRoles = ["marketplacehub_owner", "marketplacehub_app", "ravencia_ro"];
    public string AgeExecutable { get; private set; } = "age";
    public string Identity { get; private set; } = string.Empty;
    public string WrongIdentity { get; private set; } = string.Empty;
    public string Recipient { get; private set; } = string.Empty;
    public string CopyFile { get; private set; } = string.Empty;
    private string CopyMd5 { get; set; } = string.Empty;
    private long CopySize { get; set; }

    private string repositoryRoot = string.Empty;
    private string stubBin = string.Empty;
    private string fakeVolumes = string.Empty;

    // Null when the chain can run here.
    public static string? MissingRequirement()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")))
            return "The backup chain test needs MARKETPLACEHUB_TEST_CONNECTION (a PostgreSQL 18 server and a role that may create databases).";
        var missing = Tools.Where(tool => Which(tool) is null).ToList();
        return missing.Count == 0 ? null : $"The backup chain test needs {string.Join(", ", missing)} on PATH (Linux CI: Validate's backup-chain job).";
    }

    public async Task InitializeAsync()
    {
        if (MissingRequirement() is { } missing)
        {
            // Required (CI): a missing tool is a failure, never a silent skip.
            throw new InvalidOperationException(missing);
        }

        repositoryRoot = FindRepositoryRoot();
        admin = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")) { Pooling = false };
        WorkDirectory = Path.Combine(Path.GetTempPath(), "ravencia-backup-chain", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(WorkDirectory);
        BackupRoot = Path.Combine(WorkDirectory, "backups");
        Directory.CreateDirectory(BackupRoot);
        AgeExecutable = Which("age")!;

        // Keys exist only for this run, in the work directory; nothing is written to the repository.
        Identity = Path.Combine(WorkDirectory, "owner-key.txt");
        WrongIdentity = Path.Combine(WorkDirectory, "other-key.txt");
        var keygen = Which("age-keygen")!;
        Recipient = GenerateKey(keygen, Identity).Trim();
        var other = GenerateKey(keygen, WrongIdentity).Trim();
        Assert.NotEqual(Recipient, other);

        SourceDatabase = await CreateDatabaseAsync("chain_src");
        await SeedAsync(SourceDatabase);
        await SeedRolesAsync(SourceDatabase);

        var (exit, output) = RunBackup(BackupRoot, SourceDatabase);
        BackupOutput = output;
        if (exit != 0) throw new InvalidOperationException("backup.sh failed:\n" + output);
        SetName = Directory.GetDirectories(BackupRoot, "20*").Select(Path.GetFileName).Single()!;
        await HideRolesFromTheRestoreClusterAsync();

        // The worker's own steps: the verified set, streamed as tar through age to the (fake) Drive.
        var (set, notes) = await new BackupSetDirectory(BackupRoot).OpenNewestVerifiedAsync(CancellationToken.None);
        Assert.True(set is not null, "The set backup.sh wrote must pass the worker's check: " + string.Join(" ", notes));
        var drive = new FakeGoogleDrive();
        DriveObject uploaded;
        await using (set)
        {
            Assert.Equal(SetName, set.Name);
            var encryptor = new AgeCommandEncryptor(AgeExecutable);
            uploaded = await drive.UploadAsync("access", "folder", OffsiteBackupRules.ObjectName(set.Name),
                (output, token) => encryptor.EncryptAsync(Recipient, (plain, inner) => set.WriteTarAsync(plain, inner), output, token), CancellationToken.None);
        }
        // "Download": what Drive holds, written to a file named as on Drive.
        var downloads = Path.Combine(WorkDirectory, "downloads");
        Directory.CreateDirectory(downloads);
        CopyFile = Path.Combine(downloads, OffsiteBackupRules.ObjectName(SetName));
        await File.WriteAllBytesAsync(CopyFile, drive.Uploaded[uploaded.Name]);
        CopySize = new FileInfo(CopyFile).Length;
        CopyMd5 = Convert.ToHexStringLower(MD5.HashData(await File.ReadAllBytesAsync(CopyFile)));
        Assert.Equal((uploaded.Size, uploaded.Md5), (CopySize, CopyMd5));
        Assert.StartsWith("age-encryption.org/v1", Encoding.ASCII.GetString(await File.ReadAllBytesAsync(CopyFile), 0, 21), StringComparison.Ordinal);

        // The stub docker and the restore step of the drill (tests/ops).
        stubBin = Path.Combine(WorkDirectory, "bin");
        fakeVolumes = Path.Combine(WorkDirectory, "volumes");
        Directory.CreateDirectory(stubBin);
        Directory.CreateDirectory(fakeVolumes);
        File.Copy(Path.Combine(repositoryRoot, "tests", "ops", "backup-chain-docker-stub.sh"), Path.Combine(stubBin, "docker"), overwrite: true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(stubBin, "docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public async Task DisposeAsync()
    {
        try
        {
            foreach (var database in databases)
            {
                try
                {
                    await using var connection = new NpgsqlConnection(admin.ConnectionString);
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", connection);
                    await command.ExecuteNonQueryAsync();
                }
                catch (NpgsqlException) { }
            }
            if (RolesScenario) await DropRolesAsync();
        }
        finally
        {
            // The folder holds this run's private keys: it goes whatever the database clean-up did. Skipped tests made none.
            if (WorkDirectory.Length > 0)
                try { Directory.Delete(WorkDirectory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ---- processes -------------------------------------------------------------------------------------------------

    public (int Exit, string Output) Run(string tool, IEnumerable<string> arguments, IDictionary<string, string>? environment = null) =>
        RunProcess(Which(tool) ?? tool, arguments, environment);

    // The real deploy/backup/backup.sh, run by sh as its shebang says, with the settings the container gets.
    public (int Exit, string Output) RunBackup(string backupRoot, string database)
    {
        var privateSource = Path.Combine(WorkDirectory, "private-source");
        Directory.CreateDirectory(Path.Combine(privateSource, "files"));
        Directory.CreateDirectory(Path.Combine(privateSource, "dp-keys"));
        File.WriteAllText(Path.Combine(privateSource, "dp-keys", "key.xml"), "<key/>");
        var passwordFile = Path.Combine(WorkDirectory, "postgres_password.txt");
        File.WriteAllText(passwordFile, admin.Password ?? string.Empty);
        var environment = new Dictionary<string, string>
        {
            ["BACKUP_ROOT"] = Posix(backupRoot),
            ["PRIVATE_SOURCE_ROOT"] = Posix(privateSource),
            ["POSTGRES_PASSWORD_FILE"] = Posix(passwordFile),
            ["BACKUP_FORCE"] = "true",
            ["PGHOST"] = admin.Host ?? "localhost",
            ["PGPORT"] = admin.Port.ToString(CultureInfo.InvariantCulture),
            ["PGUSER"] = admin.Username ?? "postgres",
            ["PGDATABASE"] = database
        };
        return RunProcess(Which("sh")!, [Posix(Path.Combine(repositoryRoot, "deploy", "backup", "backup.sh"))], environment);
    }

    // The real deploy/backup/offsite-drill.sh restore, with a record line in the worker's format when asked.
    public (int Exit, string Output) RunDrill(string copy, string identity, string restoreDatabase, bool withRecord)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var record = withRecord ? $"true|{now - 3600}|{SetName}|{CopySize}|{CopyMd5}|0||1|{now}" : string.Empty;
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = stubBin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["FAKE_VOLUMES"] = Posix(fakeVolumes),
            ["RAVENCIA_OFFSITE_DRILL_BACKUP_ROOT"] = Posix(BackupRoot),
            ["RAVENCIA_OFFSITE_DRILL_RECORD"] = record,
            ["RAVENCIA_OFFSITE_DRILL_APP_IMAGE"] = DrillAppImage,
            ["RAVENCIA_OFFSITE_DRILL_RESTORE"] = Posix(Path.Combine(repositoryRoot, "tests", "ops", "backup-chain-restore.sh")),
            ["CHAIN_RESTORE_DB"] = restoreDatabase,
            ["PGHOST"] = admin.Host ?? "localhost",
            ["PGPORT"] = admin.Port.ToString(CultureInfo.InvariantCulture),
            ["PGUSER"] = admin.Username ?? "postgres",
            ["PGPASSWORD"] = admin.Password ?? string.Empty,
            ["TMPDIR"] = Posix(Path.Combine(WorkDirectory, "tmp"))
        };
        Directory.CreateDirectory(Path.Combine(WorkDirectory, "tmp"));
        return RunProcess(Which("bash")!, [Posix(Path.Combine(repositoryRoot, "deploy", "backup", "offsite-drill.sh")), "restore", Posix(copy), Posix(identity)], environment);
    }

    private static (int Exit, string Output) RunProcess(string fileName, IEnumerable<string> arguments, IDictionary<string, string>? environment)
    {
        var start = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null) foreach (var (key, value) in environment) start.Environment[key] = value;
        using var process = Process.Start(start)!;
        var output = new StringBuilder();
        var standard = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{Path.GetFileName(fileName)} did not finish in 3 minutes.");
        }
        output.Append(standard.Result).Append(error.Result);
        // A failing command says which one, with its exit code, after its stdout and stderr.
        if (process.ExitCode != 0) output.Append($"\n[{Path.GetFileName(fileName)} {string.Join(' ', start.ArgumentList.Take(3))} ... exited with code {process.ExitCode}]");
        return (process.ExitCode, output.ToString());
    }

    private static string GenerateKey(string keygen, string file)
    {
        var generated = RunProcess(keygen, ["-o", file], null);
        Assert.Equal(0, generated.Exit);
        var recipient = RunProcess(keygen, ["-y", file], null);
        Assert.Equal(0, recipient.Exit);
        return recipient.Output;
    }

    // ---- roles -----------------------------------------------------------------------------------------------------
    // The production dump carries GRANTs and default privileges for roles that live in the cluster (RUNBOOK-GERI-ALMA section 7,
    // install-readonly-db-role.sh). A restore into a new cluster has none of them: after the backup the source's roles are
    // renamed away, so the restore scripts must create them (deploy/backup/restore-roles.sql) or pg_restore stops.
    private async Task SeedRolesAsync(string database)
    {
        await using var probe = await OpenAsync("postgres");
        await using (var exists = new NpgsqlCommand("SELECT count(*) FROM pg_roles WHERE rolname = ANY(@names)", probe))
        {
            exists.Parameters.AddWithValue("names", DumpRoles);
            if ((long)(await exists.ExecuteScalarAsync())! > 0) return;
        }
        RolesScenario = true;
        try
        {
            foreach (var role in DumpRoles)
            {
                await using var create = new NpgsqlCommand($"CREATE ROLE {role} NOLOGIN", probe);
                await create.ExecuteNonQueryAsync();
            }
            await GrantToRolesAsync(database);
        }
        catch (PostgresException)
        {
            // A role without the right to create roles (a developer's server): the scenario is left out.
            await DropRolesAsync();
            RolesScenario = false;
        }
    }

    private async Task GrantToRolesAsync(string database)
    {
        await using var connection = await OpenAsync(database);
        await using var grants = new NpgsqlCommand("""
            GRANT USAGE ON SCHEMA iam, catalog TO ravencia_ro, marketplacehub_app;
            GRANT SELECT (id, name) ON iam.tenants TO ravencia_ro;
            GRANT SELECT ON catalog.products TO ravencia_ro;
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA catalog TO marketplacehub_app;
            ALTER DEFAULT PRIVILEGES FOR ROLE marketplacehub_owner GRANT SELECT ON TABLES TO ravencia_ro;
            ALTER DEFAULT PRIVILEGES FOR ROLE marketplacehub_owner GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO marketplacehub_app;
            """, connection);
        await grants.ExecuteNonQueryAsync();
    }

    private async Task HideRolesFromTheRestoreClusterAsync()
    {
        if (!RolesScenario) return;
        await using var connection = await OpenAsync("postgres");
        foreach (var role in DumpRoles)
        {
            await using var rename = new NpgsqlCommand($"ALTER ROLE {role} RENAME TO {role}_src", connection);
            await rename.ExecuteNonQueryAsync();
        }
    }

    private async Task DropRolesAsync()
    {
        try
        {
            await using var connection = await OpenAsync("postgres");
            foreach (var role in DumpRoles.Concat(DumpRoles.Select(role => role + "_src")))
            {
                await using var drop = new NpgsqlCommand($"DROP ROLE IF EXISTS {role}", connection);
                await drop.ExecuteNonQueryAsync();
            }
        }
        catch (NpgsqlException) { }
    }

    public async Task<string> QueryAsync(string database, string sql)
    {
        await using var connection = await OpenAsync(database);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    // ---- databases -------------------------------------------------------------------------------------------------

    public async Task<string> NewRestoreDatabaseAsync() => await CreateDatabaseAsync("chain_restore");

    private async Task<string> CreateDatabaseAsync(string prefix)
    {
        var name = $"{prefix}_{Guid.NewGuid():N}"[..28];
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
        await command.ExecuteNonQueryAsync();
        databases.Add(name);
        return name;
    }

    private async Task<NpgsqlConnection> OpenAsync(string database)
    {
        var builder = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = database, Pooling = false };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    // Three tables in two schemas with keys, an index, a jsonb column, non-ASCII text, a view and sequences.
    private async Task SeedAsync(string database)
    {
        await using var connection = await OpenAsync(database);
        const string sql = """
            CREATE SCHEMA iam;
            CREATE SCHEMA catalog;
            CREATE TABLE iam.tenants (id serial PRIMARY KEY, name text NOT NULL, created_at timestamptz NOT NULL);
            CREATE TABLE catalog.products (
              id bigserial PRIMARY KEY, tenant_id int NOT NULL REFERENCES iam.tenants (id), sku text NOT NULL,
              price numeric(12,2) NOT NULL, attrs jsonb NOT NULL, note text);
            CREATE UNIQUE INDEX products_tenant_sku ON catalog.products (tenant_id, sku);
            CREATE TABLE catalog.stock_moves (id bigserial PRIMARY KEY, product_id bigint NOT NULL REFERENCES catalog.products (id), quantity int NOT NULL);
            CREATE VIEW catalog.product_totals AS SELECT tenant_id, count(*) AS products FROM catalog.products GROUP BY tenant_id;
            INSERT INTO iam.tenants (name, created_at)
              SELECT 'Mağaza ' || n, timestamptz '2026-01-01 00:00:00+00' + n * interval '1 day' FROM generate_series(1, 5) n;
            INSERT INTO catalog.products (tenant_id, sku, price, attrs, note)
              SELECT 1 + n % 5, 'SKU-' || lpad(n::text, 6, '0'), round((n * 1.37)::numeric, 2),
                     jsonb_build_object('renk', 'Şeftali ' || n % 7, 'beden', n % 4), CASE WHEN n % 10 = 0 THEN NULL ELSE 'Çağrı ığdır ' || n END
              FROM generate_series(1, 3000) n;
            INSERT INTO catalog.stock_moves (product_id, quantity) SELECT 1 + n % 3000, (n % 17) - 8 FROM generate_series(1, 6000) n;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public sealed record Snapshot(
        IReadOnlyList<string> Tables,
        IReadOnlyDictionary<string, long> RowCounts,
        IReadOnlyDictionary<string, string> Checksums,
        IReadOnlyList<string> Indexes,
        IReadOnlyList<string> Sequences);

    // Table count, row counts and one checksum per table (md5 of every row's text in key order), index definitions and the
    // sequences' positions of the application schemas.
    public async Task<Snapshot> SnapshotAsync(string database)
    {
        await using var connection = await OpenAsync(database);
        async Task<List<string>> Column(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();
            var values = new List<string>();
            while (await reader.ReadAsync()) values.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
            return values;
        }
        var tables = await Column("SELECT table_schema || '.' || table_name FROM information_schema.tables WHERE table_schema IN ('iam', 'catalog') AND table_type = 'BASE TABLE' ORDER BY 1");
        var counts = new Dictionary<string, long>();
        var checksums = new Dictionary<string, string>();
        foreach (var table in tables)
        {
            counts[table] = long.Parse((await Column($"SELECT count(*) FROM {table}")).Single(), CultureInfo.InvariantCulture);
            checksums[table] = (await Column($"SELECT coalesce(md5(string_agg(t::text, '|' ORDER BY t.id)), '') FROM {table} t")).Single();
        }
        var indexes = await Column("SELECT indexdef FROM pg_indexes WHERE schemaname IN ('iam', 'catalog') ORDER BY indexname");
        var sequences = new List<string>();
        foreach (var sequence in await Column("SELECT schemaname || '.' || sequencename FROM pg_sequences WHERE schemaname IN ('iam', 'catalog') ORDER BY 1"))
            sequences.Add(sequence + "=" + (await Column($"SELECT coalesce(last_value::text, 'null') FROM {sequence}")).Single());
        return new Snapshot(tables, counts, checksums, indexes, sequences);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    // The path as the shell scripts see it: forward slashes, and on Windows (Git Bash, local runs only) /c/dir instead of C:/dir,
    // which GNU tar would read as a host name.
    public static string Posix(string path)
    {
        var slashes = path.Replace('\\', '/');
        return slashes.Length > 2 && slashes[1] == ':' && char.IsAsciiLetter(slashes[0]) ? "/" + char.ToLowerInvariant(slashes[0]) + slashes[2..] : slashes;
    }

    public static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    }

    private static string? Which(string tool)
    {
        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", "" } : [""];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory.Trim('"'), tool + extension);
                if (File.Exists(candidate)) return candidate;
            }
        return null;
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) return directory.FullName;
        throw new InvalidOperationException("MarketplaceHub.sln not found above the test output.");
    }
}
