using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// Asserts, at start, that the host is running on shared frameworks no older than the current
/// security patch of their major — and refuses to start when the operator has asked it to.
/// </summary>
/// <remarks>
/// GHSA-37gx-xxp4-5rgx (EncryptedXml infinite loop) and GHSA-w3x6-4m5h-cxqf (uncontrolled resource
/// consumption plus XXE) are both reachable from <c>SamlResponseParser</c>, which processes
/// unauthenticated XML on the ACS endpoint. They were addressed with a
/// <c>System.Security.Cryptography.Xml</c> PackageReference — which never travelled, because this is
/// an <c>Sdk.Web</c> library and the SDK prunes a dependency the shared framework already supplies.
/// <para>
/// The assembly comes from <c>Microsoft.AspNetCore.App</c>, and a library cannot pin that. It can say
/// so, which is what this does: a consumer on an old patch gets a named, actionable message instead of
/// a silent belief that a package reference covered it.
/// </para>
/// <para>
/// Both shared frameworks are read, because they can be at different patches on one host: the ASP.NET
/// Core one is installed separately and an app asks only for at least the runtime patch it was built
/// against, and a self-contained build can set each version on its own. <c>Microsoft.AspNetCore.App</c>
/// holds the XML, PKCS and CBOR assemblies and <c>Microsoft.NETCore.App</c> the JSON one. The two are
/// released under the same version numbers, so one floor serves both.
/// </para>
/// <para>
/// The floor is the whole shared framework, not those two advisories: it is the lowest release of each major
/// that holds every shared-framework security fix this server relies on, including the later
/// <c>System.Security.Cryptography.Xml</c> and <c>Pkcs</c> fixes (10.0.13 / 9.0.21) and the
/// <c>System.Text.Json</c> and <c>System.Formats.Cbor</c> ones (10.0.16). The SAML advisories are named in the
/// message because they are the ones an anonymous request can reach directly, not because they are the only
/// ones.
/// </para>
/// <para>
/// .NET 9 left support on 2026-11-10 and no 9.0 runtime carries the CVE-2026-128145 (JSON and CBOR)
/// fix, so its floor is its last release and the message for it says so. A package reference reaches
/// part of it: a .NET 9 build takes <c>System.Text.Json</c> 10.0.16, which has the JSON fix, through
/// <c>Authagonal.AzureProvider</c>. It also references <c>System.Formats.Cbor</c> 9.0.24, which carries
/// the fix for CVE-2026-118747; the CVE-2026-128145 advisory lists no 9.0 release of that package.
/// </para>
/// <para>
/// <b>Refuse or log</b> is the operator's call, and the default is to log. Refusing turns a version
/// bump of this package into an outage on a fleet whose runtime is one patch behind — the same
/// reasoning <see cref="KeyRingStartupCheck"/> applies to a populated key ring — so
/// <c>Auth:RequireMinimumRuntime</c> is opt-in, for the deployment that would rather not start than
/// serve SAML on an unpatched runtime. Either way it is Critical, not Warning: a warning about the
/// runtime under an unpatched identity provider reads like every other warning in the log.
/// </para>
/// </remarks>
internal sealed class RuntimeVersionFloor : IHostedService
{
    /// <summary>
    /// Lowest patch on each major that carries the fixes named in the remarks: 10.0.16 (2026-12-08),
    /// and for .NET 9, which has no runtime release with all of them, its last release, 9.0.23 (2026-11-10).
    /// </summary>
    private static readonly (int Major, Version Floor)[] Floors =
    [
        (9, new Version(9, 0, 23)),
        (10, new Version(10, 0, 16)),
    ];

    private readonly ILogger<RuntimeVersionFloor> _logger;
    private readonly bool _requireMinimumRuntime;
    private readonly Func<Version?> _readRuntimeVersion;
    private readonly Func<Version?> _readAspNetCoreVersion;

    public RuntimeVersionFloor(ILogger<RuntimeVersionFloor> logger, bool requireMinimumRuntime)
        : this(logger, requireMinimumRuntime, ReadRuntimeVersion, ReadAspNetCoreVersion)
    {
    }

