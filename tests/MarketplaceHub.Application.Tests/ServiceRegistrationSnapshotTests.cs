using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What AddMarketplaceInfrastructure registers, in order: every service descriptor's position, lifetime, service type and
// how it is made (implementation type, instance type with its option name, or factory), for the default settings and for
// the switches that change the list (tenant filter shadow off, shared circuits on). A restructuring of the method keeps
// every line; a deliberate change updates the snapshot file (set MARKETPLACEHUB_UPDATE_SERVICE_SNAPSHOT=1 and run this
// test once).
public sealed class ServiceRegistrationSnapshotTests
{
    private const string SnapshotFile = "ServiceRegistrations.snapshot.txt";
    private const string WindowsOnlyService = "Microsoft.AspNetCore.DataProtection.IRegistryPolicyResolver";

    [Fact]
    public void RegistrationsMatchTheSnapshot()
    {
        var actual = new List<string> { "# defaults" };
        actual.AddRange(Describe(new Dictionary<string, string?>()));
        actual.Add("# tenant filter shadow off, shared circuits on");
        actual.AddRange(Describe(new Dictionary<string, string?>
        {
            [TenantFilterShadow.SwitchKey] = "false",
            [QueueResilienceSettings.SharedCircuitsKey] = "true"
        }));
        var path = Path.Combine(TestRepository.TestProject(), SnapshotFile);
        if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_UPDATE_SERVICE_SNAPSHOT") == "1")
        {
            File.WriteAllLines(path, actual);
            return;
        }
        var expected = File.ReadAllLines(path).Where(line => line.Length > 0).ToList();
        Assert.Equal(string.Join("\n", expected), string.Join("\n", actual));
    }

    private static IEnumerable<string> Describe(Dictionary<string, string?> switches)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:AppDb"] = "Host=localhost;Database=unused;Username=unused;Password=unused",
            ["Security:CredentialKey"] = Convert.ToBase64String(new byte[32]),
            ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
            ["DataProtection:KeysRoot"] = Path.Combine(Path.GetTempPath(), "marketplacehub-registration-snapshot-keys")
        };
        foreach (var (key, value) in switches) settings[key] = value;
        var services = new ServiceCollection();
        services.AddMarketplaceInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        // ASP.NET Data Protection adds its registry policy reader on Windows only (OperatingSystem.IsWindows()); it is left out
        // so the list, and every position in it, is the same on a Windows machine and on the Linux CI runner.
        return services.Where(descriptor => descriptor.ServiceType.FullName != WindowsOnlyService)
            .Select((descriptor, index) => $"{index}|{descriptor.Lifetime}|{Name(descriptor.ServiceType)}|{Source(descriptor)}");
    }

    private static string Source(ServiceDescriptor descriptor)
    {
        var key = descriptor.IsKeyedService ? $"key={descriptor.ServiceKey}|" : "";
        if (descriptor.IsKeyedService)
        {
            if (descriptor.KeyedImplementationType is { } keyedType) return key + "type:" + Name(keyedType);
            if (descriptor.KeyedImplementationInstance is { } keyedInstance) return key + Instance(keyedInstance);
            return key + "factory";
        }
        if (descriptor.ImplementationType is { } type) return "type:" + Name(type);
        if (descriptor.ImplementationInstance is { } instance) return Instance(instance);
        return "factory";
    }

    private static string Instance(object instance)
    {
        var name = instance.GetType().GetProperty("Name")?.GetValue(instance) as string;
        return "instance:" + Name(instance.GetType()) + (name is null ? "" : $"({name})");
    }

    private static string Name(Type type) =>
        !type.IsGenericType ? type.FullName ?? type.Name
            : $"{type.GetGenericTypeDefinition().FullName}<{string.Join(",", type.GetGenericArguments().Select(Name))}>";
}
