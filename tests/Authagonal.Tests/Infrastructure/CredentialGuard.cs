using System.Runtime.CompilerServices;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// Shuts every ambient Azure login for the test process and its children: canary az/azd/pwsh on PATH,
/// empty CLI config dirs, service principal / managed identity variables unset. Runs before any test.
/// Self-contained: this file is also compiled into another project.
/// </summary>
public static class CredentialGuard
{
    private static readonly object Gate = new();
    private static bool _done;

    public static string? GuardDirectory { get; private set; }
    public static string? CanaryBin { get; private set; }

    private static readonly string[] Unset =
    {
        "AZURE_CLIENT_ID", "AZURE_CLIENT_SECRET", "AZURE_TENANT_ID", "AZURE_CLIENT_CERTIFICATE_PATH",
        "AZURE_CLIENT_CERTIFICATE_PASSWORD", "AZURE_USERNAME", "AZURE_PASSWORD", "AZURE_FEDERATED_TOKEN_FILE",
        "AZURE_ADDITIONALLY_ALLOWED_TENANTS", "IDENTITY_ENDPOINT", "IDENTITY_HEADER",
        "IDENTITY_SERVER_THUMBPRINT", "IMDS_ENDPOINT", "MSI_ENDPOINT", "MSI_SECRET",
    };

    [ModuleInitializer]
    public static void Install()
    {
        try
        {
            lock (Gate)
            {
                if (_done) return;
                _done = true;
                InstallCore();
            }
        }
        catch
        {
            // A guard that throws breaks every test; the tests that check the guard will fail instead.
        }
    }

    private static void Step(Action a)
    {
        try { a(); } catch { /* keep going */ }
    }

    private static void InstallCore()
    {
        foreach (var name in Unset) Step(() => Environment.SetEnvironmentVariable(name, null));
        Step(() =>
        {
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            {
                if (e.Key is string k && k.StartsWith("ARM_", StringComparison.Ordinal))
                    Environment.SetEnvironmentVariable(k, null);
            }
        });
        Step(() => Environment.SetEnvironmentVariable("AZURE_CORE_COLLECT_TELEMETRY", "false"));
        Step(() => Environment.SetEnvironmentVariable("AZURE_POD_IDENTITY_AUTHORITY_HOST", "http://127.0.0.1:9/"));

        string? dir = null;
        Step(() =>
        {
            dir = Path.Combine(Path.GetTempPath(), "authagonal-credential-guard-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            GuardDirectory = dir;
        });
        if (dir is null) return;

        Step(() =>
        {
            var az = Path.Combine(dir, "azure-config");
            var azd = Path.Combine(dir, "azd-config");
            Directory.CreateDirectory(az);
            Directory.CreateDirectory(azd);
            Environment.SetEnvironmentVariable("AZURE_CONFIG_DIR", az);
            Environment.SetEnvironmentVariable("AZD_CONFIG_DIR", azd);
        });

        if (OperatingSystem.IsWindows()) return;

        Step(() =>
        {
            var bin = Path.Combine(dir, "bin");
            Directory.CreateDirectory(bin);
            var log = Path.Combine(dir, "calls.log");
            foreach (var tool in new[] { "az", "azd", "pwsh" })
            {
                var path = Path.Combine(bin, tool);
                var script =
                    "#!/bin/sh\n" +
                    $"line=\"$(date -u +%Y-%m-%dT%H:%M:%SZ) {tool} $*\"\n" +
                    $"echo \"$line\" >> '{log}'\n" +
                    "if [ -n \"$AUTHAGONAL_CREDENTIAL_GUARD_LOG\" ]; then echo \"$line\" >> \"$AUTHAGONAL_CREDENTIAL_GUARD_LOG\"; fi\n" +
                    $"echo \"guard: {tool} is shut for this test run\" >&2\n" +
                    "exit 97\n";
                File.WriteAllText(path, script);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            CanaryBin = bin;
            var old = Environment.GetEnvironmentVariable("PATH");
            Environment.SetEnvironmentVariable("PATH", string.IsNullOrEmpty(old) ? bin : bin + Path.PathSeparator + old);
        });
    }
}
