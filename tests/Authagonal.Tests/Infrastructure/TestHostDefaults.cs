using System.Runtime.CompilerServices;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// Process-wide host settings applied before any test builds a host.
/// </summary>
internal static class TestHostDefaults
{
    /// <summary>
    /// Turns off configuration reload-on-change for every host this assembly builds.
    /// </summary>
    /// <remarks>
    /// The default host configuration adds appsettings.json with <c>reloadOnChange: true</c>, which
    /// registers a <c>FileSystemWatcher</c> — one inotify instance per host. This suite builds
    /// hundreds of <c>WebApplicationFactory</c> hosts, xUnit runs classes in parallel, and Linux caps
    /// <c>fs.inotify.max_user_instances</c> at 128 by default. Past that cap the host constructor
    /// throws IOException, and because it fails during construction every test in the affected class
    /// fails at once, in about a millisecond, with no relation to what it was testing.
    ///
    /// That is a nasty failure to diagnose: it looks exactly like a container or fixture problem, it
    /// moves between classes from run to run, and it disappears when you re-run the class in
    /// isolation — which is precisely the evidence you would use to call it an infrastructure flake
    /// and move on. Nothing in this suite watches configuration files, so the watchers are pure cost.
    /// </remarks>
    [ModuleInitializer]
    internal static void Initialize()
    {
        Environment.SetEnvironmentVariable("DOTNET_hostBuilder__reloadConfigOnChange", "false");
        Environment.SetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER", "true");

        AzureLoginGuard.Install();
    }
}

/// <summary>
/// Keeps the test process away from whatever Azure login the machine running it holds.
/// </summary>
/// <remarks>
/// The library builds <c>new DefaultAzureCredential()</c> whenever a table, blob or key vault URI is
/// configured, and that chain reads the process environment, the Azure CLI, the Azure Developer CLI,
/// PowerShell and the managed-identity endpoints. A suite run by a developer is run as someone with an
/// <c>az login</c> that reaches real subscriptions, so a test that configured such a URI by mistake
/// would not fail: it would quietly authenticate as that person. As the test process loads this puts a
/// directory of its own first on PATH holding <c>az</c>, <c>azd</c> and <c>pwsh</c> stand-ins that
/// record each call in <see cref="CallsLog"/> and exit non-zero, points <c>AZURE_CONFIG_DIR</c> at an
/// empty directory, removes every credential and managed-identity variable <c>DefaultAzureCredential</c>
/// reads, and points the pod-identity authority host (where its managed-identity probe goes when no
/// endpoint variable is set) at a closed loopback port. <c>AzureLoginGuardTests</c> shows the
/// credential finds no token.
/// </remarks>
internal static class AzureLoginGuard
{
    /// <summary>The variables <c>DefaultAzureCredential</c> and its members read to find a login or an identity endpoint.</summary>
    internal static readonly string[] RemovedVariables =
    [
        "AZURE_CLIENT_ID", "AZURE_CLIENT_SECRET", "AZURE_CLIENT_CERTIFICATE_PATH", "AZURE_CLIENT_CERTIFICATE_PASSWORD",
        "AZURE_TENANT_ID", "AZURE_USERNAME", "AZURE_PASSWORD", "AZURE_FEDERATED_TOKEN_FILE", "AZURE_AUTHORITY_HOST",
        "ARM_CLIENT_ID", "ARM_CLIENT_SECRET", "ARM_TENANT_ID", "ARM_SUBSCRIPTION_ID", "ARM_USE_MSI", "ARM_USE_OIDC",
        "IDENTITY_ENDPOINT", "IDENTITY_HEADER", "IDENTITY_SERVER_THUMBPRINT", "IMDS_ENDPOINT", "MSI_ENDPOINT", "MSI_SECRET",
    ];

    /// <summary>A loopback port nothing listens on (the discard port), so a managed-identity probe is refused at once.</summary>
    internal const string ClosedAuthorityHost = "http://127.0.0.1:9/";

    internal static readonly string[] StandInNames = ["az", "azd", "pwsh"];

    /// <summary>Directory of the stand-ins; first on PATH.</summary>
    internal static string BinDirectory { get; private set; } = "";

    /// <summary>Empty directory <c>AZURE_CONFIG_DIR</c> points at.</summary>
    internal static string ConfigDirectory { get; private set; } = "";

    /// <summary>One line per call a stand-in received: <c>name args</c>.</summary>
    internal static string CallsLog { get; private set; } = "";

    internal static void Install()
    {
        var root = Path.Combine(Path.GetTempPath(), $"authagonal-tests-azure-guard-{Environment.ProcessId}");
        BinDirectory = Path.Combine(root, "bin");
        ConfigDirectory = Path.Combine(root, "azure");
        CallsLog = Path.Combine(root, "calls.log");
        Directory.CreateDirectory(BinDirectory);
        if (Directory.Exists(ConfigDirectory)) Directory.Delete(ConfigDirectory, recursive: true);
        Directory.CreateDirectory(ConfigDirectory);
        File.WriteAllText(CallsLog, "");

        foreach (var name in StandInNames)
        {
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(Path.Combine(BinDirectory, name + ".cmd"), $"@echo off\r\necho {name} %* >> \"{CallsLog}\"\r\nexit /b 97\r\n");
            }
            else
            {
                var path = Path.Combine(BinDirectory, name);
                File.WriteAllText(path, $"#!/bin/sh\necho \"{name} $*\" >> \"{CallsLog}\"\nexit 97\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }

        var existing = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", string.IsNullOrEmpty(existing) ? BinDirectory : BinDirectory + Path.PathSeparator + existing);
        Environment.SetEnvironmentVariable("AZURE_CONFIG_DIR", ConfigDirectory);
        foreach (var variable in RemovedVariables) Environment.SetEnvironmentVariable(variable, null);
        Environment.SetEnvironmentVariable("AZURE_POD_IDENTITY_AUTHORITY_HOST", ClosedAuthorityHost);
    }
}
