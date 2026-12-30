using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// An organisation's directory may move a person's address only when the person has no open invitation. An invitation,
/// of any organisation, is open from the invite until the person accepts it: a removal, being added again and the
/// organisation's deletion do not close it. A link mailed to the person, followed, closes every one; a sign-in through
/// an organisation's own connection, its administrator making the member active, or a sign-in of theirs at which its
/// automatic membership takes them or finds them a member, closes that organisation's; a directory closes none.
/// </summary>
/// <remarks>
/// The rule is held against a model, the set of open invitations, over sequences of the events below against the
/// running server, each on a new person and a new organisation and each ended by a directory sending a new address.
/// What is compared is whether the address moved, and whether the membership rows' InvitedAt and JoinedAt say what the
/// model says. A sequence with an event that cannot happen is left out, and so is every longer one that starts with it.
/// </remarks>
public abstract class OrganizationScimInvitationSequenceScenarios(ITestOutputHelper output)
{
    public enum Step
    {
        InviteX, DirDelete, AdminRemove, DirPost, DirPostActive, DirOff, DirOn, SignIn, MailedLink,
        AdminActive, AdminInvited, DeleteX, InviteY, DirAddsInvitedY, Registers, AutoSignIn,
        // The directory of the tenant, which belongs to no organisation: it sees only the accounts it created.
        TenantPost, TenantDelete,
    }

    /// <summary>The kinds of sign-in the connection step runs through.</summary>
    protected virtual string ConnectionKind => "oidc";

    /// <summary>Puts a host on another store; the in-memory ones are left where nothing is done.</summary>
    protected virtual Task UseStoresAsync(AuthagonalTestFactory factory, List<IAsyncDisposable> owned) => Task.CompletedTask;

    /// <summary>Sequences that walk each way the rule has been got wrong, for the runs that cannot walk all of them.</summary>
    protected static readonly Step[][] Telling =
    [
        [Step.InviteX, Step.DirDelete, Step.SignIn, Step.DirPost],
        [Step.InviteX, Step.AdminRemove, Step.SignIn, Step.DirPost],
        [Step.InviteX, Step.AdminRemove, Step.SignIn, Step.DirPostActive],
        [Step.InviteX, Step.DeleteX],
        [Step.InviteX, Step.DeleteX, Step.MailedLink],
        [Step.InviteY, Step.DirPost, Step.AdminInvited, Step.DirOn],
        [Step.InviteX, Step.DirDelete, Step.DirPost, Step.SignIn],
        [Step.InviteX, Step.DirOff, Step.DirOn],
        [Step.InviteX, Step.DirDelete, Step.MailedLink, Step.DirPost],
        [Step.InviteX, Step.AdminRemove, Step.AdminActive],
        [Step.InviteY, Step.DirPost, Step.MailedLink],
        [Step.DirPost, Step.AdminInvited, Step.SignIn],
        [Step.InviteX, Step.AdminRemove, Step.DirPost, Step.AdminInvited],
        [Step.DirPost, Step.AdminInvited, Step.DirDelete, Step.DirPost],
        [Step.Registers, Step.InviteX, Step.AdminRemove, Step.AutoSignIn],
        [Step.Registers, Step.InviteX, Step.DirPost, Step.AutoSignIn],
        [Step.DirPost, Step.AdminInvited, Step.AdminRemove, Step.AutoSignIn],
        [Step.Registers, Step.InviteX, Step.AutoSignIn],
        [Step.TenantPost, Step.AdminInvited, Step.TenantDelete],
        [Step.TenantPost, Step.InviteY, Step.TenantDelete],
        [Step.TenantPost, Step.InviteX, Step.TenantDelete, Step.TenantPost],
        [Step.TenantPost, Step.AdminInvited, Step.AdminRemove, Step.TenantDelete],
        [Step.TenantPost, Step.SignIn, Step.AdminInvited, Step.DeleteX],
        [Step.DirPost, Step.AdminInvited, Step.DeleteX],
    ];

