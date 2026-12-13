using System.Text.Json;
using MarketplaceHub.Worker;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// WorkerJobDispatch's reading of an exception (moved out of Worker in class split W2), on the cases the older tests leave out:
// which InvalidOperationException counts as an infrastructure fault, and the results of the plain exception types.
// The hand-over to the runners is pinned in WorkerJobDispatchCharacterizationTests.
public sealed class WorkerJobDispatchTests
{
    [Theory]
    [InlineData("The connection is not open.")]
    [InlineData("Exception while connecting")]
    [InlineData("A TRANSIENT FAILURE happened")]
    public void AnInvalidOperationNamingAConnectionFaultIsAnInfrastructureFault(string message) =>
        Assert.True(WorkerJobDispatch.IsInfrastructureFault(new InvalidOperationException(message)));

    [Fact]
    public void AnInvalidOperationCausedByASocketOrTimeoutIsAnInfrastructureFault()
    {
        Assert.True(WorkerJobDispatch.IsInfrastructureFault(new InvalidOperationException("x", new IOException("y", new System.Net.Sockets.SocketException()))));
        Assert.True(WorkerJobDispatch.IsInfrastructureFault(new InvalidOperationException("x", new TimeoutException())));
        Assert.True(WorkerJobDispatch.IsInfrastructureFault(new InvalidOperationException("x") { Source = "Npgsql" }));
        Assert.True(WorkerJobDispatch.IsInfrastructureFault(new ObjectDisposedException("scope")));
    }

    [Fact]
    public void AnInvalidOperationAboutTheDataIsNoInfrastructureFault()
    {
        Assert.False(WorkerJobDispatch.IsInfrastructureFault(new InvalidOperationException("Sequence contains no elements")));
        Assert.False(WorkerJobDispatch.IsInfrastructureFault(new InvalidOperationException("x", new ArgumentException("y"))));
    }

    [Fact]
    public void PlainExceptionTypesGetTheirOwnResults()
    {
        var infrastructure = WorkerJobDispatch.ExceptionResult(new InvalidOperationException("The connection is broken\r\nagain"));
        Assert.Equal(JobCompletionKind.Retry, infrastructure.Kind);
        Assert.Equal("TRANSIENT_EXECUTION_FAILURE", infrastructure.ErrorCode);
        Assert.Contains("(InvalidOperationException: The connection is broken again)", infrastructure.ErrorSummary, StringComparison.Ordinal);

        var timeout = WorkerJobDispatch.ExceptionResult(new TimeoutException("slow"));
        Assert.Equal(JobCompletionKind.Retry, timeout.Kind);
        Assert.Equal("TRANSIENT_EXECUTION_FAILURE", timeout.ErrorCode);

        var json = WorkerJobDispatch.ExceptionResult(new JsonException("bad"));
        Assert.Equal(JobCompletionKind.Blocked, json.Kind);
        Assert.Equal("INVALID_JOB_STATE", json.ErrorCode);
        Assert.Equal(JobCompletionKind.Blocked, WorkerJobDispatch.ExceptionResult(new ArgumentException("bad")).Kind);
    }
}
