using System.Diagnostics;
using MarketplaceHub.Api.Common;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L34-05: an account-recovery command with a missing argument used to start a second API.
public sealed class CommandLineTests
{
    [Theory]
    [InlineData(true, "identity")]
    [InlineData(true, "identity", "reset-password", "owner@example.invalid")]
    [InlineData(true, "identity", "reset-password", "owner@example.invalid", "")]
    [InlineData(true, "identity", "reset-pasword", "owner@example.invalid", "reason")]
    [InlineData(true, "identity", "reset-mfa", "owner@example.invalid", "a", "reason", "without", "quotes")]
    [InlineData(true, "migrate", "--now")]
    [InlineData(false, "identity", "reset-mfa", "owner@example.invalid", "reason")]
    [InlineData(false, "identity", "reset-password", "owner@example.invalid", "reason")]
    [InlineData(false, "migrate")]
    [InlineData(false, "bootstrap")]
    [InlineData(false, "healthcheck")]
    [InlineData(false, "--urls", "http://127.0.0.1:0")]
    [InlineData(false)]
    [InlineData(false, "tenant", "list")]
    [InlineData(false, "tenant", "disable", "code", "reason")]
    [InlineData(false, "tenant", "enable", "code", "reason")]
    [InlineData(false, "secrets", "check")]
    [InlineData(true, "secrets")]
    [InlineData(true, "secrets", "check", "--all")]
    [InlineData(true, "tenant")]
    [InlineData(true, "tenant", "disable", "code")]
    [InlineData(true, "tenant", "delete", "code", "reason")]
    [InlineData(true, "tenants", "list")]
    [InlineData(true, "Tenant", "disable", "code", "reason")]
    [InlineData(false, "urls=http://127.0.0.1:0")]
    public void OnlyAnIncompleteCommandIsRefused(bool refused, params string[] args) => Assert.Equal(refused, CommandLine.Refusal(args) is not null);

    [Fact]
    public async Task TheProgramEndsWithTheUsage_InsteadOfStarting()
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in new[] { Path.Combine(AppContext.BaseDirectory, "MarketplaceHub.Api.dll"), "identity", "reset-password", "owner@example.invalid" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var error = await process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.Contains("identity reset-password <e-mail>", error, StringComparison.Ordinal);
            Assert.Equal(CommandLine.UsageExitCode, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