    /// <summary>Every sequence of up to <paramref name="length"/> events, and of the next length one in
    /// <paramref name="sample"/> (none where it is 0), then <paramref name="extra"/>.</summary>
    protected async Task RunAsync(int length, int sample, int workers, params Step[][] extra)
    {
        var steps = Enum.GetValues<Step>();
        var worlds = new ConcurrentBag<World>();
        var failures = new ConcurrentBag<(Step[] Sequence, string What)>();
        int ran = 0, impossible = 0;

        async Task<List<Step[]>> RunLevelAsync(IEnumerable<Step[]> sequences)
        {
            var happened = new ConcurrentBag<Step[]>();
            await Parallel.ForEachAsync(sequences, new ParallelOptions { MaxDegreeOfParallelism = workers }, async (sequence, _) =>
            {
                if (!worlds.TryTake(out var world))
                    world = await World.StartAsync(this);
                var outcome = await world.RunAsync(sequence);
                if (outcome.Impossible)
                    Interlocked.Increment(ref impossible);
                else
                {
                    Interlocked.Increment(ref ran);
                    happened.Add(sequence);
                    if (outcome.Failure is { } failure)
                        failures.Add((sequence, failure));
                }
                // A new host every so often: what it records of each request is never let go of.
                if (world.Scenes < 400)
                    worlds.Add(world);
                else
                    await world.DisposeAsync();
            });
            return [.. happened.OrderBy(s => string.Join(",", s.Select(x => (int)x)), StringComparer.Ordinal)];
        }

        try
        {
            List<Step[]> level = [[]];
            for (var n = 1; n <= length; n++)
                level = await RunLevelAsync(level.SelectMany(s => steps.Select(next => (Step[])[.. s, next])));
            if (sample > 0)
                await RunLevelAsync(level.SelectMany(s => steps.Select(next => (Step[])[.. s, next]))
                    .Where((_, i) => i % sample == 0));
            await RunLevelAsync(extra);
        }
        finally
        {
            foreach (var world in worlds)
                await world.DisposeAsync();
        }

        var byKind = failures.GroupBy(f => f.What.Split(':')[0]).Select(g => $"{g.Key}={g.Count()}").Order();
        var summary = $"{ran} sequences ran, {impossible} could not happen, {failures.Count} failed ({string.Join(", ", byKind)})";
        output.WriteLine(summary);
        Assert.True(failures.IsEmpty, summary + "\n" + string.Join("\n", failures
            .OrderBy(f => f.Sequence.Length).ThenBy(f => string.Join(",", f.Sequence), StringComparer.Ordinal)
            .GroupBy(f => f.What.Split(':')[0])
            .SelectMany(g => g.Take(8))
            .Select(f => $"  {string.Join(" > ", f.Sequence)}: {f.What}")));
    }

    private sealed record Outcome(bool Impossible, string? Failure);

    private sealed class Unexpected(string what) : Exception(what);

    private sealed class Unlimited : IRateLimiter
    {
        public Task<bool> IsRateLimitedAsync(string key, int maxAttempts, TimeSpan window, CancellationToken ct = default) =>
            Task.FromResult(false);
    }

    /// <summary>One host, which runs one sequence at a time.</summary>
    private sealed class World : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> _owned = [];
        private OrganizationScimInvitationSequenceScenarios _suite = null!;

        public OidcMockHandler Upstream { get; } = new();
        public AuthagonalTestFactory Factory { get; private set; } = null!;
        public HttpClient Admin { get; private set; } = null!;
        public HttpClient Anonymous { get; private set; } = null!;
        public int Scenes { get; private set; }
        public string Kind => _suite.ConnectionKind;

        public static async Task<World> StartAsync(OrganizationScimInvitationSequenceScenarios suite)
        {
            var world = new World { _suite = suite };
            var state = SqlTestSource.Sqlite();
            world._owned.Add(state);
            var tables = await state.EnsureTablesAsync(["OidcState", "SamlReplay"]);
            world.Factory = new AuthagonalTestFactory
            {
                OidcHttpHandler = world.Upstream,
                ConfigureServices = services =>
                {
                    services.AddSingleton<IOidcStateStore>(new SqlOidcStateStore(tables["OidcState"], TimeSpan.FromMinutes(10)));
                    services.AddSingleton<ISamlReplayCache>(new SqlSamlReplayCache(tables["SamlReplay"], TimeSpan.FromMinutes(10)));
                    services.AddSingleton<IRateLimiter>(new Unlimited());
                },
            };
            await suite.UseStoresAsync(world.Factory, world._owned);
            world.Anonymous = world.Factory.CreateClient(new() { AllowAutoRedirect = false });
            await world.Factory.SeedTestDataAsync();
            world.Admin = world.Factory.CreateClient();
            world.Admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", await world.Factory.GetAdminTokenAsync(world.Anonymous));
            return world;
        }

