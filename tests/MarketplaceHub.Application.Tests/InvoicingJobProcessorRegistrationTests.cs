using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static MarketplaceHub.Application.Tests.RegistrationTestHosts;

namespace MarketplaceHub.Application.Tests;

// Faz B, third step: the classes the invoicing job processor used to build with `new` (its follow-up jobs and due scan, and
// the due scan's follow-up jobs and refused-and-replaced watch) come from DI. In the API's and the worker's composition,
// built with ValidateOnBuild and ValidateScopes, the processor, the due scan and the watch are scoped (one a scope), and the
// follow-up jobs transient, so the processor, the due scan, the status read and the cancellation each hold their own; every one of them works over the
// scope's AppDbContext, TimeProvider and configuration, and the processor over the scope's ports.
public sealed class InvoicingJobProcessorRegistrationTests
{
    private static readonly Type[] ScopedTypes = [typeof(IInvoicingJobProcessor), typeof(InvoiceDueScan), typeof(InvoiceRejectedReplacementWatch), typeof(ManualOrderInvoiceDelivery),
        typeof(InvoiceDeliveryConfirmation), typeof(OneTimeInvoiceDeliveryAuthority), typeof(InvoiceDeliverySend), typeof(MarketplaceInvoiceDelivery),
        typeof(InvoiceReconcileJob), typeof(InvoiceCancellationJob)];

    [Fact]
    public void WorkerCompositionBuildsTheFamilyPerScope()
    {
        using var host = BuildWorkerHost(AssertRegistered);
        AssertWiring(host.Services);
    }

    [Fact]
    public void ApiCompositionBuildsTheFamilyPerScope()
    {
        using var api = new ValidatingApiHost();
        var services = api.Services;
        Assert.NotNull(api.Registrations);
        AssertRegistered(api.Registrations!);
        AssertWiring(services);
    }

    private static void AssertRegistered(IServiceCollection services)
    {
        foreach (var type in ScopedTypes)
            Assert.Equal(ServiceLifetime.Scoped, Assert.Single(services, d => d.ServiceType == type && !d.IsKeyedService).Lifetime);
        Assert.Equal(ServiceLifetime.Transient, Assert.Single(services, d => d.ServiceType == typeof(InvoiceFollowUpJobs) && !d.IsKeyedService).Lifetime);
    }

