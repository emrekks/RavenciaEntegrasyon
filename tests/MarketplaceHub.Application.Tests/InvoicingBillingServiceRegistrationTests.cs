using System.Reflection;
using System.Security.Cryptography;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Faz B, first step: the classes behind the IInvoicingBillingService facade come from DI instead of the facade's own `new`.
// In the API's and the worker's composition, built with ValidateOnBuild and ValidateScopes, every class is registered once
// and scoped like the facade, a scope holds one of each, and the facade and its classes are wired exactly as the facade
// wired them before: the same AppDbContext, TimeProvider and ports everywhere, InvoiceJobCommands over the scope's
// InvoiceLineResolver, the review marks reading the scope's InvoiceWorkspaceReader, and the protectors under the same purposes.
public sealed class InvoicingBillingServiceRegistrationTests
{
    private const string TaxPurposeBefore = "MarketplaceHub.InvoiceTaxIdentity.v1";
    private const string PartyPurposeBefore = "MarketplaceHub.InvoicePartySnapshot.v1";

    private static readonly Type[] FamilyTypes =
    [
        typeof(IInvoicingBillingService), typeof(InvoiceLineResolver), typeof(InvoiceJobCommands), typeof(InvoiceLinkRevocationService),
        typeof(InvoiceWorkspaceReader), typeof(InvoiceReviewMarkService), typeof(InvoiceReturnMoveService), typeof(InvoiceDraftService),
        typeof(InvoiceWorkspaceWorkflow), typeof(InvoiceOwnerStatements)
    ];

