using System.Reflection;
using System.Security.Cryptography;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace MarketplaceHub.Application.Tests;

// The compositions the Faz B registration tests check a facade family in: the worker's (the infrastructure and the lease
// pool, as Worker/Program.cs registers them around the family) and the API's (ApiTestHost), both built with ValidateOnBuild
// and ValidateScopes, over a database that is never reached. Field and Captured read what an instance holds.
internal static class RegistrationTestHosts
{
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=unreachable;Username=none;Password=none;Timeout=1";

    // The worker's infrastructure; inspect sees the registrations before the container is built and validated.
    public static IHost BuildWorkerHost(Action<IServiceCollection> inspect, Action<IServiceCollection>? register = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-registration-di", Guid.NewGuid().ToString("N"));
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AppDb"] = Unreachable,
            ["Security:CredentialKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
            ["Storage:Root"] = Path.Combine(root, "files"),
            ["DataProtection:KeysRoot"] = Path.Combine(root, "keys")
        });
        builder.Services.AddMarketplaceInfrastructure(builder.Configuration);
        builder.Services.AddLeaseControlDatabase(builder.Configuration);
        builder.Services.RemoveAll<TenantFilterShadow>();
        builder.Services.AddSingleton(TenantFilterShadowTestSupport.Shared);
        register?.Invoke(builder.Services);
        inspect(builder.Services);
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));
        return builder.Build();
    }

    public static object? Field(object instance, string name) =>
        (instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{instance.GetType().Name} has no field {name}.")).GetValue(instance);

    // A primary-constructor parameter a class uses is kept in a compiler-made field named <name>P, or, when the class copies
    // it into a field of its own, in _name.
    public static object? Captured(object instance, string parameter) =>
        instance.GetType().GetField($"<{parameter}>P", BindingFlags.Instance | BindingFlags.NonPublic) is null
            ? Field(instance, "_" + parameter)
            : Field(instance, $"<{parameter}>P");

    // The API's composition with ValidateOnBuild and ValidateScopes; Registrations is a copy of its service list.
    public sealed class ValidatingApiHost() : ApiTestHost(Unreachable)
    {
        public IServiceCollection? Registrations { get; private set; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                var copy = new ServiceCollection();
                foreach (var descriptor in services) copy.Add(descriptor);
                Registrations = copy;
            });
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            });
            return base.CreateHost(builder);
        }
    }
}
