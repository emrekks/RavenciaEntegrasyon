using System.Diagnostics;
using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Audit SEC-005: the read-only maintenance role (deploy/scripts/install-readonly-db-role.sh) reads every application
// table except its secret columns. A new column that looks like a secret (a password, token or code hash, a protected
// secret or credential) fails here until the script's list names it, or the allow-list below says why it is not one.
public sealed class ReadOnlyRoleSecretColumnsTests
{
    private static readonly Regex SecretLooking = new("(Password(Hash)?$|PasswordHash|Secret|TokenHash|Digest|SecurityStamp|ProtectedPayload|ApiKey|RefreshToken|PrivateKey|DeviceToken)", RegexOptions.CultureInvariant);

    // Columns that match the pattern but give nothing away.
    private static readonly HashSet<string> NotSecret = new(StringComparer.Ordinal)
    {
        // integration.jobs: a hash of the worker's in-memory lease token; it only lets the leasing worker finish its job.
        "integration.jobs.LeaseTokenHash",
    };

    private static string[] ScriptList(string name)
    {
        var script = File.ReadAllText(Path.Combine(TestRepository.Root(), "deploy", "scripts", "install-readonly-db-role.sh"));
        var match = Regex.Match(script, $@"^{name}=\(([^)]*)\)", RegexOptions.Multiline);
        Assert.True(match.Success, $"{name}=(...) not found in install-readonly-db-role.sh");
        return match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static List<string> ModelColumns()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").Options);
        var columns = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes())
        {
            var table = entity.GetTableName();
            if (table is null) continue;
            var store = StoreObjectIdentifier.Table(table, entity.GetSchema());
            foreach (var property in entity.GetProperties())
                if (property.GetColumnName(store) is { } column) columns.Add($"{entity.GetSchema() ?? "public"}.{table}.{column}");
        }
        return columns.Distinct().Order(StringComparer.Ordinal).ToList();
    }

    [Fact]
    public void EverySecretLookingColumn_IsHiddenFromTheReadOnlyRole()
    {
        var columns = ScriptList("secret_columns").ToHashSet(StringComparer.Ordinal);
        var tableColumns = ScriptList("secret_table_columns").ToHashSet(StringComparer.Ordinal);
        var uncovered = ModelColumns()
            .Where(full => SecretLooking.IsMatch(full[(full.LastIndexOf('.') + 1)..]))
            .Where(full => !columns.Contains(full[(full.LastIndexOf('.') + 1)..]) && !tableColumns.Contains(full) && !NotSecret.Contains(full))
            .ToList();
        Assert.Empty(uncovered);
    }

    [Fact]
    public void TheScriptsListsNameRealColumns()
    {
        var model = ModelColumns();
        var names = model.Select(full => full[(full.LastIndexOf('.') + 1)..]).ToHashSet(StringComparer.Ordinal);
        Assert.All(ScriptList("secret_columns"), column => Assert.Contains(column, names));
        Assert.All(ScriptList("secret_table_columns"), column => Assert.Contains(column, model));
        Assert.All(NotSecret, column => Assert.Contains(column, model));
    }

    // On Windows a bare "bash" is found first in System32 (the WSL launcher: with no distribution installed it prints its notice
    // and exits non-zero, which is what made this test fail there) or in WindowsApps. Git for Windows' bash is the one that runs
    // the repository's scripts, so it is looked up first; with none installed the test says so and fails (it never skips).
    internal static string BashExecutable()
    {
        if (!OperatingSystem.IsWindows()) return "bash";
        var roots = new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("LocalAppData") is { } local ? Path.Combine(local, "Programs") : null };
        foreach (var root in roots.Where(root => !string.IsNullOrEmpty(root)))
            foreach (var relative in new[] { @"Git\bin\bash.exe", @"Git\usr\bin\bash.exe" })
                if (File.Exists(Path.Combine(root!, relative))) return Path.Combine(root!, relative);
        throw new InvalidOperationException("Git for Windows' bash.exe was not found (Program Files\\Git\\bin\\bash.exe); the WSL launcher in System32 cannot run the repository's scripts. Install Git for Windows or run this test on Linux.");
    }

    internal static string PrintedSql()
    {
        var start = new ProcessStartInfo(BashExecutable()) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = TestRepository.Root() };
        start.ArgumentList.Add("deploy/scripts/install-readonly-db-role.sh");
        start.ArgumentList.Add("--print-sql");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("bash did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{start.FileName} exited with {process.ExitCode}: {error}{output}");
        // psql meta-commands (\set ON_ERROR_STOP) are psql's, not the server's.
        return string.Join('\n', output.Split('\n').Where(line => !line.StartsWith('\\')));
    }
}

[Collection("postgres-integration")]
public sealed class ReadOnlyRoleSecretColumnsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task TheRoleReadsOrdersButNotSecrets_AndARerunKeepsItSo()
    {
        var sql = ReadOnlyRoleSecretColumnsTests.PrintedSql();
        await using var db = fixture.CreateContext();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await connection.OpenAsync();
        for (var run = 0; run < 2; run++)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        async Task<bool> Check(string query)
        {
            await using var command = new NpgsqlCommand(query, connection);
            return (bool)(await command.ExecuteScalarAsync())!;
        }
        Assert.False(await Check("SELECT pg_has_role('ravencia_ro', 'pg_read_all_data', 'MEMBER')"));
        Assert.False(await Check("""SELECT has_column_privilege('ravencia_ro', 'iam.users', 'PasswordHash', 'SELECT')"""));
        Assert.False(await Check("""SELECT has_column_privilege('ravencia_ro', 'iam.users', 'SecurityStamp', 'SELECT')"""));
        Assert.False(await Check("""SELECT has_column_privilege('ravencia_ro', 'iam.user_sessions', 'TokenHash', 'SELECT')"""));
        Assert.False(await Check("""SELECT has_column_privilege('ravencia_ro', 'integration.platform_credentials', 'ProtectedPayload', 'SELECT')"""));
        Assert.False(await Check("""SELECT has_column_privilege('ravencia_ro', 'iam.user_tokens', 'Value', 'SELECT')"""));
        Assert.False(await Check("""SELECT has_column_privilege('ravencia_ro', 'ops.push_devices', 'DeviceToken', 'SELECT')"""));
        Assert.False(await Check("""SELECT has_column_privilege('ravencia_ro', 'ops.push_apns_credentials', 'ProtectedPrivateKey', 'SELECT')"""));
        Assert.True(await Check("""SELECT has_column_privilege('ravencia_ro', 'ops.push_devices', 'LastSeenAt', 'SELECT')"""));
        Assert.True(await Check("""SELECT has_column_privilege('ravencia_ro', 'iam.users', 'Email', 'SELECT')"""));
        Assert.True(await Check("""SELECT has_column_privilege('ravencia_ro', 'iam.user_sessions', 'ExpiresAt', 'SELECT')"""));
        Assert.True(await Check("""SELECT has_table_privilege('ravencia_ro', 'sales.orders', 'SELECT')"""));
        Assert.True(await Check("""SELECT has_table_privilege('ravencia_ro', 'integration.jobs', 'SELECT')"""));
        Assert.False(await Check("""SELECT has_table_privilege('ravencia_ro', 'sales.orders', 'INSERT')"""));
        Assert.False(await Check("""SELECT has_table_privilege('ravencia_ro', 'iam.users', 'SELECT')"""));
    }
}
