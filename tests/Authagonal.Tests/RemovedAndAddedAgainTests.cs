using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// Somebody removed from an organisation and added again has what they had before: the organisation on their
/// account, and a directory that had them on file may add them again. A suspension counts in the organisation it
/// is in. Run against each shipped user store, since what a removal remembers is part of the user record.
/// </summary>
public abstract class RemovedAndAddedAgainScenarios : IAsyncLifetime
{
    private const string Acme = "org-acme";
    private const string Labs = "org-labs";
    private const string Password = "Test1234!";
    private const string RedirectUri = "https://app.test/callback";
    private const string Verifier = "verifier-of-sufficient-length-1234567890-abcdefghijklmnop";
    private const string Users = "/scim/v2/Users";

    protected readonly UserStoreSources Stores = new();
    private readonly OidcMockHandler _oidc = new() { Email = "ada@acme.test", Subject = "upstream-ada" };
    private AuthagonalTestFactory _factory = null!;
    private Authagonal.SqlProvider.Sql.SqlDataSource _state = null!;
    private IUserStore _users = null!;
    private HttpClient _admin = null!;
    private HttpClient _directory = null!;
    private HttpClient _labs = null!;

    // Each runs once, ahead of the server's next write of this kind that it matches.
    private Func<AuthUser, Task>? _beforeAccountWrite;
    private Func<Task>? _beforeMembershipDelete;
    private Func<Task>? _beforeMembershipUpsert;

    protected abstract Task<IUserStore> CreateUserStoreAsync();

