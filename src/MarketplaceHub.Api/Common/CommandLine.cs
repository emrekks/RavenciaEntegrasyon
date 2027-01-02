namespace MarketplaceHub.Api.Common;

// The administrative commands of the API's program (Program.cs). One that is misspelt or lacks an argument is refused: falling
// through would start a second API, which looks like a command still running.
public static class CommandLine
{
    public const int UsageExitCode = 2;

    // What to print instead of starting, or null when the arguments are a command or the server's own settings.
    public static string? Refusal(string[] args) => args switch
    {
        ["identity", "reset-mfa" or "reset-password", { Length: > 0 }, { Length: > 0 }] => null,
        ["tenant", "list"] or ["tenant", "disable" or "enable", { Length: > 0 }, { Length: > 0 }] => null,
        ["secrets", "check"] => null,
        ["migrate"] or ["bootstrap"] or ["healthcheck"] => null,
        ["identity", ..] => "Usage: identity reset-password <e-mail> \"<reason>\" | identity reset-mfa <e-mail> \"<reason>\". Nothing was changed.",
        ["tenant", ..] => "Usage: tenant list | tenant disable <code> \"<reason>\" | tenant enable <code> \"<reason>\". Nothing was changed.",
        ["secrets", ..] => "Usage: secrets check. Nothing was changed.",
        ["migrate" or "bootstrap" or "healthcheck", ..] => $"Usage: {args[0]} (no arguments). Nothing was changed.",
        // A misspelt first word; the server's own settings are "--name value" or "name=value".
        [{ Length: > 0 } first, ..] when !first.StartsWith('-') && !first.StartsWith('/') && !first.Contains('=') =>
            $"Unknown command: {first}. Known: identity, tenant, secrets, migrate, bootstrap, healthcheck. Nothing was changed.",
        _ => null
    };
}
