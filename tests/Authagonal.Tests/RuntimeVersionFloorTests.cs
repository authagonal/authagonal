using Authagonal.Server.Services;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>
/// The runtime patch floor: the one security guarantee this server cannot express as a package
/// reference, only as an assertion at startup.
/// </summary>
/// <remarks>
/// GHSA-37gx-xxp4-5rgx and GHSA-w3x6-4m5h-cxqf live in <c>System.Security.Cryptography.Xml</c>, which
/// an <c>Sdk.Web</c> project gets from the shared framework — the SDK prunes any PackageReference to
/// it, so the pin that was supposed to fix them never travelled to a single consumer. What is left is
/// the runtime's own patch level, and both advisories are reachable from the anonymous SAML ACS
/// endpoint.
/// <para>
/// The floor had a second failure mode of its own: it was written as 9.0.15 / 10.0.6, the releases
/// that carried those two advisories, and then three further security releases shipped on each major
/// while the floor stayed where it was. A host on 9.0.16 or 10.0.9 was told nothing. These tests pin
/// the boundary at the current floor, and pin that <c>Auth:RequireMinimumRuntime</c> is the difference
/// between a Critical log and a refusal — a distinction the process has to make correctly, because
/// defaulting to refusal would turn a version bump into an outage.
/// </para>
/// </remarks>
public sealed class RuntimeVersionFloorTests
{
    private sealed class Capture : ILogger<RuntimeVersionFloor>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
            => Entries.Add((level, formatter(state, ex)));

