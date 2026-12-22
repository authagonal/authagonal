using System.Diagnostics;
using Authagonal.Tests.Infrastructure;
using Azure.Core;
using Azure.Identity;

namespace Authagonal.Tests;

public class SuiteGuardTests
{
    public static IEnumerable<object[]> Commands() =>
    [
        ["az", "account show"],
        ["azd", "auth login --check-status"],
        ["kubectl", "config current-context"],
        ["gh", "auth status"],
        ["terraform", "version"],
        ["sqlcmd", "-?"],
        ["ssh", "-V"],
        ["systemctl", "status"],
        ["pwsh", "-NoProfile -Command exit 0"],
    ];

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task Cli_tools_resolve_to_blocking_canaries(string tool, string args)
    {
        if (OperatingSystem.IsWindows()) return;

        var psi = new ProcessStartInfo(tool, args)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        using var p = Process.Start(psi)!;
        var err = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();

        Assert.Equal(97, p.ExitCode);
        // CredentialGuard owns the az, azd and pwsh canaries when it has its canary directory.
        var expected = CredentialGuard.CanaryBin is not null && SuiteGuard.CredentialGuardTools.Contains(tool)
            ? $"guard: {tool} is shut for this test run"
            : $"canary: {tool} blocked by the Authagonal.Tests suite guard";
        Assert.Contains(expected, err);
    }

    [Fact]
    public async Task DefaultAzureCredential_gets_no_token()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        AccessToken? token = null;
        var ex = await Record.ExceptionAsync(async () =>
            token = await new DefaultAzureCredential().GetTokenAsync(
                new TokenRequestContext(["https://management.azure.com/.default"]), cts.Token));

        Assert.Null(token);
        Assert.True(ex is AuthenticationFailedException or CredentialUnavailableException,
            $"expected an authentication failure, got {ex?.GetType().FullName ?? "a token"}");
    }

    [Fact]
    public void Managed_identity_variables_are_unset_and_pod_identity_host_is_local()
    {
        foreach (var name in SuiteGuard.UnsetVariables)
            Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)), $"{name} is set");

        var host = Environment.GetEnvironmentVariable("AZURE_POD_IDENTITY_AUTHORITY_HOST");
        Assert.NotNull(host);
        Assert.StartsWith("http://127.0.0.1:", host);
        Assert.Equal("true", Environment.GetEnvironmentVariable("AWS_EC2_METADATA_DISABLED"));
        Assert.DoesNotContain("169.254.169.254", host);
    }

    [Fact]
    public void Aws_default_credential_chain_yields_nothing()
    {
        var ex = Record.Exception(() =>
        {
#pragma warning disable CS0618 // the SDK 4 default chain; its replacement resolves the same sources
            var credentials = Amazon.Runtime.FallbackCredentialsFactory.GetCredentials();
#pragma warning restore CS0618
            var immutable = credentials.GetCredentials();
            Assert.Fail($"AWS default chain produced credentials (access key id length {immutable.AccessKey?.Length})");
        });

        Assert.IsNotType<Xunit.Sdk.FailException>(ex);
        Assert.NotNull(ex);
    }
}
