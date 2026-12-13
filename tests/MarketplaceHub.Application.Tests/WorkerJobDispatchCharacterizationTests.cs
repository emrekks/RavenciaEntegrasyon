using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Pins how the worker hands a leased job to its runner (DispatchAsync) before it leaves the Worker class (class split W2):
// which service each route resolves, which arguments it passes, and the results it makes itself. The route of every job
// type is pinned in WorkerJobRouteTests, the exception results in JobQueueAuditTests.
public sealed class WorkerJobDispatchCharacterizationTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Connection = Guid.NewGuid();
    private static readonly Guid JobId = Guid.NewGuid();

    private static LeasedJob Job(string jobType, string payload = "{}") => new(JobId, Tenant, Connection, jobType, payload, "corr-1", "lease-1");

    private static Task<JobExecutionResult> Dispatch(IServiceProvider services, LeasedJob job, CancellationToken cancellationToken) =>
        (Task<JobExecutionResult>)typeof(WorkerService).GetMethod("DispatchAsync", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [services, job, cancellationToken])!;

    [Fact]
    public async Task AnUnknownJobTypeIsDeadWithoutResolvingAnything()
    {
        var result = await Dispatch(new ServiceCollection().BuildServiceProvider(), Job("NOT_A_JOB_TYPE"), CancellationToken.None);

        Assert.Equal(JobCompletionKind.Dead, result.Kind);
        Assert.Equal("UNSUPPORTED_JOB_TYPE", result.ErrorCode);
        Assert.Equal("Unsupported job type: NOT_A_JOB_TYPE", result.ErrorSummary);
    }

    [Fact]
    public async Task AnImportJobWithoutAPayloadIsBlockedBeforeItsProcessorIsAskedFor()
    {
        var result = await Dispatch(new ServiceCollection().BuildServiceProvider(), Job("IMPORT_PREVIEW", "null"), CancellationToken.None);

        Assert.Equal(JobCompletionKind.Blocked, result.Kind);
        Assert.Equal("INVALID_IMPORT_PAYLOAD", result.ErrorCode);
        Assert.Equal("Import job payload could not be parsed.", result.ErrorSummary);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnImportJobGoesToTheImportProcessorWithItsSessionAndOperation(bool accepted)
    {
        var processor = Recording<IImportJobProcessor>.Create(_ => Task.FromResult(accepted));
        var session = Guid.NewGuid();
        using var cancel = new CancellationTokenSource();

        var result = await Dispatch(new ServiceCollection().AddSingleton(processor).BuildServiceProvider(),
            Job("IMPORT_APPLY", $$"""{"SessionId":"{{session}}","Operation":"apply"}"""), cancel.Token);

        var call = Assert.Single(((Recording<IImportJobProcessor>)(object)processor).Calls);
        Assert.Equal(nameof(IImportJobProcessor.ProcessAsync), call.Method);
        Assert.Equal([Tenant, session, "apply", cancel.Token], call.Arguments);
        if (accepted) Assert.Equal(JobExecutionResult.Success(), result);
        else
        {
            Assert.Equal(JobCompletionKind.Blocked, result.Kind);
            Assert.Equal("IMPORT_JOB_REJECTED", result.ErrorCode);
            Assert.Equal("Import operation was rejected by its current state or validation rules.", result.ErrorSummary);
        }
    }

    [Fact]
    public async Task AMarketplaceJobGoesToTheMarketplaceProcessorWithItsJobId()
    {
        var expected = JobExecutionResult.Retry("X", "y");
        var processor = Recording<IMarketplaceJobProcessor>.Create(_ => Task.FromResult(expected));
        var jobType = MarketplaceJobTypes.ProductApprovalReconcile;
        using var cancel = new CancellationTokenSource();

        var result = await Dispatch(new ServiceCollection().AddSingleton(processor).BuildServiceProvider(), Job(jobType, "{\"a\":1}"), cancel.Token);

        Assert.Same(expected, result);
        var call = Assert.Single(((Recording<IMarketplaceJobProcessor>)(object)processor).Calls);
        Assert.Equal([Tenant, Connection, jobType, "{\"a\":1}", "corr-1", cancel.Token, JobId], call.Arguments);
    }

    [Fact]
    public async Task AnInvoicingJobGoesToTheInvoicingProcessor()
    {
        var expected = JobExecutionResult.Success();
        var processor = Recording<IInvoicingJobProcessor>.Create(_ => Task.FromResult(expected));
        var jobType = InvoicingJobTypes.All.First();
        using var cancel = new CancellationTokenSource();

        var result = await Dispatch(new ServiceCollection().AddSingleton(processor).BuildServiceProvider(), Job(jobType, "{\"b\":2}"), cancel.Token);

        Assert.Same(expected, result);
        var call = Assert.Single(((Recording<IInvoicingJobProcessor>)(object)processor).Calls);
        Assert.Equal([Tenant, Connection, jobType, "{\"b\":2}", "corr-1", cancel.Token], call.Arguments);
    }

    [Fact]
    public async Task AFactoryResetGoesToTheResetServiceWithTheJobsIdAndPayload()
    {
        var expected = JobExecutionResult.Success();
        var reset = Recording<IPanelFactoryResetService>.Create(method => method.Name == nameof(IPanelFactoryResetService.RunAsync)
            ? Task.FromResult(expected)
            : throw new NotSupportedException(method.Name));
        using var cancel = new CancellationTokenSource();

        var result = await Dispatch(new ServiceCollection().AddSingleton(reset).BuildServiceProvider(), Job(PanelJobTypes.FactoryReset, "{\"c\":3}"), cancel.Token);

        Assert.Same(expected, result);
        var call = Assert.Single(((Recording<IPanelFactoryResetService>)(object)reset).Calls);
        Assert.Equal(nameof(IPanelFactoryResetService.RunAsync), call.Method);
        Assert.Equal([Tenant, JobId, "{\"c\":3}", cancel.Token], call.Arguments);
    }

    // The picture archive's runner is a concrete class: it is asked for by that type.
    [Fact]
    public async Task APictureArchiveJobAsksForTheArchiveRunner()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Dispatch(new ServiceCollection().BuildServiceProvider(), Job(ProductMediaJobTypes.Archive), CancellationToken.None));

        Assert.Contains("ProductMediaArchiveJobRunner", error.Message, StringComparison.Ordinal);
    }

    public class Recording<T> : DispatchProxy where T : class
    {
        public List<(string Method, object?[] Arguments)> Calls { get; } = [];
        private Func<MethodInfo, object?> answer = _ => null;

        public static T Create(Func<MethodInfo, object?> answer)
        {
            var proxy = DispatchProxy.Create<T, Recording<T>>();
            ((Recording<T>)(object)proxy).answer = answer;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add((targetMethod!.Name, args ?? []));
            return answer(targetMethod);
        }
    }
}
