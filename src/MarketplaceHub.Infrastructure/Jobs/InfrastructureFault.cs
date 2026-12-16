using Npgsql;

namespace MarketplaceHub.Infrastructure.Jobs;

// A broken or closed database connection, a disposed service during shutdown and EF's transient-failure wrapper also arrive as an
// InvalidOperationException: they pass, so the job is tried again. One rule for the worker (WorkerJobDispatch, where it came from
// unchanged) and the invoice steps a request runs itself (InvoiceInlineRunner).
public static class InfrastructureFault
{
    private static readonly string[] ConnectionFaultMessages =
        ["connection is not open", "connection was closed", "connection is broken", "connection has been closed", "transient failure", "while reading from stream", "exception while connecting"];

    // An InvalidOperationException caused by the database connection or by shutdown, not by the job's data.
    public static bool Is(InvalidOperationException exception)
    {
        if (exception is ObjectDisposedException || string.Equals(exception.Source, "Npgsql", StringComparison.Ordinal)) return true;
        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
            if (inner is NpgsqlException or IOException or System.Net.Sockets.SocketException or TimeoutException or ObjectDisposedException) return true;
        return ConnectionFaultMessages.Any(text => exception.Message.Contains(text, StringComparison.OrdinalIgnoreCase));
    }
}
