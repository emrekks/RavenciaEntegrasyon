using Xunit;

namespace MarketplaceHub.Application.Tests;

// The statement trace of the invoice goldens (InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests.StatementTraceLine)
// must give the same line on every machine. On 15 Dec 2026 it hashed the raw SQL text: EF Core writes SQL with
// Environment.NewLine, so the goldens written on Windows (CRLF) failed on the Linux runners (LF) with only the hash differing.
public sealed class StatementTraceLineTests
{
    private const string Lf = "SELECT o.\"Id\", o.\"OrderNumber\"\nFROM sales.orders AS o\nWHERE o.\"TenantId\" = @tenantId AND o.\"Id\" = ANY (@orderIds)\nLIMIT 1";

    private static string Line(string sql) => InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests.StatementTraceLine(sql);

    [Fact]
    public void TheSameStatementWithCrLfAndWithLfIsTheSameLine()
    {
        var crlf = Lf.Replace("\n", "\r\n", StringComparison.Ordinal);
        Assert.NotEqual(Lf, crlf);
        Assert.Equal(Line(Lf), Line(crlf));
        // The line itself, hash included: what a Linux runner and a Windows machine must both write into a golden.
        Assert.Equal("5CDE6128CFCC SELECT o.\"Id\", o.\"OrderNumber\" FROM sales.orders AS o WHERE o.\"TenantId\" = @p0 AND o.\"Id\" ", Line(Lf));
    }

    [Fact]
    public void ParameterNamesDoNotChangeTheLineButTheStatementDoes()
    {
        var renamed = Lf.Replace("@tenantId", "@_8__locals1_tenantId", StringComparison.Ordinal).Replace("@orderIds", "@ids", StringComparison.Ordinal);
        Assert.Equal(Line(Lf), Line(renamed));
        // A parameter used twice keeps one number; a second parameter in its place is another statement.
        Assert.Equal(Line("SELECT @a, @b, @a"), Line("SELECT @x, @y, @x"));
        Assert.NotEqual(Line("SELECT @a, @b, @a"), Line("SELECT @a, @b, @c"));
        // A changed column, even past the words the line shows, changes the hash.
        Assert.NotEqual(Line(Lf), Line(Lf.Replace("LIMIT 1", "LIMIT 2", StringComparison.Ordinal)));
    }
}