    private static void AssertWiring(IServiceProvider root)
    {
        Assert.Throws<InvalidOperationException>(() => root.GetRequiredService<IInvoicingJobProcessor>());
        using var scope = root.CreateScope();
        using var other = root.CreateScope();
        var provider = scope.ServiceProvider;
        foreach (var type in ScopedTypes)
        {
            Assert.Same(provider.GetRequiredService(type), provider.GetRequiredService(type));
            Assert.NotSame(provider.GetRequiredService(type), other.ServiceProvider.GetRequiredService(type));
        }

        var processor = Assert.IsType<InvoicingJobProcessor>(provider.GetRequiredService<IInvoicingJobProcessor>());
        var db = provider.GetRequiredService<AppDbContext>();
        var clock = provider.GetRequiredService<TimeProvider>();
        var configuration = provider.GetRequiredService<IConfiguration>();
        var dueScan = provider.GetRequiredService<InvoiceDueScan>();
        var watch = provider.GetRequiredService<InvoiceRejectedReplacementWatch>();
        var processorFollowUps = Assert.IsType<InvoiceFollowUpJobs>(Captured(processor, "followUpJobs"));
        var scanFollowUps = Assert.IsType<InvoiceFollowUpJobs>(Captured(dueScan, "followUpJobs"));

        // The processor: the scope's context, clock and ports, the scope's due scan, a follow-up jobs of its own.
        Assert.Same(db, Captured(processor, "db"));
        Assert.Same(clock, Captured(processor, "timeProvider"));
        Assert.Same(provider.GetRequiredService<IInvoiceProviderPort>(), Captured(processor, "provider"));
        Assert.Same(provider.GetRequiredService<IInvoiceMarketplacePort>(), Captured(processor, "marketplace"));
        Assert.Same(provider.GetRequiredService<IPrivateFileStorage>(), Captured(processor, "files"));
        Assert.Same(dueScan, Captured(processor, "dueScan"));

        // The manual-order delivery: the scope's own, over the scope's context, marketplace port and clock.
        var manualOrderDelivery = provider.GetRequiredService<ManualOrderInvoiceDelivery>();
        Assert.Same(manualOrderDelivery, Captured(processor, "manualOrderDelivery"));
        Assert.Same(db, Captured(manualOrderDelivery, "db"));
        Assert.Same(provider.GetRequiredService<IInvoiceMarketplacePort>(), Captured(manualOrderDelivery, "marketplace"));
        Assert.Same(clock, Captured(manualOrderDelivery, "timeProvider"));

        // The marketplace delivery: the scope's own, over the scope's context, marketplace port, clock, configuration and data
        // protection; it and its send share the scope's one confirmation.
        var marketplaceDelivery = provider.GetRequiredService<MarketplaceInvoiceDelivery>();
        var confirmation = provider.GetRequiredService<InvoiceDeliveryConfirmation>();
        var send = provider.GetRequiredService<InvoiceDeliverySend>();
        var oneTimeAuthority = provider.GetRequiredService<OneTimeInvoiceDeliveryAuthority>();
        Assert.Same(marketplaceDelivery, Captured(processor, "marketplaceDelivery"));
        foreach (var part in new object[] { marketplaceDelivery, confirmation, send })
        {
            Assert.Same(db, Captured(part, "db"));
            Assert.Same(provider.GetRequiredService<IInvoiceMarketplacePort>(), Captured(part, "marketplace"));
            Assert.Same(clock, Captured(part, "timeProvider"));
        }
        Assert.Same(db, Captured(oneTimeAuthority, "db"));
        Assert.Same(configuration, Captured(marketplaceDelivery, "configuration"));
        Assert.Same(provider.GetRequiredService<IDataProtectionProvider>(), Captured(marketplaceDelivery, "dataProtection"));
        Assert.Same(confirmation, Captured(marketplaceDelivery, "confirmation"));
        Assert.Same(send, Captured(marketplaceDelivery, "send"));
        Assert.Same(oneTimeAuthority, Captured(marketplaceDelivery, "oneTimeAuthority"));
        Assert.Same(confirmation, Captured(send, "confirmation"));

        // The status read and the cancellation: the scope's own, over the scope's context, provider port and clock, each with a
        // follow-up jobs of its own.
        var reconcileJob = provider.GetRequiredService<InvoiceReconcileJob>();
        var cancellationJob = provider.GetRequiredService<InvoiceCancellationJob>();
        Assert.Same(reconcileJob, Captured(processor, "reconcileJob"));
        Assert.Same(cancellationJob, Captured(processor, "cancellationJob"));
        foreach (var job in new object[] { reconcileJob, cancellationJob })
        {
            Assert.Same(db, Captured(job, "db"));
            Assert.Same(provider.GetRequiredService<IInvoiceProviderPort>(), Captured(job, "provider"));
            Assert.Same(clock, Captured(job, "timeProvider"));
        }
        var reconcileFollowUps = Assert.IsType<InvoiceFollowUpJobs>(Captured(reconcileJob, "followUpJobs"));
        var cancellationFollowUps = Assert.IsType<InvoiceFollowUpJobs>(Captured(cancellationJob, "followUpJobs"));

        // The due scan: the scope's context, clock and configuration, the scope's watch, a follow-up jobs of its own (four
        // follow-up jobs objects a scope, one for each class that queues them).
        Assert.Same(db, Captured(dueScan, "db"));
        Assert.Same(clock, Captured(dueScan, "timeProvider"));
        Assert.Same(configuration, Captured(dueScan, "configuration"));
        Assert.Same(watch, Captured(dueScan, "rejectedReplacementWatch"));
        InvoiceFollowUpJobs[] allFollowUps = [processorFollowUps, scanFollowUps, reconcileFollowUps, cancellationFollowUps];
        Assert.Equal(4, allFollowUps.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.Same(db, Captured(watch, "db"));
        foreach (var followUps in allFollowUps)
        {
            Assert.Same(db, Captured(followUps, "db"));
            Assert.Same(clock, Captured(followUps, "timeProvider"));
            Assert.Same(configuration, Captured(followUps, "configuration"));
        }

        // The other scope's processor has its own due scan and follow-up jobs.
        var otherProcessor = Assert.IsType<InvoicingJobProcessor>(other.ServiceProvider.GetRequiredService<IInvoicingJobProcessor>());
        Assert.NotSame(dueScan, Captured(otherProcessor, "dueScan"));
        Assert.NotSame(processorFollowUps, Captured(otherProcessor, "followUpJobs"));
        Assert.NotSame(manualOrderDelivery, Captured(otherProcessor, "manualOrderDelivery"));
        Assert.NotSame(marketplaceDelivery, Captured(otherProcessor, "marketplaceDelivery"));
        Assert.NotSame(reconcileJob, Captured(otherProcessor, "reconcileJob"));
        Assert.NotSame(cancellationJob, Captured(otherProcessor, "cancellationJob"));
    }
}