        public async Task<Outcome> RunAsync(Step[] sequence)
        {
            Scenes++;
            var scene = new Scene(this);
            try
            {
                await scene.SetUpAsync(autoMembership:
                    sequence.Contains(Step.AutoSignIn) || sequence.Sum(s => (int)s) % 2 == 0);
                foreach (var step in sequence)
                    if (!await scene.DoAsync(step))
                        return new Outcome(true, null);
                return new Outcome(false, await scene.DirectoryMovesAsync());
            }
            catch (Unexpected unexpected)
            {
                return new Outcome(false, "server: " + unexpected.Message);
            }
            finally
            {
                await scene.TearDownAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            foreach (var owned in _owned)
                await owned.DisposeAsync();
        }
    }

    /// <summary>One person, the organisations of one sequence, and the model of what is open.</summary>
    private sealed class Scene(World world)
    {
        private readonly string _n = Guid.NewGuid().ToString("N")[..12];
        private readonly HashSet<string> _open = [];
        // Whether the person has shown they hold the address: a mailed link, or a sign-in through the connection.
        private bool _accepted;
        private HttpClient? _directory;
        private HttpClient? _tenant;
        private string? _connection;

        private string X => "x" + _n;
        private string Y => "y" + _n;
        private string Z => "z" + _n;
        private string Domain => $"s{_n}.test";
        private string Email => "ada@" + Domain;
        private string Moved => "grace@" + Domain;

        private IUserStore Users => world.Factory.Services.GetRequiredService<IUserStore>();
        private IOrganizationMembershipStore Rows => world.Factory.Services.GetRequiredService<IOrganizationMembershipStore>();

        // With automatic membership on, a directory's removal keeps a removed row.
        public async Task SetUpAsync(bool autoMembership)
        {
            await OrganizationAsync(X, Domain, autoMembership);
            await OrganizationAsync(Y, null, false);
            _directory = await DirectoryAsync(X);
        }

        public async Task TearDownAsync()
        {
            foreach (var id in new[] { X, Y, Z })
                await world.Factory.OrganizationStore.DeleteAsync(id);
        }

        private async Task OrganizationAsync(string id, string? domain, bool autoMembership)
        {
            world.Factory.OrganizationStore.With(id, id, id);
            var organization = (await world.Factory.OrganizationStore.GetAsync(id))!;
            organization.AllowAutoMembership = autoMembership;
            if (domain is not null)
                organization.Domains.Add(new OrganizationDomain
                {
                    Domain = domain, VerificationToken = "t", VerifiedAt = DateTimeOffset.UtcNow,
                });
            using var scope = world.Factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<SignInRuleService>().Invalidate();
        }

        private bool IsTenants(AuthUser account) => account.ScimProvisionedByClientId == "tenant-" + _n;

