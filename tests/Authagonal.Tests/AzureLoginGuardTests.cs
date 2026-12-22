using System.Diagnostics;
using Authagonal.Tests.Infrastructure;
using Azure.Core;
using Azure.Identity;

namespace Authagonal.Tests;

/// <summary>
/// The suite must not be able to reach the Azure login of whoever runs it (see <see cref="AzureLoginGuard"/>).
/// </summary>
public class AzureLoginGuardTests
{
    /// <summary>The calls the stand-ins recorded, each as <c>name args</c>.</summary>
    private static List<string> Calls() => File.ReadAllLines(AzureLoginGuard.CallsLog)
        // Outside Windows the canaries are CredentialGuard's, which put a timestamp before the name.
        .Select(line => (OperatingSystem.IsWindows() ? line : line[(line.IndexOf(' ') + 1)..]).TrimEnd())
        .ToList();

    [Fact]
    public void The_credential_variables_are_as_the_guard_left_them()
    {
        foreach (var variable in AzureLoginGuard.RemovedVariables)
            Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)), $"{variable} is set in the test process");

        Assert.Equal(AzureLoginGuard.ConfigDirectory, Environment.GetEnvironmentVariable("AZURE_CONFIG_DIR"));
        Assert.True(Directory.Exists(AzureLoginGuard.ConfigDirectory));
        // An az run may write logs here; what must never appear is a login or token cache.
        var names = Directory.GetFileSystemEntries(AzureLoginGuard.ConfigDirectory, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToList();
        Assert.DoesNotContain(names, n => n!.StartsWith("accessTokens", StringComparison.OrdinalIgnoreCase)
            || n.Contains("service_principal", StringComparison.OrdinalIgnoreCase)
            || n.Contains("msal", StringComparison.OrdinalIgnoreCase));
        // az creates an empty profile on first run; it must hold no subscription.
        var profile = Path.Combine(AzureLoginGuard.ConfigDirectory, "azureProfile.json");
        if (File.Exists(profile))
            Assert.DoesNotContain("\"id\"", File.ReadAllText(profile));
        Assert.Equal(AzureLoginGuard.ClosedAuthorityHost, Environment.GetEnvironmentVariable("AZURE_POD_IDENTITY_AUTHORITY_HOST"));
    }

    [Fact]
    public void The_stand_ins_are_first_on_PATH_and_exit_non_zero()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        Assert.Equal(AzureLoginGuard.BinDirectory, path.Split(Path.PathSeparator)[0]);

        foreach (var name in AzureLoginGuard.StandInNames)
        {
            var file = Path.Combine(AzureLoginGuard.BinDirectory, OperatingSystem.IsWindows() ? name + ".cmd" : name);
            Assert.True(File.Exists(file), $"{file} is missing");
            using var process = Process.Start(new ProcessStartInfo(file, "--guard-check") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            process.WaitForExit();
            Assert.NotEqual(0, process.ExitCode);
        }
        var calls = Calls();
        foreach (var name in AzureLoginGuard.StandInNames)
            Assert.Contains($"{name} --guard-check", calls);
    }

    [Fact]
    public async Task DefaultAzureCredential_built_as_the_library_builds_it_finds_no_login()
    {
        // The library calls `new Azure.Identity.DefaultAzureCredential()` with no options
        // (Authagonal.Server AuthagonalExtensions: table, blob and key-vault URIs).
        var credential = new DefaultAzureCredential();
        var context = new TokenRequestContext(["https://storage.azure.com/.default"]);
        // The managed-identity step probes the closed pod-identity authority host and retries (6 tries, about 50 s)
        // before it gives up, and DefaultAzureCredential stops there: the failure is its answer.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var timer = Stopwatch.StartNew();

        var thrown = await Assert.ThrowsAnyAsync<Exception>(async () => await credential.GetTokenAsync(context, cts.Token));

        timer.Stop();
        Assert.False(cts.IsCancellationRequested, "the credential did not fail on its own within 120 s");
        Assert.True(thrown is CredentialUnavailableException or AuthenticationFailedException,
            $"expected the credential to fail to authenticate, got {thrown.GetType().Name}: {thrown.Message}");
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(100), $"the credential took {timer.Elapsed.TotalSeconds:F1} s to fail");
    }

    [Fact]
    public async Task No_member_of_the_default_chain_other_than_managed_identity_finds_a_login()
    {
        // DefaultAzureCredential stops at the first member that fails rather than is unavailable, so the test above only
        // proves the managed-identity probe. Each later source is asked here on its own: all must fail, at once.
        var context = new TokenRequestContext(["https://storage.azure.com/.default"]);
        var members = new (string Name, TokenCredential Credential)[]
        {
            ("EnvironmentCredential", new EnvironmentCredential()),
            ("WorkloadIdentityCredential", new WorkloadIdentityCredential()),
            ("VisualStudioCredential", new VisualStudioCredential()),
            ("AzureCliCredential", new AzureCliCredential()),
            ("AzurePowerShellCredential", new AzurePowerShellCredential()),
            ("AzureDeveloperCliCredential", new AzureDeveloperCliCredential()),
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var (name, credential) in members)
        {
            var thrown = await Assert.ThrowsAnyAsync<Exception>(async () => await credential.GetTokenAsync(context, cts.Token));
            Assert.True(thrown is CredentialUnavailableException or AuthenticationFailedException, $"{name}: {thrown.GetType().Name}: {thrown.Message}");
        }

        // Other tests call the same stand-ins by name, so look for what these credentials send.
        var calls = Calls();
        Assert.Contains(calls, c => c.StartsWith("az ", StringComparison.Ordinal) && c.Contains("storage.azure.com", StringComparison.Ordinal));
        Assert.Contains(calls, c => c.StartsWith("azd ", StringComparison.Ordinal) && c.Contains("storage.azure.com", StringComparison.Ordinal));
        Assert.Contains(calls, c => c.StartsWith("pwsh ", StringComparison.Ordinal) && c.Contains("-EncodedCommand", StringComparison.Ordinal));
    }
}
