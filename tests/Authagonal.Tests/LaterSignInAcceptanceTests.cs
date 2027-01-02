using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// What a sign-in asks before it records its address on the account. A later sign-in of a linked account asks what
/// the first adoption asks about the address.
/// </summary>
[Collection("Azurite")]
public sealed class LaterSignInAcceptanceTests : IAsyncLifetime, IClassFixture<DynamoFixture>
{
    private const string Email = "ceo@acme.com";
    private const string SpEntityId = "https://sp.test/later";

    private readonly OidcMockHandler _idp = new() { Email = Email, Subject = "upstream-ceo" };
    private readonly UserinfoHandler _userinfo;
    private readonly AuthagonalTestFactory _factory;
    private HttpClient _client = null!;
    private HttpClient _admin = null!;
    private int _organizationLists;
    private int _organizationReads;
    private readonly DynamoFixture _dynamo;
    private ISsoDomainStore? _routeReads;
    private string? _fault;
    private bool _timesOut;
    private string? _cancelAt;
    private bool _routeRead;
    private bool _staleWrites;
    private int _refusedWrites;
    private readonly RequestWatch _requests = new();

    public LaterSignInAcceptanceTests(AzuriteFixture azurite, DynamoFixture dynamo)
    {
        _dynamo = dynamo;
        _userinfo = new UserinfoHandler(_idp);
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _userinfo,
            AzuriteConnectionString = azurite.ConnectionString,
        };
        _factory.OverrideStores = services =>
        {
            services.AddSingleton<IStartupFilter>(_requests);
            services.AddSingleton(Intercept<IUserStore>.Around(_factory.UserStore, (method, args, call) =>
            {
                if (method.Name == nameof(IUserStore.GetAsync) && _routeRead)
                {
                    CancelHere("user read", (CancellationToken)args[1]!);
                    if (Fails("user read")) throw Failure("the user store cannot be read");
                }

                if (method.Name == nameof(IUserStore.UpdateAsync) && UserInviteOperations.HasAccepted((AuthUser)args[0]!))
                {
                    if (Fails("user write")) throw Failure("the user store cannot be written");
                    if (_staleWrites)
                    {
                        _refusedWrites++;
                        throw new InvalidOperationException("the account has changed since it was read");
                    }
                }

                return call();
            }));
            services.AddSingleton(Intercept<IOrganizationStore>.Around(_factory.OrganizationStore, (method, _, call) =>
            {
                if (method.Name == nameof(IOrganizationStore.ListAsync) && ++_organizationLists == 2
                    && Fails("organization list"))
                    throw Failure("the organizations cannot be listed");
                if (method.Name == nameof(IOrganizationStore.GetAsync)) _organizationReads++;
                return call();
            }));
            services.AddSingleton(Intercept<ISsoDomainStore>.Around(_factory.SsoDomainStore, (method, args, call) =>
            {
                if (method.Name != nameof(ISsoDomainStore.GetAsync))
                    return call();
                _routeRead = true;
                CancelHere("route read", (CancellationToken)args[1]!);
                if (Fails("route read")) throw Failure("the route store cannot be read");
                return _routeReads is { } other
                    ? other.GetAsync((string)args[0]!, (CancellationToken)args[1]!)
                    : call();
            }));
        };
    }

    private IUserStore Users => _factory.UserStore;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData(false)]
    [InlineData("false")]
    public async Task ATokenSayingTheAddressIsUnverified_RecordsNothing(object emailVerified)
    {
        var connection = await OidcConnectionAsync(null, ["acme.com"]);
        var id = await LinkedAsync($"oidc:{connection}", "upstream-ceo");
        _idp.ExtraIdTokenClaims["email_verified"] = emailVerified;

        await SignInAsync("oidc", connection, Email);

        Assert.False(await HasRecordAsync(id));
        Assert.Equal(0, _userinfo.Calls);
    }

    [Fact]
    public async Task UserinfoSayingTheAddressIsUnverified_RecordsNothing()
    {
        var connection = await OidcConnectionAsync(null, ["acme.com"]);
        var id = await LinkedAsync($"oidc:{connection}", "upstream-ceo");
        _idp.OmitEmailVerified = true;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = false };

        await SignInAsync("oidc", connection, Email);

        Assert.False(await HasRecordAsync(id));
        Assert.Equal(1, _userinfo.Calls);
    }

    [Fact]
    public async Task AnAddressFromUserinfoThatSaysItIsUnverified_RecordsNothing()
    {
        var connection = await OidcConnectionAsync(null, ["acme.com"]);
        var id = await LinkedAsync($"oidc:{connection}", "upstream-ceo");
        _idp.OmitEmailVerified = true;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = false };

        await SignInAsync("oidc", connection, "");

        Assert.False(await HasRecordAsync(id));
        Assert.Equal(1, _userinfo.Calls);
    }

    // As at adoption: userinfo that cannot be read says nothing.
    [Fact]
    public async Task UserinfoThatCannotBeRead_RecordsAsAdoptionAdopts()
    {
        var connection = await OidcConnectionAsync(null, ["acme.com"]);
        var id = await LinkedAsync($"oidc:{connection}", "upstream-ceo");
        _idp.OmitEmailVerified = true;
        _userinfo.Claims = null;

        await SignInAsync("oidc", connection, Email);

        Assert.True(await HasRecordAsync(id));
        Assert.Equal(1, _userinfo.Calls);
    }

    // What userinfo disowns is remembered, so that the sign-ins after it neither list the organizations nor ask again.
    [Fact]
    public async Task ASignInUserinfoDisowns_ListsAndAsksOnce()
    {
        var connection = await OidcConnectionAsync(null, []);
        var id = await LinkedAsync($"oidc:{connection}", "upstream-ceo");
        _idp.OmitEmailVerified = true;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = false };
        _organizationLists = 0;

        for (var visit = 0; visit < 10; visit++)
            Assert.Equal(id, await SignInAsync("oidc", connection, visit % 2 == 0 ? Email : "CEO@Acme.com"));

        Assert.False(await HasRecordAsync(id));
        Assert.Equal(1, _userinfo.Calls);
        // The sign-in rules' copy, and the one check.
        Assert.Equal(2, _organizationLists);
    }

    // It is kept for that address, subject and connection, and no other.
    [Theory]
    [InlineData("address")]
    [InlineData("subject")]
    [InlineData("connection")]
    public async Task ADisownedAnswer_IsNotTakenForAnotherSignIn(string differs)
    {
        var connection = await OidcConnectionAsync(null, []);
        var id = await LinkedAsync($"oidc:{connection}", "upstream-ceo");
        _idp.OmitEmailVerified = true;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = false };
        await SignInAsync("oidc", connection, Email);
        var email = Email;
        switch (differs)
        {
            case "address":
                email = "cfo@acme.com";
                var account = (await Users.GetAsync(id))!;
                (account.Email, account.NormalizedEmail) = (email, email.ToUpperInvariant());
                await Users.UpdateAsync(account);
                break;
            case "subject":
                _idp.Subject = "upstream-second";
                break;
            default:
                connection = await OidcConnectionAsync(null, []);
                break;
        }
        if (differs != "address")
            await Users.AddLoginAsync(new ExternalLoginInfo { UserId = id, Provider = $"oidc:{connection}", ProviderKey = _idp.Subject });
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = email, ["email_verified"] = true };

        Assert.Equal(id, await SignInAsync("oidc", connection, email));

        Assert.True(await HasRecordAsync(id));
        Assert.Equal(2, _userinfo.Calls);
    }

    // It saves a call and no more: where the token now vouches for the address, userinfo is not in question.
    [Fact]
    public async Task ATokenThatNowVouchesForADisownedAddress_IsRecorded()
    {
        var connection = await OidcConnectionAsync(null, []);
        var id = await LinkedAsync($"oidc:{connection}", "upstream-ceo");
        _idp.OmitEmailVerified = true;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = false };
        await SignInAsync("oidc", connection, Email);
        _idp.OmitEmailVerified = false;

        await SignInAsync("oidc", connection, Email);

        Assert.True(await HasRecordAsync(id));
        Assert.Equal(1, _userinfo.Calls);
    }

    // Refused for it at first, and verified at the provider within the hour: the sign-in that then adopts the account
    // has userinfo's answer of today, and records.
    [Fact]
    public async Task AnAddressVerifiedSinceItWasDisowned_IsRecordedAsTheAccountIsAdopted()
    {
        var connection = await OidcConnectionAsync(null, ["acme.com"]);
        var account = await _factory.SeedTestUserAsync(email: Email);
        _idp.OmitEmailVerified = true;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = false };
        Assert.Null(await SignInAsync("oidc", connection, Email));
        _userinfo.Claims["email_verified"] = true;

        Assert.Equal(account.Id, await SignInAsync("oidc", connection, Email));

        Assert.True(await HasRecordAsync(account.Id));
    }

    [Fact]
    public async Task AnAnswerOfVerified_IsNotRemembered()
    {
        var connection = await OidcConnectionAsync(null, []);
        var id = await LinkedAsync($"oidc:{connection}", "upstream-ceo");
        _idp.OmitEmailVerified = true;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = true };
        await SignInAsync("oidc", connection, Email);
        var account = (await Users.GetAsync(id))!;
        account.CustomAttributes.Clear();
        await Users.UpdateAsync(account);
        _userinfo.Claims["email_verified"] = false;

        await SignInAsync("oidc", connection, Email);

        Assert.False(await HasRecordAsync(id));
        Assert.Equal(2, _userinfo.Calls);
    }

    // A first adoption of a confirmed account goes on to the later sign-in's question in the same request.
    [Fact]
    public async Task UserinfoIsAskedOnceForARequestThatAdoptsAndRecords()
    {
        var connection = await OidcConnectionAsync(null, ["acme.com"]);
        var account = await _factory.SeedTestUserAsync(email: Email);
        _idp.OmitEmailVerified = true;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Email, ["email_verified"] = true };

        await SignInAsync("oidc", connection, Email);

        Assert.True(await HasRecordAsync(account.Id));
        Assert.Equal(1, _userinfo.Calls);
    }

    // The first link of a confirmed account is an adoption that goes on to record, and the adoption's own answer
    // decides it: the organizations are not listed a second time.
    [Theory]
    [InlineData("oidc", "org-acme")]
    [InlineData("saml", "org-acme")]
    [InlineData("oidc", null)]
    public async Task AFirstLinkOfAConfirmedAccount_ListsTheOrganizationsOnce(string protocol, string? organization)
    {
        if (organization is not null)
            await OrganizationAsync(organization, "acme.com");
        var connection = protocol == "oidc"
            ? await OidcConnectionAsync(organization, organization is null ? [] : ["acme.com"])
            : await SamlConnectionAsync(organization, ["acme.com"]);
        // With no organization, a connection that links by address and lists no domain.
        if (organization is null)
        {
            var config = (await _factory.OidcProviderStore.GetAsync(connection))!;
            config.AutoLinkExistingByEmail = true;
            await _factory.OidcProviderStore.UpsertAsync(config);
        }
        var account = await _factory.SeedTestUserAsync(email: Email);
        _organizationLists = 0;

        Assert.Equal(account.Id, await SignInAsync(protocol, connection, Email));

        Assert.True(await HasRecordAsync(account.Id));
        // The sign-in rules' copy, and the adoption's.
        Assert.Equal(2, _organizationLists);
    }

    // A directory's account moves to a new address. A sign-in by the earlier person asserting it, which their
    // provider does not stand behind, records nothing, so an invitation still removes their sign-in.
    [Theory]
    [InlineData("token")]
    [InlineData("userinfo")]
    public async Task TheEarlierPersonsUnverifiedSignIn_LeavesThemAnAccountOfTheirOwnAfterAnInvitation(string says)
    {
        const string Alice = "alice@acme.test", Bob = "bob@partner.test";
        await OrganizationAsync("org-acme", "acme.test");
        var connection = await OidcConnectionAsync("org-acme", ["acme.test", "partner.test"]);
        var directory = await DirectoryAsync("org-acme");
        _idp.Subject = "upstream-alice";

        var created = await directory.PostAsJsonAsync("/scim/v2/Users", new { userName = Alice });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var id = (await Users.FindByEmailAsync(Alice))!.Id;
        Assert.Equal(id, await SignInAsync("oidc", connection, Alice));
        var moved = await directory.PatchAsJsonAsync($"/scim/v2/Users/{id}",
            new { Operations = new[] { new { op = "Replace", path = "userName", value = Bob } } });
        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync());
        Assert.Equal(Bob, (await Users.GetAsync(id))!.Email);
        await OrganizationAsync("org-acme", "acme.test", "partner.test");

        _idp.OmitEmailVerified = says == "userinfo";
        _idp.EmailVerified = false;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = Bob, ["email_verified"] = false };
        await SignInAsync("oidc", connection, Bob);
        Assert.False(await HasRecordAsync(id));

        var resent = await _admin.PostAsync($"/api/v1/profile/{id}/resend-invite", null);
        Assert.Equal(HttpStatusCode.OK, resent.StatusCode);
        var token = HttpUtility.ParseQueryString(
            new Uri(_factory.EmailService.SentEmails.Last().CallbackUrl).Query)["p"]!;
        var accepted = await _client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        _idp.OmitEmailVerified = false;
        _idp.EmailVerified = true;
        var hers = await SignInAsync("oidc", connection, Alice);

        Assert.NotNull(hers);
        Assert.NotEqual(id, hers);
        Assert.Empty(await Users.GetLoginsAsync(id));
    }

    // The directory's account signs in, another organization invites it and is deleted: its directory still moves it.
    // (Without the sign-in: OrganizationScimAcceptanceCarriedScenarios.)
    [Theory]
    [InlineData("patch")]
    [InlineData("put")]
    public async Task ADirectorysAccountThatHasSignedIn_IsStillItsToMoveAfterAnInvitingOrganizationIsDeleted(string verb)
    {
        const string Before = "x@acme.test", After = "x@acme-two.test";
        await OrganizationAsync("org-acme", "acme.test", "acme-two.test");
        await OrganizationAsync("org-beta", "beta.test");
        var connection = await OidcConnectionAsync("org-acme", ["acme.test"]);
        var directory = await DirectoryAsync("org-acme");
        var created = await directory.PostAsJsonAsync("/scim/v2/Users", new { userName = Before });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var id = (await Users.FindByEmailAsync(Before))!.Id;
        Assert.Equal(id, await SignInAsync("oidc", connection, Before));
        var added = await _admin.PostAsJsonAsync(
            "/api/v1/organizations/org-beta/members", new { userId = id, status = MembershipStatus.Invited });
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NoContent,
            (await _admin.DeleteAsync("/api/v1/organizations/org-beta")).StatusCode);
        var moved = verb == "patch"
            ? await directory.PatchAsJsonAsync($"/scim/v2/Users/{id}",
                new { Operations = new[] { new { op = "Replace", path = "userName", value = After } } })
            : await directory.PutAsJsonAsync($"/scim/v2/Users/{id}", new { userName = After });

        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync());
        Assert.Equal(After, (await Users.GetAsync(id))!.Email);
    }

    // An address with no domain is looked up nowhere: DynamoDB refuses an empty key.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAddressWithNoDomain_SignsInAgainAndIsRecorded(string protocol)
    {
        var db = _dynamo.CreateClient();
        var table = $"routes{Guid.NewGuid():N}";
        await DynamoTableProvisioner.EnsureTableAsync(db, table);
        _routeReads = new DynamoSsoDomainStore(new DynamoTable(db, table), EnvPartitioner.Live);
        var connection = protocol == "oidc"
            ? await OidcConnectionAsync(null, [])
            : await SamlConnectionAsync(null, []);
        var id = await LinkedAsync($"{protocol}:{connection}", protocol == "oidc" ? "upstream-ceo" : "saml-subject", "jsmith");

        Assert.Equal(id, await SignInAsync(protocol, connection, "jsmith"));

        Assert.True(await HasRecordAsync(id));
    }

    // Adoption and account creation both stop at a domain routed to another connection.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ADomainRoutedToAnotherConnection_RecordsNothing(string protocol)
    {
        var connection = protocol == "oidc"
            ? await OidcConnectionAsync(null, [])
            : await SamlConnectionAsync(null, []);
        await OidcConnectionAsync(null, ["acme.com"]);
        var id = await LinkedAsync($"{protocol}:{connection}", protocol == "oidc" ? "upstream-ceo" : "saml-subject");

        Assert.Equal(id, await SignInAsync(protocol, connection, Email));

        Assert.False(await HasRecordAsync(id));
    }

    // The token disowns the address without naming it, and userinfo names it and says it is verified.
    [Fact]
    public async Task ATokenThatDisownsAnAddressItDoesNotName_CreatesNoAccount()
    {
        var connection = await OidcConnectionAsync(null, ["acme.com"]);
        _idp.EmailVerified = false;
        _userinfo.Claims = new() { ["sub"] = _idp.Subject, ["email"] = "new@acme.com", ["email_verified"] = true };

        Assert.Null(await SignInAsync("oidc", connection, ""));

        Assert.Null(await Users.FindByEmailAsync("new@acme.com"));
    }

    // A later sign-in asks at every visit while no record is there. What can say no is asked first, so the
    // organizations are listed to record, and otherwise only for the sign-in rules' own copy.
    [Theory]
    [InlineData("organization has not verified the domain", false)]
    [InlineData("organization's claim has lapsed", false)]
    [InlineData("organization connection, another holds the domain", false)]
    [InlineData("tenant connection, an organization holds the domain", false)]
    [InlineData("organization connection, no room on the account", false)]
    [InlineData("tenant connection, no room on the account", false)]
    [InlineData("tenant connection, domain routed elsewhere", false)]
    [InlineData("tenant connection, domain nobody holds", true)]
    [InlineData("organization connection, its own domain", true)]
    public async Task ALaterSignIn_ListsTheOrganizationsOnlyToRecord(string when, bool records)
    {
        var organization = when.StartsWith("tenant", StringComparison.Ordinal) ? null : "org-acme";
        await OrganizationAsync("org-other", "elsewhere.test");
        if (organization is not null)
            await OrganizationAsync(organization);
        if (when is "organization connection, no room on the account" or "organization connection, its own domain")
            await OrganizationAsync("org-acme", "acme.com");
        if (when == "organization's claim has lapsed")
            await _factory.OrganizationStore.UpsertAsync(new Organization
            {
                Id = "org-acme", Slug = "org-acme", DisplayName = "org-acme", Enabled = true, CreatedAt = DateTimeOffset.UtcNow,
                Domains = [new OrganizationDomain { Domain = "acme.com", VerifiedAt = DateTimeOffset.UtcNow, LapsedAt = DateTimeOffset.UtcNow }],
            });
        if (when.EndsWith("holds the domain", StringComparison.Ordinal))
            await OrganizationAsync("org-other", "acme.com");
        var connection = await OidcConnectionAsync(organization, []);
        if (when == "tenant connection, domain routed elsewhere")
            await OidcConnectionAsync(null, ["acme.com"]);
        var id = await LinkedAsync($"oidc:{connection}", "upstream-ceo");
        if (when.EndsWith("no room on the account", StringComparison.Ordinal))
        {
            var account = (await Users.GetAsync(id))!;
            account.CustomAttributes["big"] = new string('x', 32_450);
            await Users.UpdateAsync(account);
        }
        (_organizationLists, _organizationReads) = (0, 0);

        for (var visit = 0; visit < 10; visit++)
            Assert.Equal(id, await SignInAsync("oidc", connection, Email));

        Assert.Equal(records, await HasRecordAsync(id));
        Assert.Equal(records ? 2 : 1, _organizationLists);
        // The connection's organization is read once to record, and once as the first visit makes the membership.
        var made = organization is null ? 0 : 1;
        Assert.Equal(made + (records && organization is not null ? 1 : 0), _organizationReads);
    }

    // The record is of the account's address: a sign-in asserting another one records nothing, for either.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ALaterSignInAssertingAnotherAddress_RecordsNothing(string protocol)
    {
        var (connection, id) = await LinkedToATenantConnectionAsync(protocol);

        Assert.Equal(id, await SignInAsync(protocol, connection, "other@acme.com"));

        Assert.DoesNotContain(
            UserInviteOperations.ConfirmedByLinkAttribute, (await Users.GetAsync(id))!.CustomAttributes.Keys);
    }

    // A connection of no organization that lists the domain is trusted there, whoever else has verified it.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ADomainTheConnectionListsThatAnOrganizationHasVerified_IsRecorded(string protocol)
    {
        await OrganizationAsync("org-other", "acme.com");
        var connection = protocol == "oidc"
            ? await OidcConnectionAsync(null, ["acme.com"])
            : await SamlConnectionAsync(null, ["acme.com"]);
        var id = await LinkedAsync($"{protocol}:{connection}", protocol == "oidc" ? "upstream-ceo" : "saml-subject");

        Assert.Equal(id, await SignInAsync(protocol, connection, Email));

        Assert.True(await HasRecordAsync(id));
    }

    [Theory]
    [MemberData(nameof(Untrusted))]
    public async Task ALaterSignInThroughAnUntrustedConnection_RecordsNothing(string protocol, string when)
    {
        var connection = await UntrustedConnectionAsync(protocol, when);
        var id = await LinkedAsync($"{protocol}:{connection}", protocol == "oidc" ? "upstream-ceo" : "saml-subject");

        Assert.Equal(id, await SignInAsync(protocol, connection, Email));

        Assert.False(await HasRecordAsync(id));
    }

    [Theory]
    [MemberData(nameof(Untrusted))]
    public async Task AnAccountMadeByAnUntrustedConnection_HasNoRecord(string protocol, string when)
    {
        var connection = await UntrustedConnectionAsync(protocol, when);

        await SignInAsync(protocol, connection, Email);

        var made = await Users.FindByEmailAsync(Email);
        Assert.NotNull(made);
        Assert.False(UserInviteOperations.HasAccepted(made));
    }

    public static TheoryData<string, string> Untrusted()
    {
        var cases = new TheoryData<string, string>();
        foreach (var protocol in new[] { "oidc", "saml" })
            foreach (var when in new[] { "claim lapsed", "nobody has verified the domain", "another organization holds it" })
                cases.Add(protocol, when);
        return cases;
    }

    private async Task<string> UntrustedConnectionAsync(string protocol, string when)
    {
        // Another organization holding the domain is a tenant connection's case: an organization's own is refused.
        var organization = when == "another organization holds it" ? null : "org-acme";
        if (organization is null)
            await OrganizationAsync("org-other", "acme.com");
        else if (when == "claim lapsed")
            await _factory.OrganizationStore.UpsertAsync(LapsedOrganization(organization));
        else
            await OrganizationAsync(organization);
        return protocol == "oidc"
            ? await OidcConnectionAsync(organization, [])
            : await SamlConnectionAsync(organization, []);
    }

    private static Organization LapsedOrganization(string id) => new()
    {
        Id = id, Slug = id, DisplayName = id, Enabled = true, CreatedAt = DateTimeOffset.UtcNow,
        Domains =
        [
            new OrganizationDomain
            {
                Domain = "acme.com", VerifiedAt = DateTimeOffset.UtcNow, LapsedAt = DateTimeOffset.UtcNow,
            },
        ],
    };

    // The sign-in rules' copy of who has verified what only ever refuses. A claim that changed since it was taken,
    // by a write this process did not make, is read again before anything is recorded.
    [Theory]
    [InlineData("oidc", null)]
    [InlineData("saml", null)]
    [InlineData("oidc", "org-acme")]
    [InlineData("saml", "org-acme")]
    public async Task AClaimThatChangedSinceTheRulesWereRead_RecordsNothing(string protocol, string? organization)
    {
        if (organization is not null)
            await OrganizationAsync(organization, "acme.com");
        var connection = protocol == "oidc"
            ? await OidcConnectionAsync(organization, [])
            : await SamlConnectionAsync(organization, []);
        // Somebody else's sign-in has the copy read.
        await SignInAsync(protocol, connection, "other@acme.com");
        if (organization is null)
            await OrganizationAsync("org-other", "acme.com");
        else
            await _factory.OrganizationStore.UpsertAsync(LapsedOrganization(organization));
        var id = await LinkedAsync($"{protocol}:{connection}", protocol == "oidc" ? "upstream-second" : "saml-subject");
        _idp.Subject = "upstream-second";

        await SignInAsync(protocol, connection, Email);

        Assert.False(await HasRecordAsync(id));
    }

    // The record is a side note to a later sign-in: a store that throws while it is decided on or written leaves the
    // sign-in as it was, with nothing recorded, and the next one tries again. A store's own timeout can arrive as a
    // cancellation while the request is still wanted, and is such a throw too.
    [Theory]
    [InlineData("oidc", "route read", false)]
    [InlineData("oidc", "route read", true)]
    [InlineData("saml", "route read", false)]
    [InlineData("saml", "route read", true)]
    [InlineData("oidc", "organization list", false)]
    [InlineData("oidc", "organization list", true)]
    [InlineData("saml", "organization list", false)]
    [InlineData("saml", "organization list", true)]
    [InlineData("oidc", "user read", false)]
    [InlineData("oidc", "user read", true)]
    [InlineData("saml", "user read", false)]
    [InlineData("saml", "user read", true)]
    [InlineData("oidc", "user write", false)]
    [InlineData("oidc", "user write", true)]
    [InlineData("saml", "user write", false)]
    [InlineData("saml", "user write", true)]
    public async Task AStoreThatThrowsAtALaterSignIn_RecordsNothingAndLetsItGoOn(
        string protocol, string fault, bool timesOut)
    {
        var (connection, id) = await LinkedToATenantConnectionAsync(protocol);
        if (fault == "organization list")
            _factory.Services.GetRequiredService<IOptions<CacheOptions>>().Value.SignInRulesCacheSeconds = 0;
        (_fault, _timesOut, _organizationLists, _routeRead) = (fault, timesOut, 0, false);

        Assert.Equal(id, await SignInAsync(protocol, connection, Email));

        Assert.Null(_fault);
        Assert.False(await HasRecordAsync(id));
        Assert.Contains(_factory.LogSink.Messages, m => m.Contains("nothing is recorded"));

        Assert.Equal(id, await SignInAsync(protocol, connection, Email));
        Assert.True(await HasRecordAsync(id));
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ARecordRefusedAsStaleEveryTime_StillStopsTheSignIn(string protocol)
    {
        var (connection, id) = await LinkedToATenantConnectionAsync(protocol);
        _staleWrites = true;

        Assert.Null(await SignInAsync(protocol, connection, Email));

        Assert.Equal(5, _refusedWrites);
        Assert.False(await HasRecordAsync(id));
    }

    [Theory]
    [InlineData("oidc", "route read")]
    [InlineData("saml", "route read")]
    [InlineData("oidc", "user read")]
    [InlineData("saml", "user read")]
    public async Task ACancelledRequest_StillEndsALaterSignIn(string protocol, string at)
    {
        var (connection, id) = await LinkedToATenantConnectionAsync(protocol);
        (_cancelAt, _routeRead) = (at, false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SignInAsync(protocol, connection, Email));
        await _requests.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(_cancelAt);
        Assert.False(await HasRecordAsync(id));
        Assert.DoesNotContain(_factory.LogSink.Messages, m => m.Contains("nothing is recorded"));
    }

    /// <summary>A linked account at a connection of no organization that lists no domain.</summary>
    private async Task<(string Connection, string UserId)> LinkedToATenantConnectionAsync(string protocol)
    {
        var connection = protocol == "oidc"
            ? await OidcConnectionAsync(null, [])
            : await SamlConnectionAsync(null, []);
        return (connection,
            await LinkedAsync($"{protocol}:{connection}", protocol == "oidc" ? "upstream-ceo" : "saml-subject"));
    }

    private Exception Failure(string message) =>
        _timesOut ? new TaskCanceledException(message) : new IOException(message);

    private bool Fails(string fault)
    {
        if (_fault != fault) return false;
        _fault = null;
        return true;
    }

    private void CancelHere(string at, CancellationToken ct)
    {
        if (_cancelAt != at) return;
        _cancelAt = null;
        _requests.Abort();
        ct.ThrowIfCancellationRequested();
    }

    private Task<string> SamlConnectionAsync(string? organizationId, string[] allowedDomains) =>
        ConnectionAsync("/api/v1/saml/connections", new
        {
            connectionName = "s",
            entityId = SpEntityId,
            metadataXml = SamlTestHelper.BuildIdpMetadata(),
            organizationId,
            allowedDomains,
            jitProvisioningEnabled = true,
        });

    /// <summary>Signs in through the connection and returns the account the session is for, or null.</summary>
    private async Task<string?> SignInAsync(string protocol, string connection, string email)
    {
        var browser = _factory.CreateClient(new() { AllowAutoRedirect = false });
        HttpResponseMessage callback;
        if (protocol == "oidc")
        {
            _idp.Email = email;
            var login = await browser.GetAsync($"/oidc/{connection}/login?returnUrl=/");
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
            _idp.Nonce = qs["nonce"]!;
            callback = await browser.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(qs["state"]!)}");
        }
        else
        {
            var start = await browser.GetAsync($"/saml/{connection}/login");
            var query = HttpUtility.ParseQueryString(new Uri(start.Headers.Location!.ToString()).Query);
            using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(deflate, Encoding.UTF8);
            var doc = new XmlDocument();
            doc.LoadXml(await reader.ReadToEndAsync());
            var response = SamlTestHelper.BuildSignedResponse(
                $"{AuthagonalTestFactory.TestIssuer}/saml/{connection}/acs", SpEntityId, "saml-subject",
                inResponseTo: doc.DocumentElement!.GetAttribute("ID"), email: email);
            callback = await browser.PostAsync($"/saml/{connection}/acs",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));
        }

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var session = await browser.GetAsync("/api/auth/session");
        return session.IsSuccessStatusCode
            ? (await session.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetString()
            : null;
    }

    private async Task<string> OidcConnectionAsync(string? organizationId, string[] allowedDomains) =>
        await ConnectionAsync("/api/v1/oidc/connections", new
        {
            connectionName = "c",
            metadataLocation = $"{_idp.Issuer}/.well-known/openid-configuration",
            clientId = "test-oidc-client",
            clientSecret = "test-oidc-secret",
            redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
            organizationId,
            allowedDomains,
            jitProvisioningEnabled = true,
        });

    private async Task<string> ConnectionAsync(string url, object body)
    {
        var response = await _admin.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
    }

    private async Task<HttpClient> DirectoryAsync(string organizationId)
    {
        var (_, token) = await _factory.SeedScimClientAsync(
            $"directory-{organizationId}", organizationId, organizationScoped: true);
        var directory = _factory.CreateClient();
        directory.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return directory;
    }

    private Task OrganizationAsync(string id, params string[] verified) =>
        _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = id, Slug = id, DisplayName = id, Enabled = true, CreatedAt = DateTimeOffset.UtcNow,
            Domains = [.. verified.Select(d => new OrganizationDomain { Domain = d, VerifiedAt = DateTimeOffset.UtcNow })],
        });

    /// <summary>An unconfirmed account, linked to a connection's subject, with nothing on record.</summary>
    private async Task<string> LinkedAsync(string provider, string subject, string email = Email)
    {
        var account = await _factory.SeedTestUserAsync(email: email);
        account.EmailConfirmed = false;
        await Users.UpdateAsync(account);
        await Users.AddLoginAsync(new ExternalLoginInfo { UserId = account.Id, Provider = provider, ProviderKey = subject });
        return account.Id;
    }

    private async Task<bool> HasRecordAsync(string userId) =>
        UserInviteOperations.HasAccepted((await Users.GetAsync(userId))!);

    /// <summary>The request the host is serving, to abort it, and when one aborted has been dealt with.</summary>
    private sealed class RequestWatch : IStartupFilter
    {
        private HttpContext? _current;

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Abort() => _current!.Abort();

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, following) =>
            {
                _current = context;
                var aborted = context.RequestAborted;
                try
                {
                    await following(context);
                }
                finally
                {
                    if (aborted.IsCancellationRequested) Cancelled.TrySetResult();
                }
            });
            next(app);
        };
    }

    /// <summary>The mock provider with its userinfo answer chosen by the test; null answers 500.</summary>
    private sealed class UserinfoHandler(HttpMessageHandler idp) : DelegatingHandler(idp)
    {
        public Dictionary<string, object>? Claims { get; set; }
        public int Calls { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/userinfo", StringComparison.Ordinal))
                return base.SendAsync(request, ct);

            Calls++;
            return Task.FromResult(Claims is null
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(Claims), Encoding.UTF8, "application/json"),
                });
        }
    }
}
