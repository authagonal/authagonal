using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// Shuts the test process, and every child it starts, out of the developer's cloud logins and a
/// host machine's managed identity. Runs before any test, so nothing a test builds
/// (<c>DefaultAzureCredential</c>, the AWS SDK, a spawned CLI) can act under a real identity.
/// Composes with <see cref="CredentialGuard"/>: that guard is installed first and owns the az, azd and
/// pwsh canaries, the Azure CLI config directory and the pod-identity host; this one adds the rest, and
/// the result is the same whichever module initializer the runtime calls first.
/// </summary>
internal static class SuiteGuard
{
    internal static readonly string[] CanaryTools =
        ["az", "azd", "kubectl", "gh", "terraform", "sqlcmd", "ssh", "systemctl", "pwsh"];

    /// <summary>The tools whose canary <see cref="CredentialGuard"/> writes when it has its canary directory.</summary>
    internal static readonly string[] CredentialGuardTools = ["az", "azd", "pwsh"];

    internal static readonly string[] UnsetVariables =
    [
        "IDENTITY_ENDPOINT", "IDENTITY_HEADER", "IDENTITY_SERVER_THUMBPRINT", "IMDS_ENDPOINT",
        "MSI_ENDPOINT", "MSI_SECRET",
        "AZURE_CLIENT_ID", "AZURE_CLIENT_SECRET", "AZURE_TENANT_ID", "AZURE_CLIENT_CERTIFICATE_PATH",
        "AZURE_CLIENT_CERTIFICATE_PASSWORD", "AZURE_FEDERATED_TOKEN_FILE", "AZURE_USERNAME", "AZURE_PASSWORD",
        "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "AWS_PROFILE", "AWS_ROLE_ARN",
        "AWS_WEB_IDENTITY_TOKEN_FILE", "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI", "AWS_CONTAINER_CREDENTIALS_FULL_URI",
    ];

    internal static string CanaryDirectory { get; private set; } = "";
    internal static string EmptyLoginDirectory { get; private set; } = "";

    // HOME is deliberately left alone: Testcontainers reads docker config from it.
    [ModuleInitializer]
    internal static void Initialize()
    {
        CredentialGuard.Install();

        var root = Path.Combine(Path.GetTempPath(), "authagonal-suiteguard-" + Guid.NewGuid().ToString("N"));
        EmptyLoginDirectory = Path.Combine(root, "empty-logins");
        Directory.CreateDirectory(EmptyLoginDirectory);

        foreach (var name in UnsetVariables)
            Environment.SetEnvironmentVariable(name, null);

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AZURE_CONFIG_DIR")))
            Environment.SetEnvironmentVariable("AZURE_CONFIG_DIR", EmptyLoginDirectory);
        Environment.SetEnvironmentVariable("KUBECONFIG", Path.Combine(EmptyLoginDirectory, "no-kubeconfig"));
        Environment.SetEnvironmentVariable("AWS_CONFIG_FILE", Path.Combine(EmptyLoginDirectory, "no-aws-config"));
        Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", Path.Combine(EmptyLoginDirectory, "no-aws-credentials"));
        Environment.SetEnvironmentVariable("GH_CONFIG_DIR", EmptyLoginDirectory);
        Environment.SetEnvironmentVariable("CLOUDSDK_CONFIG", EmptyLoginDirectory);

        // Azure.Identity's IMDS credential reads this in place of 169.254.169.254; a closed local port.
        // CredentialGuard sets it first; it is set here only when that guard could not.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AZURE_POD_IDENTITY_AUTHORITY_HOST")))
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            Environment.SetEnvironmentVariable("AZURE_POD_IDENTITY_AUTHORITY_HOST", $"http://127.0.0.1:{port}");
        }
        Environment.SetEnvironmentVariable("AWS_EC2_METADATA_DISABLED", "true");

        if (!OperatingSystem.IsWindows())
        {
            CanaryDirectory = Path.Combine(root, "canary-bin");
            Directory.CreateDirectory(CanaryDirectory);
            var baseBin = CredentialGuard.CanaryBin;
            foreach (var tool in CanaryTools)
            {
                if (baseBin is not null && CredentialGuardTools.Contains(tool))
                    continue;
                var path = Path.Combine(CanaryDirectory, tool);
                File.WriteAllText(path,
                    $"#!/bin/sh\necho \"canary: {tool} blocked by the Authagonal.Tests suite guard\" >&2\nexit 97\n");
                File.SetUnixFileMode(path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            var existing = Environment.GetEnvironmentVariable("PATH");
            var basePrefix = baseBin is null ? null : baseBin + Path.PathSeparator;
            string newPath;
            if (string.IsNullOrEmpty(existing))
                newPath = CanaryDirectory;
            else if (basePrefix is not null && existing.StartsWith(basePrefix, StringComparison.Ordinal))
                // CredentialGuard's canaries stay first on PATH; ours come straight after them.
                newPath = basePrefix + CanaryDirectory + Path.PathSeparator + existing[basePrefix.Length..];
            else
                newPath = CanaryDirectory + Path.PathSeparator + existing;
            Environment.SetEnvironmentVariable("PATH", newPath);
        }
    }
}
