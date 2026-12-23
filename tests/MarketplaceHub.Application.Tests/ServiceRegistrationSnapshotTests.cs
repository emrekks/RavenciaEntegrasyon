using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What AddMarketplaceInfrastructure registers: every service descriptor's service type (and key), lifetime and how it is made
// (implementation type, instance type with its option name, or factory), for the default settings and for the switches that
// change the list (tenant filter shadow off, shared circuits on). A restructuring of the method keeps every line; a deliberate
// change updates the snapshot file (set MARKETPLACEHUB_UPDATE_SERVICE_SNAPSHOT=1 and run this test once; refused on CI).
// The lines carry no position: they are sorted by service type, so a new registration adds one line and two branches that each
// add a service merge without renumbering each other. The only order DI acts on is kept: the registrations of one service type
// (and key) stay in registration order, since the last one wins a single resolution and IEnumerable<T> (hosted services,
// options setups) runs them in that order.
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
            // As for the goldens (GoldenUpdatePolicy): nobody reads a file rewritten on CI, and writing compares nothing.
            Assert.False(string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase),
                $"{SnapshotFile} is not rewritten on CI (CI=true): write it locally, read the diff, commit it.");
            File.WriteAllLines(path, actual);
            return;
        }
        var expected = File.ReadAllLines(path).Where(line => line.Length > 0).ToList();
        Assert.True(expected.SequenceEqual(actual, StringComparer.Ordinal), Difference(expected, actual));
    }

    // Lines are compared as a multiset first (a registration lost or added); equal multisets that still differ have a service type
    // whose registrations changed order.
    private static string Difference(List<string> expected, List<string> actual)
    {
        var missing = Without(expected, actual);
        var added = Without(actual, expected);
        if (missing.Count == 0 && added.Count == 0)
            return $"{SnapshotFile}: the registrations of one service type changed order (the last one wins a single resolution).";
        return $"{SnapshotFile} differs; a deliberate change: run this test once with MARKETPLACEHUB_UPDATE_SERVICE_SNAPSHOT=1.\n"
            + string.Concat(missing.Select(line => $"- {line}\n")) + string.Concat(added.Select(line => $"+ {line}\n"));
    }

    private static List<string> Without(List<string> lines, List<string> other)
    {
        var left = other.GroupBy(line => line, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var line in lines)
        {
            if (left.TryGetValue(line, out var count) && count > 0) left[line] = count - 1;
            else result.Add(line);
        }
        return result;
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
        // so the list is the same on a Windows machine and on the Linux CI runner.
        // OrderBy is stable: the registrations of one service type keep their registration order.
        return services.Where(descriptor => descriptor.ServiceType.FullName != WindowsOnlyService)
            .Select(descriptor => (Service: Service(descriptor), Line: $"{Service(descriptor)}|{descriptor.Lifetime}|{Source(descriptor)}"))
            .OrderBy(entry => entry.Service, StringComparer.Ordinal)
            .Select(entry => entry.Line);
    }

    private static string Service(ServiceDescriptor descriptor) =>
        Name(descriptor.ServiceType) + (descriptor.IsKeyedService ? $"|key={descriptor.ServiceKey}" : "");

    private static string Source(ServiceDescriptor descriptor)
    {
        if (descriptor.IsKeyedService)
        {
            if (descriptor.KeyedImplementationType is { } keyedType) return "type:" + Name(keyedType);
            if (descriptor.KeyedImplementationInstance is { } keyedInstance) return Instance(keyedInstance);
            return "factory";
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