        public bool HasCritical => Entries.Any(e => e.Level == LogLevel.Critical);
        public string Text => string.Join("\n", Entries.Select(e => e.Message));
    }

    /// <summary>Both shared frameworks at <paramref name="running"/>, unless ASP.NET Core is given its own.</summary>
    private static (Capture Log, RuntimeVersionFloor Check) Build(
        string running, bool require = false, string? aspNetCore = null)
    {
        var log = new Capture();
        return (log, new RuntimeVersionFloor(
            log, require, () => Version.Parse(running), () => Version.Parse(aspNetCore ?? running)));
    }

    // ── the boundary ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The floor is the lowest release of each major that holds every fix it names: 10.0.16 for the
    /// System.Text.Json and System.Formats.Cbor fixes (10.0.13 has only the XML and PKCS ones), and
    /// for .NET 9, which has no runtime release with those, its last release.
    /// </summary>
    [Theory]
    [InlineData("9.0.15")]
    [InlineData("9.0.18")]
    [InlineData("9.0.21")]
    [InlineData("9.0.22")]
    [InlineData("10.0.9")]
    [InlineData("10.0.10")]
    [InlineData("10.0.13")]
    [InlineData("10.0.15")]
    public async Task Below_the_floor_is_critical(string running)
    {
        var (log, check) = Build(running);

        await check.StartAsync(CancellationToken.None);

        Assert.True(log.HasCritical);
        Assert.Contains("GHSA-37gx-xxp4-5rgx", log.Text);
        Assert.Contains("GHSA-w3x6-4m5h-cxqf", log.Text);
        Assert.Contains("CVE-2026-128145", log.Text);
    }

    [Theory]
    [InlineData("9.0.23")]
    [InlineData("10.0.16")]
    [InlineData("10.0.17")]
    public async Task At_or_above_the_floor_is_silent(string running)
    {
        var (log, check) = Build(running);

        await check.StartAsync(CancellationToken.None);

        Assert.Empty(log.Entries);
    }

    /// <summary>
    /// Updating the .NET 9 runtime reaches its floor but not the JSON and CBOR fix, so the message has to
    /// say that rather than imply the floor is enough.
    /// </summary>
    [Fact]
    public async Task The_net9_message_says_the_major_is_out_of_support()
    {
        var (log9, check9) = Build("9.0.18");
        var (log10, check10) = Build("10.0.15");

        await check9.StartAsync(CancellationToken.None);
        await check10.StartAsync(CancellationToken.None);

        Assert.Contains(".NET 9 is out of support", log9.Text);
        Assert.DoesNotContain("out of support", log10.Text);
    }

    /// <summary>
    /// A major with no floor declared — .NET 11 previews, or a host that has moved past what this
    /// version of Authagonal knows about — is not something to warn about. The floor names the
    /// majors it has verified; silence on an unknown one is correct, and inventing a comparison
    /// against the nearest known major would fire on every new runtime.
    /// </summary>
    [Fact]
    public async Task Unknown_major_is_not_judged()
    {
        var (log, check) = Build("11.0.0");

        await check.StartAsync(CancellationToken.None);

        Assert.Empty(log.Entries);
    }

    /// <summary>
    /// An unparseable framework description must not be the reason an identity provider fails to
    /// boot — availability wins where the alternative is guessing.
    /// </summary>
    [Fact]
    public async Task Unreadable_version_is_not_judged()
    {
        var log = new Capture();
        var check = new RuntimeVersionFloor(log, requireMinimumRuntime: true, () => null, () => null);

        await check.StartAsync(CancellationToken.None);

        Assert.Empty(log.Entries);
    }

    // ── the two shared frameworks ────────────────────────────────────────────────

    /// <summary>
    /// The XML, PKCS and CBOR fixes ship in the ASP.NET Core shared framework, which can be a patch behind a
    /// runtime that is at the floor. The message names the one that is behind, and only that one.
    /// </summary>
    [Theory]
    [InlineData("10.0.16", "10.0.11", "ASP.NET Core 10.0.11", ".NET shared framework")]
    [InlineData("10.0.11", "10.0.16", ".NET 10.0.11", "ASP.NET Core")]
    [InlineData("9.0.23", "9.0.19", "ASP.NET Core 9.0.19", ".NET shared framework")]
    public async Task Either_shared_framework_below_the_floor_is_named(
        string runtime, string aspNetCore, string named, string notNamed)
    {
        var (log, check) = Build(runtime, aspNetCore: aspNetCore);

        await check.StartAsync(CancellationToken.None);

        Assert.True(log.HasCritical);
        Assert.Contains($"Running on {named}, below", log.Text);
        Assert.DoesNotContain(notNamed == "ASP.NET Core" ? "ASP.NET Core shared framework" : "the .NET shared framework", log.Text);
    }

    [Fact]
    public async Task Both_below_the_floor_are_both_named()
    {
        var (log, check) = Build("10.0.14", aspNetCore: "10.0.11");

        await check.StartAsync(CancellationToken.None);

        Assert.Contains("Running on .NET 10.0.14 and ASP.NET Core 10.0.11, below", log.Text);
    }

    /// <summary>A self-contained build can put the two on different majors, each with a floor of its own.</summary>
    [Fact]
    public async Task Frameworks_of_different_majors_are_each_given_their_own_floor()
    {
        var (log, check) = Build("10.0.14", aspNetCore: "9.0.22");

        await check.StartAsync(CancellationToken.None);

        Assert.Contains("10.0.16 for .NET and 9.0.23 for ASP.NET Core", log.Text);
        Assert.Contains(
            "Update the .NET shared framework to 10.0.16 or later and the ASP.NET Core shared framework to 9.0.23 or later.",
            log.Text);
    }

    [Fact]
    public async Task Require_refuses_when_only_ASP_NET_Core_is_below_the_floor()
    {
        var (_, check) = Build("10.0.16", require: true, aspNetCore: "10.0.15");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => check.StartAsync(CancellationToken.None));

        Assert.Contains("ASP.NET Core 10.0.15", ex.Message);
    }

    /// <summary>What is read is the version of the framework the process loaded, which its install path names.</summary>
    [Fact]
    public void The_ASP_NET_Core_version_read_is_the_loaded_frameworks()
    {
        var installed = Path.GetFileName(Path.GetDirectoryName(
            typeof(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationHandler).Assembly.Location))!;

        Assert.Equal(Version.Parse(installed.Split('-')[0]), RuntimeVersionFloor.ReadAspNetCoreVersion());
    }

    // ── refuse versus log ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("9.0.22", "9.0.23")]
    [InlineData("10.0.9", "10.0.16")]
    [InlineData("10.0.10", "10.0.16")]
    [InlineData("10.0.12", "10.0.16")]
    [InlineData("10.0.15", "10.0.16")]
    public async Task Require_refuses_to_start_below_the_floor(string running, string floor)
    {
        var (_, check) = Build(running, require: true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => check.StartAsync(CancellationToken.None));

        Assert.Contains(floor, ex.Message);
        Assert.Contains("Auth:RequireMinimumRuntime", ex.Message);
    }

    /// <summary>
    /// The opt-in must not become an unconditional refusal: a patched host with the switch on has to
    /// start, or turning it on would be a coin toss rather than a policy.
    /// </summary>
    [Theory]
    [InlineData("9.0.23")]
    [InlineData("10.0.16")]
    public async Task Require_starts_normally_at_the_floor(string running)
    {
        var (log, check) = Build(running, require: true);

        await check.StartAsync(CancellationToken.None);

        Assert.Empty(log.Entries);
    }

    /// <summary>
    /// Default is availability: an out-of-date runtime is stated, loudly, and the server still comes
    /// up. Refusing by default would turn a version bump of this package into an outage on a fleet
    /// whose runtime is one patch behind.
    /// </summary>
    [Fact]
    public async Task Default_does_not_refuse()
    {
        var (log, check) = Build("9.0.15");

        await check.StartAsync(CancellationToken.None);

        Assert.True(log.HasCritical);
        Assert.Contains("Auth:RequireMinimumRuntime", log.Text);
    }
}
