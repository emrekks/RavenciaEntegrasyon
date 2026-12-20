using System.Text;
using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// DependencyInjection.ApplyFileBackedSecrets reads the app's own secrets from the files the deploy files name and nothing else
// (cloud session, 20 Dec 2026: the HTTPS proxy's 172 KB CA bundle in SSL_CERT_FILE was taken for an oversized secret and the API
// did not start). The variables come in through the environment provider as Compose gives them (Section__Key_FILE), under a
// prefix of this test's own, so no other test sees them.
public sealed partial class FileBackedSecretsTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("file-secrets-").FullName;
    private readonly string prefix = $"FBS{Guid.NewGuid():N}_";
    private readonly List<string> variables = [];

    [Fact]
    public void A_large_CA_bundle_in_SSL_CERT_FILE_is_no_secret_and_the_app_secrets_are_still_read()
    {
        var bundle = Write("ca-bundle.crt", CaBundle(172_084));
        Set("SSL_CERT_FILE", bundle);
        Set("NIX_SSL_CERT_FILE", bundle);
        Set("PIP_CONFIG_FILE", Path.Combine(folder, "missing", "pip.conf"));
        Set("FONTCONFIG_FILE", Path.Combine(folder, "missing", "fonts.conf"));
        Set("ConnectionStrings__AppDb_FILE", Write("app_db_connection", "Host=db;Database=app;Username=app;Password=secret-1\n"));
        Set("Security__CredentialKey_FILE", Write("credential_key", "  a2V5LWtleS1rZXk=  \n"));

        var configuration = Apply();

        Assert.Equal("Host=db;Database=app;Username=app;Password=secret-1", configuration["ConnectionStrings:AppDb"]);
        Assert.Equal("a2V5LWtleS1rZXk=", configuration["Security:CredentialKey"]);
        // The system variables stay what they were: paths, never read as a value of their own.
        Assert.Equal(bundle, configuration["SSL_CERT_FILE"]);
        Assert.Null(configuration["SSL_CERT"]);
        Assert.Null(configuration["NIX_SSL_CERT"]);
        Assert.Null(configuration["PIP_CONFIG"]);
        Assert.Null(configuration["FONTCONFIG"]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("too large")]
    public void A_secret_file_the_deploy_names_still_stops_the_start_when_it_is_unusable(string kind)
    {
        var path = kind switch
        {
            "missing" => Path.Combine(folder, "missing", "credential_key"),
            "empty" => Write("credential_key", ""),
            _ => Write("credential_key", new string('k', 65_537))
        };
        Set("Security__CredentialKey_FILE", path);

        var error = Assert.Throws<InvalidOperationException>(() => Apply());

        Assert.Equal("Secret file for Security:CredentialKey_FILE is missing or invalid.", error.Message);
    }

    // The list is exactly the secrets the deploy files hand to the API, the worker and their one-off containers as files (the
    // app's keys have a section: Section__Key_FILE; POSTGRES_PASSWORD_FILE is the database image's own, and
    // MARKETPLACEHUB_MIGRATE_DB_CONNECTION_FILE a Compose substitution). A new secret file in deploy/ without the list would be
    // ignored at start, a key on the list that deploy/ no longer gives would be dead.
    [Fact]
    public void The_list_is_the_secret_files_the_deploy_files_give_the_app()
    {
        var root = RepositoryRoot();
        var deployFiles = Directory.GetFiles(Path.Combine(root, "deploy", "compose"), "*.yaml")
            .Append(Path.Combine(root, "deploy", "backup", "restore-drill.sh"));
        var named = deployFiles.SelectMany(file => AppSecretFile().Matches(File.ReadAllText(file)))
            .Select(match => match.Groups["key"].Value.Replace("__", ":", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(named.Order(StringComparer.Ordinal), DependencyInjection.FileBackedSecrets.Order(StringComparer.Ordinal));
    }

    public void Dispose()
    {
        foreach (var name in variables) Environment.SetEnvironmentVariable(name, null);
        Directory.Delete(folder, recursive: true);
    }

    private IConfigurationRoot Apply()
    {
        var builder = new ConfigurationBuilder().AddEnvironmentVariables(prefix);
        DependencyInjection.ApplyFileBackedSecrets(builder);
        return builder.Build();
    }

    private void Set(string name, string value)
    {
        variables.Add(prefix + name);
        Environment.SetEnvironmentVariable(prefix + name, value);
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, content);
        return path;
    }

    // PEM blocks of made-up bytes up to the given size, as a distribution's CA bundle looks.
    private static string CaBundle(int size)
    {
        var text = new StringBuilder();
        var body = Convert.ToBase64String(Enumerable.Range(0, 900).Select(index => (byte)index).ToArray());
        while (text.Length < size) text.Append("-----BEGIN CERTIFICATE-----\n").Append(body).Append("\n-----END CERTIFICATE-----\n");
        return text.ToString();
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) return directory.FullName;
        throw new InvalidOperationException("MarketplaceHub.sln not found above the test output.");
    }

    [GeneratedRegex(@"\b(?<key>[A-Za-z][A-Za-z0-9]*(?:__[A-Za-z][A-Za-z0-9]*)+)_FILE\b")]
    private static partial Regex AppSecretFile();
}