    [Fact]
    public void WorkerCompositionBuildsTheFamilyPerScope()
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-invoicing-di", Guid.NewGuid().ToString("N"));
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AppDb"] = "Host=127.0.0.1;Port=1;Database=unreachable;Username=none;Password=none;Timeout=1",
            ["Security:CredentialKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
            ["Storage:Root"] = Path.Combine(root, "files"),
            ["DataProtection:KeysRoot"] = Path.Combine(root, "keys")
        });
        // What the worker's Program registers around the family (Worker/Program.cs): the infrastructure and the lease pool.
        builder.Services.AddMarketplaceInfrastructure(builder.Configuration);
        builder.Services.AddLeaseControlDatabase(builder.Configuration);
        builder.Services.RemoveAll<TenantFilterShadow>();
        builder.Services.AddSingleton(TenantFilterShadowTestSupport.Shared);
        AssertRegisteredScoped(builder.Services);
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));
        using var host = builder.Build();
        AssertWiring(host.Services);
    }

    [Fact]
    public void ApiCompositionBuildsTheFamilyPerScope()
    {
        using var api = new ValidatingApiHost();
        var services = api.Services;
        Assert.NotNull(api.Registrations);
        AssertRegisteredScoped(api.Registrations!);
        AssertWiring(services);
    }

    private static void AssertRegisteredScoped(IServiceCollection services)
    {
        foreach (var type in FamilyTypes)
        {
            var descriptor = Assert.Single(services, d => d.ServiceType == type && !d.IsKeyedService);
            Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
        }
        foreach (var purpose in new[] { TaxPurposeBefore, PartyPurposeBefore })
        {
            var descriptor = Assert.Single(services, d => d.ServiceType == typeof(IDataProtector) && d.IsKeyedService && Equals(d.ServiceKey, purpose));
            Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
        }
    }

    private static void AssertWiring(IServiceProvider root)
    {
        // Scoped, not singleton or transient: not resolvable from the root (ValidateScopes), one per scope, another in the next.
        Assert.Throws<InvalidOperationException>(() => root.GetRequiredService<IInvoicingBillingService>());
        using var scope = root.CreateScope();
        using var other = root.CreateScope();
        var provider = scope.ServiceProvider;
        foreach (var type in FamilyTypes)
        {
            Assert.Same(provider.GetRequiredService(type), provider.GetRequiredService(type));
            Assert.NotSame(provider.GetRequiredService(type), other.ServiceProvider.GetRequiredService(type));
        }

        var facade = Assert.IsType<InvoicingBillingService>(provider.GetRequiredService<IInvoicingBillingService>());
        var db = provider.GetRequiredService<AppDbContext>();
        var clock = provider.GetRequiredService<TimeProvider>();
        var invoiceProvider = provider.GetRequiredService<IInvoiceProviderPort>();
        var lineResolver = provider.GetRequiredService<InvoiceLineResolver>();
        var jobCommands = provider.GetRequiredService<InvoiceJobCommands>();
        var linkRevocation = provider.GetRequiredService<InvoiceLinkRevocationService>();
        var reader = provider.GetRequiredService<InvoiceWorkspaceReader>();
        var reviewMarks = provider.GetRequiredService<InvoiceReviewMarkService>();
        var returnMoves = provider.GetRequiredService<InvoiceReturnMoveService>();
        var drafts = provider.GetRequiredService<InvoiceDraftService>();
        var workflow = provider.GetRequiredService<InvoiceWorkspaceWorkflow>();
        var ownerStatements = provider.GetRequiredService<InvoiceOwnerStatements>();
        var taxProtector = provider.GetRequiredKeyedService<IDataProtector>(TaxPurposeBefore);
        var partyProtector = provider.GetRequiredKeyedService<IDataProtector>(PartyPurposeBefore);

        // The facade holds the scope's instances.
        Assert.Same(db, Field(facade, "db"));
        Assert.Same(provider.GetRequiredService<CursorCodec>(), Field(facade, "cursors"));
        Assert.Same(jobCommands, Field(facade, "_jobCommands"));
        Assert.Same(linkRevocation, Field(facade, "_linkRevocation"));
        Assert.Same(reader, Field(facade, "_workspaceReader"));
        Assert.Same(reviewMarks, Field(facade, "_reviewMarks"));
        Assert.Same(returnMoves, Field(facade, "_returnMoves"));
        Assert.Same(drafts, Field(facade, "_drafts"));
        Assert.Same(workflow, Field(facade, "_workflow"));
        Assert.Same(ownerStatements, Field(facade, "_ownerStatements"));

        // Every class works over the scope's one DbContext and clock.
        foreach (var instance in new object[] { lineResolver, jobCommands, linkRevocation, reader, reviewMarks, returnMoves, drafts, workflow, ownerStatements })
        {
            Assert.Same(db, Captured(instance, "db"));
            Assert.Same(clock, Captured(instance, "timeProvider"));
        }

        // The edges the facade's constructor made, one by one.
        Assert.Same(invoiceProvider, Captured(lineResolver, "invoiceProvider"));
        Assert.Same(taxProtector, Captured(lineResolver, "taxProtector"));
        Assert.Same(provider.GetRequiredService<IPrivateFileStorage>(), Captured(jobCommands, "files"));
        Assert.Same(provider.GetRequiredService<IConfiguration>(), Captured(jobCommands, "configuration"));
        Assert.Same(lineResolver, Captured(jobCommands, "lineResolver"));
        Assert.Same(provider.GetRequiredService<IInvoiceMarketplacePort>(), Captured(linkRevocation, "marketplace"));
        Assert.Same(jobCommands, Captured(linkRevocation, "jobCommands"));
        var candidates = Assert.IsAssignableFrom<Delegate>(Captured(reviewMarks, "reviewCandidates"));
        Assert.Same(reader, candidates.Target);
        Assert.Equal(nameof(InvoiceWorkspaceReader.ReviewCandidatesAsync), candidates.Method.Name);
        Assert.Same(invoiceProvider, Captured(drafts, "invoiceProvider"));
        Assert.Same(partyProtector, Captured(drafts, "partyProtector"));
        Assert.Same(lineResolver, Captured(drafts, "lineResolver"));
        Assert.Same(jobCommands, Captured(drafts, "jobCommands"));
        Assert.Same(linkRevocation, Captured(drafts, "linkRevocation"));
        Assert.Same(reader, Captured(drafts, "workspaceReader"));
        Assert.Same(invoiceProvider, Captured(workflow, "invoiceProvider"));
        Assert.Same(partyProtector, Captured(workflow, "partyProtector"));
        Assert.Same(jobCommands, Captured(workflow, "jobCommands"));
        Assert.Same(drafts, Captured(workflow, "drafts"));
        Assert.Same(reader, Captured(workflow, "workspaceReader"));
        Assert.Same(invoiceProvider, Captured(ownerStatements, "invoiceProvider"));
        Assert.Same(jobCommands, Captured(ownerStatements, "jobCommands"));

        // The protectors open what the facade's protectors (made with the literal purposes) sealed, and only their own.
        var dataProtection = provider.GetRequiredService<IDataProtectionProvider>();
        Assert.Equal("tax", taxProtector.Unprotect(dataProtection.CreateProtector(TaxPurposeBefore).Protect("tax")));
        Assert.Equal("party", partyProtector.Unprotect(dataProtection.CreateProtector(PartyPurposeBefore).Protect("party")));
        Assert.ThrowsAny<CryptographicException>(() => partyProtector.Unprotect(taxProtector.Protect("tax")));
    }

    private static object? Field(object instance, string name) =>
        (instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{instance.GetType().Name} has no field {name}.")).GetValue(instance);

    // A primary-constructor parameter a class uses is kept in a compiler-made field named <name>P.
    private static object? Captured(object instance, string parameter) => Field(instance, $"<{parameter}>P");

    private sealed class ValidatingApiHost() : ApiTestHost("Host=127.0.0.1;Port=1;Database=unreachable;Username=none;Password=none;Timeout=1")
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
