namespace MarketplaceHub.Infrastructure.Persistence;

// Every table of the database and how a row of it belongs to a workspace: deploy/backup/tenant-tables.txt, the list a workspace's recovery
// goes by on the server (extract-tenant.sh), embedded so that its permanent deletion goes by the same one (tenant plan 6.1 and 6.2).
internal static class TenantTables
{
    internal const string Tenants = "iam.tenants", Memberships = "iam.tenant_memberships", AuditLogs = "ops.audit_logs", Webhooks = "integration.webhook_subscriptions";

    // Key: tenant, connection, job, user, self or none (the file explains them).
    internal sealed record Table(string Name, string Key);

    internal static readonly IReadOnlyList<Table> All = Read();

    private static List<Table> Read()
    {
        using var reader = new StreamReader(typeof(TenantTables).Assembly.GetManifestResourceStream("tenant-tables.txt") ?? throw new InvalidOperationException("The list of the workspaces' tables is not in the assembly."));
        var tables = new List<Table>();
        while (reader.ReadLine() is { } line)
            if (line.Length > 0 && line[0] != '#' && line.Split('|') is { Length: 4 } part) tables.Add(new(part[0], part[1]));
        return tables;
    }
}