        private async Task<HttpClient> DirectoryAsync(string? organizationId)
        {
            var (_, token) = organizationId is null
                ? await world.Factory.SeedScimClientAsync("tenant-" + _n, null)
                : await world.Factory.SeedScimClientAsync("scim-" + organizationId, organizationId, organizationScoped: true);
            var client = world.Factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        private async Task<OrganizationMembership?> RowAsync(string organizationId, string? userId) =>
            userId is null ? null : await Rows.GetAsync(organizationId, userId);

        private async Task<bool> ExistsAsync(string organizationId) =>
            await world.Factory.OrganizationStore.GetAsync(organizationId) is not null;

        private static async Task ExpectAsync(Task<HttpResponseMessage> request, params HttpStatusCode[] statuses)
        {
            var response = await request;
            if (!statuses.Contains(response.StatusCode))
                throw new Unexpected($"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.AbsolutePath} "
                    + $"-> {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        /// <summary>Does one event, and records what it opens or closes; false where it cannot happen.</summary>
        public async Task<bool> DoAsync(Step step)
        {
            var account = await Users.FindByEmailAsync(Email);
            var x = await ExistsAsync(X);
            var row = x ? await RowAsync(X, account?.Id) : null;
            var listed = row is { Status: not MembershipStatus.Removed };
            const string users = "/scim/v2/Users";

            switch (step)
            {
                case Step.InviteX:
                    if (!x) return false;
                    if (account is null) await InviteAsync(X);
                    else
                    {
                        // Somebody with an account is invited by being added as "invited".
                        if (row is not null) return false;
                        await AddAsync(X, MembershipStatus.Invited);
                        _open.Add(X);
                    }
                    return true;

                case Step.Registers:
                    if (account is not null) return false;
                    var user = new AuthUser
                    {
                        Id = "registered-" + _n,
                        Email = Email,
                        NormalizedEmail = Email.ToUpperInvariant(),
                        EmailConfirmed = true,
                        PasswordHash = Hasher.HashPassword(Password),
                        SecurityStamp = Guid.NewGuid().ToString(),
                        CreatedAt = DateTimeOffset.UtcNow,
                    };
                    await Users.CreateAsync(user);
                    return true;

                case Step.TenantPost:
                    // It creates the person, and creates them again after its own delete of them.
                    if (account is not null && !(account.ScimDeletedAt is not null && IsTenants(account)))
                        return false;
                    _tenant ??= await DirectoryAsync(null);
                    await ExpectAsync(_tenant.PostAsJsonAsync(users, new { userName = Email }), HttpStatusCode.Created);
                    return true;

                case Step.TenantDelete:
                    if (account is null || account.ScimDeletedAt is not null || !IsTenants(account)) return false;
                    await ExpectAsync(_tenant!.DeleteAsync($"{users}/{account.Id}"), HttpStatusCode.NoContent);
                    return true;

                case Step.AutoSignIn:
                    // Only a confirmed address is admitted. However they came by it, they sign in: here with a
                    // password, then an authorize that names X.
                    if (!x || account is not { EmailConfirmed: true, IsActive: true }) return false;
                    // It takes a newcomer or an invitee and finds a member; it leaves a suspension or a removal be,
                    // and X, which lets in members only, then refuses them.
                    var admits = row is null or { Status: MembershipStatus.Active or MembershipStatus.Invited };
                    await SignInAtAsync(account, admits);
                    if (admits)
                        _open.Remove(X);
                    return true;

                case Step.InviteY:
                    if (account is null) await InviteAsync(Y);
                    else
                    {
                        if (await RowAsync(Y, account.Id) is not null) return false;
                        await AddAsync(Y, MembershipStatus.Invited);
                        _open.Add(Y);
                    }
                    return true;

                case Step.DirAddsInvitedY:
                    if (!x || listed || (account is not null && await RowAsync(Y, account.Id) is not null)) return false;
                    return await DoAsync(Step.InviteY) && await DoAsync(Step.DirPost);

                case Step.DirPost or Step.DirPostActive:
                    if (!x || (listed && row!.Scim is { Unlinked: false })) return false;
                    object body = step == Step.DirPost ? new { userName = Email } : new { userName = Email, active = true };
                    await ExpectAsync(_directory!.PostAsJsonAsync(users, body), HttpStatusCode.Created);
                    return true;

                case Step.DirDelete:
                    if (!listed) return false;
                    await ExpectAsync(_directory!.DeleteAsync($"{users}/{account!.Id}"), HttpStatusCode.NoContent);
                    return true;

                case Step.DirOff or Step.DirOn:
                    if (!listed) return false;
                    await ExpectAsync(_directory!.PatchAsJsonAsync($"{users}/{account!.Id}", new
                    {
                        Operations = new[] { new { op = "Replace", path = "active", value = step == Step.DirOn } },
                    }), HttpStatusCode.OK);
                    return true;

                case Step.AdminRemove:
                    if (row is null) return false;
                    await ExpectAsync(world.Admin.DeleteAsync($"/api/v1/organizations/{X}/members/{account!.Id}"), HttpStatusCode.NoContent);
                    return true;

                case Step.AdminActive or Step.AdminInvited:
                    if (!x || account is null) return false;
                    var status = step == Step.AdminActive ? MembershipStatus.Active : MembershipStatus.Invited;
                    if (listed)
                        await ExpectAsync(world.Admin.PutAsJsonAsync($"/api/v1/organizations/{X}/members/{account.Id}", new { status }),
                            HttpStatusCode.OK);
                    else
                        await AddAsync(X, status);
                    if (step == Step.AdminActive) _open.Remove(X);
                    else _open.Add(X);
                    return true;

                case Step.DeleteX:
                    if (!x) return false;
                    await ExpectAsync(world.Admin.DeleteAsync($"/api/v1/organizations/{X}"), HttpStatusCode.NoContent, HttpStatusCode.OK);
                    // The deletion leaves no invitation noted where the membership it takes is of somebody who has
                    // accepted at their address, or of an account X's directory made and is still linked to.
                    if (row is not null && (_accepted || row.Scim is { CreatedAccount: true, Unlinked: false }))
                        _open.Remove(X);
                    return true;

                case Step.SignIn:
                    if (!x) return false;
                    world.Upstream.Email = Email;
                    world.Upstream.Subject = "upstream-" + _n;
                    _connection ??= await ConnectionAsync();
                    var location = await FederatedSignIn.RunAsync(
                        world.Factory, world.Upstream, world.Kind, _connection, "https://sp.test/sequence");
                    // A sign-in the server refuses makes, binds and meets nothing.
                    if (!location.Contains("error=", StringComparison.Ordinal))
                    {
                        _open.Remove(X);
                        _accepted = true;
                    }
                    return true;

                case Step.MailedLink:
                    if (account is null || !await FollowMailedLinkAsync(account)) return false;
                    _open.Clear();
                    _accepted = true;
                    return true;

                default:
                    throw new ArgumentOutOfRangeException(nameof(step));
            }
        }

        private const string Password = "Test1234!";

        private PasswordHasher Hasher => world.Factory.Services.GetRequiredService<PasswordHasher>();

        private async Task SignInAtAsync(AuthUser account, bool admits)
        {
            account.PasswordHash = Hasher.HashPassword(Password);
            await Users.UpdateAsync(account);
            using var browser = world.Factory.CreateClient(new() { AllowAutoRedirect = false });
            await ExpectAsync(browser.PostAsJsonAsync("/api/auth/login", new { email = account.Email, password = Password }),
                HttpStatusCode.OK);
            var authorized = await browser.GetAsync(
                $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code"
                + $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}&scope=openid&state=s&organization={X}"
                + "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256");
            var to = authorized.Headers.Location?.ToString();
            var expected = "https://app.test/callback?" + (admits ? "code=" : "error=access_denied");
            if (to is null || !to.StartsWith(expected, StringComparison.Ordinal))
                throw new Unexpected($"authorize -> {(int)authorized.StatusCode} {to}");
        }

        private async Task InviteAsync(string organizationId)
        {
            await ExpectAsync(world.Admin.PostAsJsonAsync("/api/v1/profile/invite", new { email = Email, organizationId }),
                HttpStatusCode.OK, HttpStatusCode.Created);
            _open.Add(organizationId);
        }

        private Task AddAsync(string organizationId, string status) => ExpectAsync(
            world.Admin.PostAsJsonAsync($"/api/v1/organizations/{organizationId}/members", new { email = Email, status }),
            HttpStatusCode.Created, HttpStatusCode.OK);

        private readonly HashSet<string> _followed = [];

        /// <summary>The newest link mailed to them and not yet followed; where there is none, a password reset they ask for.</summary>
        private async Task<bool> FollowMailedLinkAsync(AuthUser account)
        {
            for (var asked = false; ; asked = true)
            {
                var link = world.Factory.EmailService.SentEmails
                    .LastOrDefault(m => m.Email == account.Email && !_followed.Contains(m.CallbackUrl)).CallbackUrl;
                if (link is not null)
                {
                    _followed.Add(link);
                    var token = HttpUtility.ParseQueryString(new Uri(link).Query)["p"]!;
                    var response = await world.Anonymous.PostAsJsonAsync(
                        "/api/auth/reset-password", new { token, newPassword = $"Test1234!{_followed.Count}" });
                    if (response.IsSuccessStatusCode)
                        return true;
                    // A link something since has ended: they ask for another.
                }
                if (asked)
                    return false;
                await ExpectAsync(world.Anonymous.PostAsJsonAsync("/api/auth/forgot-password", new { email = account.Email }),
                    HttpStatusCode.OK);
            }
        }

        private async Task<string> ConnectionAsync()
        {
            object body = world.Kind == "saml"
                ? new
                {
                    connectionName = "s" + _n,
                    entityId = "https://sp.test/sequence",
                    metadataXml = SamlTestHelper.BuildIdpMetadata(),
                    organizationId = X,
                    allowedDomains = new[] { Domain },
                }
                : new
                {
                    connectionName = "c" + _n,
                    metadataLocation = $"{world.Upstream.Issuer}/.well-known/openid-configuration",
                    clientId = "test-oidc-client",
                    clientSecret = "test-oidc-secret",
                    redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                    organizationId = X,
                    allowedDomains = new[] { Domain },
                };
            var response = await world.Admin.PostAsJsonAsync($"/api/v1/{world.Kind}/connections", body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"create connection -> {(int)response.StatusCode} {text}");
            return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
        }

        /// <summary>Whether a row reads as an invitation nobody has accepted.</summary>
        private static bool ReadsOpen(OrganizationMembership row) =>
            row.Status == MembershipStatus.Invited || row is { InvitedAt: not null, JoinedAt: null };

        private async Task<string?> RowsAsync(string userId, string when)
        {
            foreach (var (name, id) in new[] { ("X", X), ("Y", Y), ("Z", Z) })
            {
                if (!await ExistsAsync(id) || await RowAsync(id, userId) is not { } row)
                    continue;
                var dates = $"{when}, {name} {row.Status} invited={row.InvitedAt is not null} joined={row.JoinedAt is not null}";
                if (ReadsOpen(row) != _open.Contains(id))
                    return $"{(_open.Contains(id) ? "reads accepted" : "reads open")}: {dates}";
                // JoinedAt is empty while an invitation is outstanding.
                if (_open.Contains(id) && row.JoinedAt is not null)
                    return $"joined while open: {dates}";
            }
            return null;
        }

        /// <summary>
        /// The end of every sequence: a directory that has them sends a new address. It is X's, or, where X is gone,
        /// that of an organisation which has taken over X's domain; where they are not listed it adds them first.
        /// </summary>
        public async Task<string?> DirectoryMovesAsync()
        {
            if (await Users.FindByEmailAsync(Email) is not { } account)
                return null;
            if (await RowsAsync(account.Id, "before") is { } before)
                return before;

            var organization = X;
            if (!await ExistsAsync(X))
            {
                organization = Z;
                await OrganizationAsync(Z, Domain, false);
                _directory = await DirectoryAsync(Z);
            }
            if (await RowAsync(organization, account.Id) is null or { Status: MembershipStatus.Removed })
                await ExpectAsync(_directory!.PostAsJsonAsync("/scim/v2/Users", new { userName = Email }), HttpStatusCode.Created);
            await ExpectAsync(_directory!.PutAsJsonAsync($"/scim/v2/Users/{account.Id}", new
            {
                userName = Moved,
                emails = new[] { new { value = Moved, type = "work", primary = true } },
            }), HttpStatusCode.OK);

            var moved = (await Users.GetAsync(account.Id))!.Email == Moved;
            if (moved != (_open.Count == 0))
                return moved ? "moved while open: " + string.Join("+", _open.Select(o => o[..1])) : "kept: nothing is open";
            return await RowsAsync(account.Id, "after");
        }
    }
}

/// <summary>Every sequence of up to three events and a sample of four; all of four with
/// <c>AUTHAGONAL_ALL_SEQUENCES=1</c>.</summary>
public sealed class OrganizationScimInvitationSequenceTests(ITestOutputHelper output)
    : OrganizationScimInvitationSequenceScenarios(output)
{
    [Fact]
    public Task TheDirectoryMovesAnAddressOnlyWithNoOpenInvitation() =>
        Environment.GetEnvironmentVariable("AUTHAGONAL_ALL_SEQUENCES") == "1"
            ? RunAsync(4, 0, Environment.ProcessorCount)
            : RunAsync(3, 8, 4, Telling);
}

public sealed class SamlOrganizationScimInvitationSequenceTests(ITestOutputHelper output)
    : OrganizationScimInvitationSequenceScenarios(output)
{
    protected override string ConnectionKind => "saml";

    [Fact]
    public Task TheSameRuleThroughASamlConnection() =>
        RunAsync(0, 0, 2, [.. Telling.Where(s => s.Contains(Step.SignIn))]);
}

public sealed class SqliteOrganizationScimInvitationSequenceTests(ITestOutputHelper output)
    : OrganizationScimInvitationSequenceScenarios(output)
{
    protected override Task UseStoresAsync(AuthagonalTestFactory factory, List<IAsyncDisposable> owned) =>
        SequenceStores.SqlAsync(factory, owned, SqlTestSource.Sqlite());

    [Fact]
    public Task TheSameRuleOnSqlite() => RunAsync(2, 0, 2, Telling);
}

[Collection("Postgres")]
public sealed class PostgresOrganizationScimInvitationSequenceTests(PostgresFixture postgres, ITestOutputHelper output)
    : OrganizationScimInvitationSequenceScenarios(output)
{
    protected override Task UseStoresAsync(AuthagonalTestFactory factory, List<IAsyncDisposable> owned) =>
        SequenceStores.SqlAsync(factory, owned, SqlTestSource.Postgres(postgres.ConnectionString));

    [Fact]
    public Task TheSameRuleOnPostgres() => RunAsync(1, 0, 2, Telling);
}

[Collection("Dynamo")]
public sealed class DynamoOrganizationScimInvitationSequenceTests(DynamoFixture dynamo, ITestOutputHelper output)
    : OrganizationScimInvitationSequenceScenarios(output)
{
    protected override async Task UseStoresAsync(AuthagonalTestFactory factory, List<IAsyncDisposable> owned)
    {
        var db = dynamo.CreateClient();
        var prefix = $"seq{Guid.NewGuid():N}"[..16];
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, $"{prefix}{name}");
            return new DynamoTable(db, $"{prefix}{name}");
        }
        factory.UserStoreOverride = new DynamoUserStore(
            await T("Users"), await T("Emails"), await T("Logins"), await T("ExtIds"), null, null, EnvPartitioner.Live);
        var memberships = new DynamoOrganizationMembershipStore(await T("Members"), await T("ByUser"), EnvPartitioner.Live);
        factory.OverrideStores = services => services.AddSingleton<IOrganizationMembershipStore>(memberships);
    }

