using System.Diagnostics;
using Azure.Core;
using Azure.Identity;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

public class CredentialGuardTests
{
    private static readonly string[] UnsetVars =
    {
        "AZURE_CLIENT_ID", "AZURE_CLIENT_SECRET", "AZURE_TENANT_ID", "AZURE_CLIENT_CERTIFICATE_PATH",
        "AZURE_CLIENT_CERTIFICATE_PASSWORD", "AZURE_USERNAME", "AZURE_PASSWORD", "AZURE_FEDERATED_TOKEN_FILE",
        "AZURE_ADDITIONALLY_ALLOWED_TENANTS", "IDENTITY_ENDPOINT", "IDENTITY_HEADER",
        "IDENTITY_SERVER_THUMBPRINT", "IMDS_ENDPOINT", "MSI_ENDPOINT", "MSI_SECRET",
    };

    private static bool Canaries => !OperatingSystem.IsWindows();

    private static async Task<(int Exit, string Err)> Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var outT = p.StandardOutput.ReadToEndAsync();
        var errT = p.StandardError.ReadToEndAsync();
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { p.Kill(true); throw; }
        await outT;
        return (p.ExitCode, await errT);
    }

    private static string CallsLog() => File.ReadAllText(Path.Combine(CredentialGuard.GuardDirectory!, "calls.log"));

    [Theory]
    [InlineData("az", "account", "get-access-token")]
    [InlineData("azd", "auth", "token")]
    [InlineData("pwsh", "-NoProfile", "-Command", "Get-AzAccessToken")]
    public async Task Canary_answers_by_name_and_records_the_call(string tool, params string[] args)
    {
        if (!Canaries) return;
        var (exit, err) = await Run(tool, args);
        Assert.Equal(97, exit);
        Assert.Contains($"guard: {tool} is shut for this test run", err);
        Assert.Contains($" {tool} {string.Join(' ', args)}", CallsLog());
    }

    [Fact]
    public async Task Real_az_has_no_login_because_config_dir_is_empty()
    {
        var real = new[] { "/usr/bin/az", "/usr/local/bin/az", "/opt/az/bin/az" }.FirstOrDefault(File.Exists);
        if (real is null || OperatingSystem.IsWindows()) return;
        var (exit, _) = await Run(real, "account", "get-access-token");
        Assert.NotEqual(0, exit);
        Assert.NotEqual(97, exit);
    }

    [Fact]
    public async Task DefaultAzureCredential_finds_no_login()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var cred = new DefaultAzureCredential();
        var ex = await Record.ExceptionAsync(async () =>
            await cred.GetTokenAsync(new TokenRequestContext(new[] { "https://management.azure.com/.default" }), cts.Token));
        Assert.True(ex is CredentialUnavailableException or AuthenticationFailedException, ex?.ToString() ?? "no exception");
    }

    [Fact]
    public void Environment_is_as_the_guard_left_it()
    {
        foreach (var v in UnsetVars) Assert.Null(Environment.GetEnvironmentVariable(v));
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            Assert.False(((string)e.Key).StartsWith("ARM_", StringComparison.Ordinal), (string)e.Key);
        Assert.Equal("false", Environment.GetEnvironmentVariable("AZURE_CORE_COLLECT_TELEMETRY"));
        Assert.Equal("http://127.0.0.1:9/", Environment.GetEnvironmentVariable("AZURE_POD_IDENTITY_AUTHORITY_HOST"));

        Assert.NotNull(CredentialGuard.GuardDirectory);
        foreach (var name in new[] { "AZURE_CONFIG_DIR", "AZD_CONFIG_DIR" })
        {
            var d = Environment.GetEnvironmentVariable(name);
            Assert.False(string.IsNullOrEmpty(d));
            Assert.True(Directory.Exists(d));
            Assert.StartsWith(CredentialGuard.GuardDirectory!, d);
            // The CLIs may write logs here; what must never appear is a login or token cache.
            var names = Directory.GetFileSystemEntries(d!, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToList();
            Assert.DoesNotContain(names, n => n!.StartsWith("accessTokens", StringComparison.OrdinalIgnoreCase)
                || n.Contains("service_principal", StringComparison.OrdinalIgnoreCase)
                || n.Contains("msal", StringComparison.OrdinalIgnoreCase));
            // az creates an empty profile on first run; it must hold no subscription.
            var profile = Path.Combine(d!, "azureProfile.json");
            if (File.Exists(profile))
                Assert.DoesNotContain("\"id\"", File.ReadAllText(profile));
        }
        if (Canaries)
        {
            Assert.NotNull(CredentialGuard.CanaryBin);
            var path = Environment.GetEnvironmentVariable("PATH")!;
            Assert.StartsWith(CredentialGuard.CanaryBin! + Path.PathSeparator, path);
        }
    }
}
