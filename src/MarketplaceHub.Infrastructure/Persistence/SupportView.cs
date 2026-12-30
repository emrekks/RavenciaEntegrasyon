using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Http;

namespace MarketplaceHub.Infrastructure.Persistence;

// The platform administrator looking at a firm's panel (SupportSessionService) changes nothing there. SupportSessionMiddleware lets only reads
// through; this is the second barrier, for a read that writes on its side or an endpoint somebody marks wrongly: every connection such a
// request opens, in whichever scope, is read only at the server (25006), whether the write goes through SaveChanges, ExecuteUpdate or SQL.
// And no request leaves the server with the firm's keys: a read that would ask a marketplace or E-Faturam is stopped (NoOutgoingRequests).
public static class SupportView
{
    private static readonly AsyncLocal<bool> Open = new();

    /// <summary>Whether this flow answers a request of a support session.</summary>
    public static bool IsOpen => Open.Value;

    public static IDisposable Begin()
    {
        Open.Value = true;
        return new End();
    }

    /// <summary>Whether a barrier stopped it: the write of a read-only connection, or a request going out. Asked outside the flow that tried, so <see cref="IsOpen"/> says nothing here.</summary>
    public static bool Refused(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
            if (exception is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.ReadOnlySqlTransaction } or OutgoingRequestException) return true;
        return false;
    }

    private sealed class End : IDisposable
    {
        public void Dispose() => Open.Value = false;
    }

    /// <summary>A request that would have left the server while a firm's panel is only looked at.</summary>
    public sealed class OutgoingRequestException(string client) : InvalidOperationException($"No request is sent through '{client}' while a firm's panel is only looked at.");

    /// <summary>The outermost step of every named HTTP client, before its retries and its counters. open: clients that carry no key of the firm (the picture proxy).</summary>
    public sealed class NoOutgoingRequests(params string[] open) : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            if (!open.Contains(builder.Name, StringComparer.Ordinal)) builder.AdditionalHandlers.Insert(0, new Stop(builder.Name ?? string.Empty));
        };

        private sealed class Stop(string client) : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                IsOpen ? throw new OutgoingRequestException(client) : base.SendAsync(request, cancellationToken);
        }
    }

    // Set on the session, so a transaction the code opens itself is read only too; the pool clears it when the connection goes back (DISCARD ALL).
    internal sealed class ReadOnlyConnections : DbConnectionInterceptor
    {
        private const string ReadOnly = "SET default_transaction_read_only = on";

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            if (!IsOpen) return;
            using var command = Command(connection);
            command.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (!IsOpen) return;
            await using var command = Command(connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        private static DbCommand Command(DbConnection connection)
        {
            var command = connection.CreateCommand();
            command.CommandText = ReadOnly;
            return command;
        }
    }
}