    public async Task InitializeAsync()
    {
        _users = await CreateUserStoreAsync();
        _state = SqlTestSource.Sqlite();
        var state = await _state.EnsureTablesAsync(["OidcState", "SamlReplay"]);
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidc,
            UserStoreOverride = Intercept<IUserStore>.Around(_users, (method, args, call) =>
                method.Name == nameof(IUserStore.UpdateAsync) && args[0] is AuthUser written
                && _beforeAccountWrite is { } before && written.OrganizationId == Acme
                    ? AfterAsync(() => { _beforeAccountWrite = null; return before(written); }, call)
                    : call()),
            ConfigureServices = services =>
            {
                services.AddSingleton(Intercept<IOrganizationMembershipStore>.Around(_factory.OrganizationMembershipStore,
                    (method, _, call) =>
                    {
                        if (method.Name == nameof(IOrganizationMembershipStore.DeleteAsync) && _beforeMembershipDelete is { } before)
                        {
                            _beforeMembershipDelete = null;
                            return AfterAsync(before, call);
                        }
                        if (method.Name == nameof(IOrganizationMembershipStore.UpsertAsync) && _beforeMembershipUpsert is { } ahead)
                        {
                            _beforeMembershipUpsert = null;
                            return AfterAsync(ahead, call);
                        }
                        return call();
                    }));
                services.AddSingleton<IOidcStateStore>(new SqlOidcStateStore(state["OidcState"], TimeSpan.FromMinutes(10)));
                services.AddSingleton<ISamlReplayCache>(new SqlSamlReplayCache(state["SamlReplay"], TimeSpan.FromMinutes(10)));
            },
        };
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _admin = Bearer(await _factory.GetAdminTokenAsync(client));
        await OrganizationAsync(Acme, "acme", "acme.test");
        await OrganizationAsync(Labs, "labs", "labs.test");
        _directory = Bearer((await _factory.SeedScimClientAsync("directory-acme", Acme, organizationScoped: true)).RawToken);
        _labs = Bearer((await _factory.SeedScimClientAsync("directory-labs", Labs, organizationScoped: true)).RawToken);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _state.DisposeAsync();
        await Stores.DisposeAsync();
    }

    [Fact]
    public async Task AddedAgainByAnAdministrator_HasTheOrganizationBack()
    {
        var id = await MemberAsync("ada@acme.test");

        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);
        Assert.Null((await _users.GetAsync(id))!.OrganizationId);
        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members", new { userId = id }), HttpStatusCode.Created);

        await AssertBackAsync(id);
        Assert.Equal(Acme, OrganizationOf(await TokensAsync(await SignInAsync("ada@acme.test"), organization: null)));
    }

    [Fact]
    public async Task JoiningAgainThroughAVerifiedDomain_HasTheOrganizationBack()
    {
        await OrganizationAsync(Acme, "acme", "acme.test", autoMembership: true);
        var id = await MemberAsync("ada@acme.test");
        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);

        var client = await SignInAsync("ada@acme.test");
        Assert.Equal(Acme, OrganizationOf(await TokensAsync(client, organization: Acme)));

        await AssertBackAsync(id);
        Assert.Equal(Acme, OrganizationOf(await TokensAsync(client, organization: null)));
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task SigningInThroughTheOrganizationsConnection_HasTheOrganizationBack(string kind)
    {
        var id = await MemberAsync("ada@acme.test");
        var connection = await ConnectionAsync(kind, Acme);
        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);

        await FederateAsync(kind, connection);

        await AssertBackAsync(id);
    }

    [Fact]
    public async Task CreatedAgainByTheDirectoryThatDeletedThem_HasTheOrganizationBack()
    {
        var id = await MemberAsync("ada@acme.test");
        var body = Resource("ada@acme.test");
        await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created);
        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);
        Assert.Null((await _users.GetAsync(id))!.OrganizationId);

        await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created);

        await AssertBackAsync(id);
    }

    [Fact]
    public async Task AnOrganizationPutOnTheAccountSince_IsKept()
    {
        var id = await MemberAsync("ada@acme.test");
        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);
        var user = (await _users.GetAsync(id))!;
        user.OrganizationId = Labs;
        await _users.UpdateAsync(user);

        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members", new { userId = id }), HttpStatusCode.Created);

        Assert.Equal(Labs, (await _users.GetAsync(id))!.OrganizationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedByAnAdministrator_TheirDirectoryAddsThemAgain(bool directoryDeletedFirst)
    {
        // The directory made this account, at an address outside the organisation's verified domains.
        var body = Resource("ada@elsewhere.test");
        var id = (await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        if (directoryDeletedFirst)
            await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);
        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);

        // No other organisation can take it for that.
        var labs = new { userName = "ada@labs.test", emails = new[] { new { value = "ada@elsewhere.test", type = "work" } } };
        await OkAsync(_labs.PostAsJsonAsync(Users, labs), HttpStatusCode.Conflict);
        var again = await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created);

        Assert.Equal(id, again.GetProperty("id").GetString());
        Assert.Equal(MembershipStatus.Active, (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);
        await AssertBackAsync(id);
    }

    [Fact]
    public async Task RemovedByAnAdministrator_AnAccountTheDirectoryNeverHad_IsStillRefused()
    {
        var id = await MemberAsync("ada@elsewhere.test");
        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);

        var refused = await OkAsync(_directory.PostAsJsonAsync(Users, Resource("ada@elsewhere.test")), HttpStatusCode.Conflict);

        Assert.Equal("uniqueness", refused.GetProperty("scimType").GetString());
    }

    [Theory]
    [InlineData(MembershipStatus.Active, true)]
    [InlineData(MembershipStatus.Invited, false)]
    [InlineData(null, false)]
    public async Task ASuspension_CountsInTheOrganizationItIsIn(string? inTheOther, bool named)
    {
        var id = await UnderALegacyValueOfBothAsync();
        _factory.OrganizationMembershipStore.With(Acme, id, MembershipStatus.Suspended);
        if (inTheOther is not null)
            _factory.OrganizationMembershipStore.With(Labs, id, inTheOther);

        var tokens = await TokensAsync(await SignInAsync("ada@acme.test"), organization: null);

        Assert.Equal(named ? "old-acme" : null, OrganizationOf(tokens));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARemoval_KeepsALegacyValueThatNamesAnotherOrganizationOfTheirs(bool memberOfTheOther)
    {
        var id = await UnderALegacyValueOfBothAsync();
        _factory.OrganizationMembershipStore.With(Acme, id, MembershipStatus.Active);
        if (memberOfTheOther)
            _factory.OrganizationMembershipStore.With(Labs, id, MembershipStatus.Active);

        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);

        Assert.Equal(memberOfTheOther ? "old-acme" : null, (await _users.GetAsync(id))!.OrganizationId);
        var tokens = await TokensAsync(await SignInAsync("ada@acme.test"), organization: null);
        Assert.Equal(memberOfTheOther ? "old-acme" : null, OrganizationOf(tokens));
    }

    [Fact]
    public async Task RemovedAgainWhileBeingAddedBack_TheAccountDoesNotKeepTheOrganization()
    {
        var id = await MemberAsync("ada@acme.test");
        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);
        // The whole removal runs between the add reading the membership and writing the account.
        _beforeAccountWrite = _ => OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);

        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members", new { userId = id }), HttpStatusCode.Created);

        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync(Acme, id));
        Assert.Null((await _users.GetAsync(id))!.OrganizationId);
    }

    [Fact]
    public async Task AddedBackBetweenARemovalsTwoWrites_TheAccountDoesNotKeepTheOrganization()
    {
        var id = await MemberAsync("ada@acme.test");
        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _beforeAccountWrite = async _ =>
        {
            reached.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
        };
        var add = _admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members", new { userId = id });
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The removal has settled the account by the time it deletes the row, and the add writes the account here.
        _beforeMembershipDelete = async () =>
        {
            release.SetResult();
            await OkAsync(add, HttpStatusCode.Created);
        };

        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);

        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync(Acme, id));
        Assert.Null((await _users.GetAsync(id))!.OrganizationId);
    }

    // The directory's removal writes a removed row over the member, where automatic membership would take them back.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MadeAMemberWhileTheDirectoryRemovesThem_TheAccountDoesNotKeepTheOrganization(bool removedAndAdded)
    {
        await OrganizationAsync(Acme, "acme", "acme.test", autoMembership: true);
        var id = await MemberAsync("ada@acme.test");
        // Both run between the removal clearing the account and writing the removed row.
        _beforeMembershipUpsert = async () =>
        {
            if (!removedAndAdded)
            {
                await OkAsync(_admin.PutAsJsonAsync(Member(id), new { status = MembershipStatus.Active }));
                return;
            }
            await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);
            await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members", new { userId = id }), HttpStatusCode.Created);
        };

        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        Assert.Equal(MembershipStatus.Removed, (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);
        Assert.Null((await _users.GetAsync(id))!.OrganizationId);
    }

    [Fact]
    public async Task RemovedByTheDirectoryWhileBeingAddedBack_TheAccountDoesNotKeepTheOrganization()
    {
        await OrganizationAsync(Acme, "acme", "acme.test", autoMembership: true);
        var id = await MemberAsync("ada@acme.test");
        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);
        // The whole removal runs between the add reading the membership and writing the account.
        _beforeAccountWrite = _ => OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members", new { userId = id }), HttpStatusCode.Created);

        Assert.Equal(MembershipStatus.Removed, (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);
        Assert.Null((await _users.GetAsync(id))!.OrganizationId);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AValueThatNamedTwoOrganizations_IsBackWithEitherOfThem(string way)
    {
        var id = await UnderALegacyValueOfBothAsync();
        _factory.OrganizationMembershipStore.With(Acme, id, MembershipStatus.Active);
        _factory.OrganizationMembershipStore.With(Labs, id, MembershipStatus.Active);
        var connection = way == "admin" ? null : await ConnectionAsync(way, Acme);
        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);
        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Labs}/members/{id}"), HttpStatusCode.NoContent);
        Assert.Null((await _users.GetAsync(id))!.OrganizationId);

        if (connection is null)
            await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members", new { userId = id }), HttpStatusCode.Created);
        else
            await FederateAsync(way, connection);

        Assert.Equal("old-acme", (await _users.GetAsync(id))!.OrganizationId);
    }

    // An invitation is not yet a membership: what the removal took off stays noted until there is one.
    [Theory]
    [InlineData("accept")]
    [InlineData("status")]
    [InlineData("directory-create")]
    [InlineData("directory-patch")]
    [InlineData("domain")]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AddedBackAsInvited_HasTheOrganizationBackOnlyOnceActive(string way)
    {
        if (way == "domain")
            await OrganizationAsync(Acme, "acme", "acme.test", autoMembership: true);
        var id = await MemberAsync("ada@acme.test");
        var connection = way is "oidc" or "saml" ? await ConnectionAsync(way, Acme) : null;
        if (way == "accept")
        {
            // Confirming the address is what accepts an invitation.
            var unconfirmed = (await _users.GetAsync(id))!;
            unconfirmed.EmailConfirmed = false;
            await _users.UpdateAsync(unconfirmed);
        }
        await OkAsync(_admin.DeleteAsync(Member(id)), HttpStatusCode.NoContent);

        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members",
            new { userId = id, status = MembershipStatus.Invited }), HttpStatusCode.Created);

        await AssertNotYetBackAsync(id);
        switch (way)
        {
            case "accept":
                var client = _factory.CreateClient();
                await OkAsync(client.PostAsJsonAsync("/api/auth/forgot-password", new { email = "ada@acme.test" }));
                var link = _factory.EmailService.SentEmails.Last(e => e.Type == "password_reset").CallbackUrl;
                var token = HttpUtility.ParseQueryString(new Uri(link).Query)["p"]!;
                await OkAsync(client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "Another1234!" }));
                break;
            case "status":
                await OkAsync(_admin.PutAsJsonAsync(Member(id), new { status = MembershipStatus.Active }));
                break;
            case "directory-create":
                await OkAsync(_directory.PostAsJsonAsync(Users, Resource("ada@acme.test")), HttpStatusCode.Created);
                break;
            case "directory-patch":
                var off = new { userName = "ada@acme.test", emails = new[] { new { value = "ada@acme.test", type = "work" } }, active = false };
                await OkAsync(_directory.PostAsJsonAsync(Users, off), HttpStatusCode.Created);
                await AssertNotYetBackAsync(id);
                await OkAsync(_directory.PatchAsJsonAsync($"{Users}/{id}", new
                {
                    schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" },
                    Operations = new[] { new { op = "replace", path = "active", value = true } },
                }));
                break;
            case "domain":
                await TokensAsync(await SignInAsync("ada@acme.test"), organization: Acme);
                break;
            default:
                await FederateAsync(way, connection!);
                break;
        }

        Assert.Equal(MembershipStatus.Active, (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);
        await AssertBackAsync(id);
    }

    [Fact]
    public async Task InvitedWithTheOrganizationPutOnTheAccountByTheHost_KeepsIt()
    {
        var id = await AccountAsync("ada@acme.test", Acme);
        _factory.OrganizationMembershipStore.With(Acme, id, MembershipStatus.Invited);

        var tokens = await TokensAsync(await SignInAsync("ada@acme.test"), organization: null);

        Assert.Equal(Acme, OrganizationOf(tokens));
        Assert.Equal(Acme, (await _users.GetAsync(id))!.OrganizationId);
    }

    // -----------------------------------------------------------------------

    private async Task AssertNotYetBackAsync(string userId)
    {
        var user = (await _users.GetAsync(userId))!;
        Assert.Null(user.OrganizationId);
        Assert.Contains(OrganizationOperations.ClearedTagAttribute + Acme, user.CustomAttributes.Keys);
    }

    private static async Task AfterAsync(Func<Task> before, Func<object?> call)
    {
        await before();
        await (Task)call()!;
    }

    private static string Member(string userId) => $"/api/v1/organizations/{Acme}/members/{userId}";

    private static object Resource(string email) =>
        new { userName = "ada@acme.test", emails = new[] { new { value = email, type = "work" } }, active = true };

    private async Task<string> AccountAsync(string email, string? organization)
    {
        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            PasswordHash = _factory.Services.GetRequiredService<PasswordHasher>().HashPassword(Password),
            EmailConfirmed = true,
            LockoutEnabled = true,
            OrganizationId = organization,
            SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _users.CreateAsync(user);
        return user.Id;
    }

    private async Task<string> MemberAsync(string email)
    {
        var id = await AccountAsync(email, Acme);
        _factory.OrganizationMembershipStore.With(Acme, id, MembershipStatus.Active);
        return id;
    }

    // Two organisations backfilled from one free-text value, and an account still carrying it.
    private async Task<string> UnderALegacyValueOfBothAsync()
    {
        await OrganizationAsync(Acme, "acme", "acme.test", legacy: "old-acme");
        await OrganizationAsync(Labs, "labs", "labs.test", legacy: "old-acme");
        return await AccountAsync("ada@acme.test", "old-acme");
    }

    private async Task AssertBackAsync(string userId)
    {
        var user = (await _users.GetAsync(userId))!;
        Assert.Equal(Acme, user.OrganizationId);
        Assert.DoesNotContain(user.CustomAttributes.Keys, k =>
            k.StartsWith(OrganizationOperations.ClearedTagAttribute, StringComparison.Ordinal)
            || k.StartsWith(OrganizationOperations.DirectoryHadAttribute, StringComparison.Ordinal));
    }

    private Task OrganizationAsync(string id, string slug, string domain, bool autoMembership = false, string? legacy = null) =>
        _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = id,
            Slug = slug,
            DisplayName = slug,
            Enabled = true,
            AllowAutoMembership = autoMembership,
            Metadata = legacy is null ? [] : new() { ["legacyOrganizationId"] = legacy },
            Domains = [new OrganizationDomain { Domain = domain, VerifiedAt = DateTimeOffset.UtcNow }],
            CreatedAt = DateTimeOffset.UtcNow,
        });

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }

    private async Task<HttpClient> SignInAsync(string email)
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await OkAsync(client.PostAsJsonAsync("/api/auth/login", new { email, password = Password }));
        return client;
    }

    private static async Task<JsonElement> TokensAsync(HttpClient client, string? organization)
    {
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var authorize = await client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&scope={Uri.EscapeDataString("openid profile offline_access")}&state=xyz" +
            $"&code_challenge={challenge}&code_challenge_method=S256" +
            (organization is null ? "" : $"&organization={organization}"));
        var location = authorize.Headers.Location!.ToString();
        var code = HttpUtility.ParseQueryString(new Uri(location, UriKind.RelativeOrAbsolute).IsAbsoluteUri
            ? new Uri(location).Query : location)["code"];
        Assert.True(code is not null, $"authorize -> {location}");
        return await OkAsync(client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code!,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["code_verifier"] = Verifier,
        })));
    }

    private static string? OrganizationOf(JsonElement tokens)
    {
        var token = new JsonWebTokenHandler().ReadJsonWebToken(tokens.GetProperty("access_token").GetString()!);
        return token.TryGetPayloadValue<string>("org_id", out var value) ? value : null;
    }

    private async Task<string> ConnectionAsync(string kind, string organizationId)
    {
        object body = kind == "saml"
            ? new
            {
                connectionName = "s",
                entityId = "https://sp.test/again",
                metadataXml = SamlTestHelper.BuildIdpMetadata(),
                organizationId,
                allowedDomains = new[] { "acme.test" },
            }
            : new
            {
                connectionName = "c",
                metadataLocation = $"{_oidc.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                organizationId,
                allowedDomains = new[] { "acme.test" },
            };
        var response = await _admin.PostAsJsonAsync($"/api/v1/{kind}/connections", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"create failed: {response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
    }

    private Task FederateAsync(string kind, string connectionId) =>
        FederatedSignIn.RunAsync(_factory, _oidc, kind, connectionId, "https://sp.test/again");
}

[Collection("Azurite")]
public sealed class AzureRemovedAndAddedAgainTests(AzuriteFixture azurite) : RemovedAndAddedAgainScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() => Stores.AzureAsync(azurite);
}

public sealed class SqliteRemovedAndAddedAgainTests : RemovedAndAddedAgainScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() => Stores.SqlAsync(SqlTestSource.Sqlite());
}

[Collection("Postgres")]
public sealed class PostgresRemovedAndAddedAgainTests(PostgresFixture postgres) : RemovedAndAddedAgainScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() =>
        Stores.SqlAsync(SqlTestSource.Postgres(postgres.ConnectionString));
}

[Collection("Dynamo")]
public sealed class DynamoRemovedAndAddedAgainTests(DynamoFixture dynamo) : RemovedAndAddedAgainScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() => Stores.DynamoAsync(dynamo);
}