    /// <summary>Test seam: the running versions are otherwise whatever this process happens to be on.</summary>
    internal RuntimeVersionFloor(
        ILogger<RuntimeVersionFloor> logger,
        bool requireMinimumRuntime,
        Func<Version?> readRuntimeVersion,
        Func<Version?> readAspNetCoreVersion)
    {
        _logger = logger;
        _requireMinimumRuntime = requireMinimumRuntime;
        _readRuntimeVersion = readRuntimeVersion;
        _readAspNetCoreVersion = readAspNetCoreVersion;
    }

    public Task StartAsync(CancellationToken ct)
    {
        var behind = new List<(string Framework, Version Running, Version Floor)>();
        foreach (var (framework, version) in new[]
                 {
                     (".NET", _readRuntimeVersion()),
                     ("ASP.NET Core", _readAspNetCoreVersion()),
                 })
        {
            if (version is not null &&
                Floors.FirstOrDefault(f => f.Major == version.Major) is { Floor: not null } match &&
                version < match.Floor)
            {
                behind.Add((framework, version, match.Floor));
            }
        }

        if (behind.Count == 0)
            return Task.CompletedTask;

        // One floor to name unless a self-contained build has put the two frameworks on different majors.
        var oneFloor = behind.All(b => b.Floor == behind[0].Floor);
        var floors = oneFloor
            ? $"the {behind[0].Floor} security floor this server requires"
            : "the security floors this server requires: " +
              string.Join(" and ", behind.Select(b => $"{b.Floor} for {b.Framework}"));
        var update = oneFloor
            ? $"{string.Join(" and ", behind.Select(b => $"the {b.Framework} shared framework"))} to {behind[0].Floor} or later"
            : string.Join(" and ", behind.Select(b => $"the {b.Framework} shared framework to {b.Floor} or later"));

        var message =
            $"Running on {string.Join(" and ", behind.Select(b => $"{b.Framework} {b.Running}"))}, below {floors}. " +
            "The shared frameworks supply the XML-crypto fixes the SAML path depends on " +
            "(GHSA-37gx-xxp4-5rgx, GHSA-w3x6-4m5h-cxqf — both reachable from the anonymous SAML ACS " +
            "endpoint) plus later XML, PKCS, JSON and CBOR security fixes (the JSON and CBOR one is " +
            "CVE-2026-128145, first fixed in 10.0.16). " +
            $"Update {update}.";

        if (behind.Any(b => b.Running.Major == 9))
        {
            message += " .NET 9 is out of support and no 9.0 runtime has the CVE-2026-128145 fix (the " +
                       "server's packages bring a fixed System.Text.Json); move to .NET 10.";
        }

        if (_requireMinimumRuntime)
        {
            // Auth:RequireMinimumRuntime — the operator asked for a refusal rather than a log line.
            throw new InvalidOperationException(
                message + " Set Auth:RequireMinimumRuntime=false to start anyway.");
        }

        _logger.LogCritical("{Message} Set Auth:RequireMinimumRuntime=true to refuse to start instead.", message);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// The running runtime version, from the description string (".NET 10.0.10"). Null when it cannot be
    /// parsed — an unrecognised description must not be the reason an identity provider fails to boot.
    /// </summary>
    internal static Version? ReadRuntimeVersion() => ParseVersion(RuntimeInformation.FrameworkDescription);

    /// <summary>
    /// The running ASP.NET Core shared framework's version, from the informational version of one of its
    /// assemblies ("10.0.11+e2f47b0..."): nothing reports it as the description string does the runtime's.
    /// </summary>
    internal static Version? ReadAspNetCoreVersion() => ParseVersion(
        typeof(CookieAuthenticationHandler).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    private static Version? ParseVersion(string? description)
    {
        foreach (var token in (description ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Trims any pre-release or build suffix (".NET 10.0.0-rc.2.24473.5", "10.0.11+e2f47b0").
            var numeric = token.Split('-', '+')[0];
            if (numeric.Contains('.') && Version.TryParse(numeric, out var parsed))
                return parsed;
        }

        return null;
    }
}