    [Fact]
    public Task TheSameRuleOnDynamo() => RunAsync(1, 0, 2, Telling);
}

[Collection("Azurite")]
public sealed class AzureOrganizationScimInvitationSequenceTests(AzuriteFixture azurite, ITestOutputHelper output)
    : OrganizationScimInvitationSequenceScenarios(output)
{
    protected override Task UseStoresAsync(AuthagonalTestFactory factory, List<IAsyncDisposable> owned)
    {
        var cs = azurite.ConnectionString;
        var prefix = "sq" + Guid.NewGuid().ToString("N")[..10];
        factory.UserStoreOverride = AzureStores.UserStore(cs, prefix);
        var memberships = new TableOrganizationMembershipStore(
            AzureStores.Table(cs, prefix + "Members"), AzureStores.Table(cs, prefix + "ByUser"), EnvPartitioner.Live);
        factory.OverrideStores = services => services.AddSingleton<IOrganizationMembershipStore>(memberships);
        return Task.CompletedTask;
    }

    [Fact]
    public Task TheSameRuleOnAzureTables() => RunAsync(1, 0, 2, Telling);
}

file static class SequenceStores
{
    public static async Task SqlAsync(AuthagonalTestFactory factory, List<IAsyncDisposable> owned, SqlDataSource source)
    {
        owned.Add(source);
        var t = await source.EnsureTablesAsync(["Users", "Emails", "Logins", "ExtIds", "Members", "ByUser"]);
        factory.UserStoreOverride = new SqlUserStore(t["Users"], t["Emails"], t["Logins"], t["ExtIds"], null, null, EnvPartitioner.Live);
        var memberships = new SqlOrganizationMembershipStore(t["Members"], t["ByUser"], EnvPartitioner.Live);
        factory.OverrideStores = services => services.AddSingleton<IOrganizationMembershipStore>(memberships);
    }
}
