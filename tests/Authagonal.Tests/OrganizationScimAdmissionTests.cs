using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Server.Services.OrganizationEvents;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Authagonal.Tests;

/// <summary>
/// The host's apps and a directory's writes, with the real orchestrator and one app: which writes ask it, what the
/// directory is told when it says no or fails, and what is left of a person who was not let in.
/// </summary>
public sealed class OrganizationScimAdmissionTests : IAsyncDisposable
{
    private const string Acme = "org_acme";
    private const string Users = "/scim/v2/Users";
    private const string AppUrl = "https://places.host.test/hooks";
    private const string AppKey = "key-of-the-app";
    private const string NoPlaces = "No places left on this plan";

    private readonly AuthagonalTestFactory _factory = new();
    private readonly FakeApp _app = new();
    private readonly OrganizationEventLog _events;
    private HookedMembershipStore _members = null!;
    private string _appUrl = AppUrl;

    public OrganizationScimAdmissionTests()
    {
        _factory.Configuration["Scim:DeactivateAccounts"] = "true";
        _events = _factory.EnableOrganizationEvents();
        var events = _factory.AfterAuthagonalCore!;
        _factory.AfterAuthagonalCore = services =>
        {
            services.AddSingleton<IOrganizationMembershipStore>(
                _members = new HookedMembershipStore(_factory.OrganizationMembershipStore));
            events(services);
            services.RemoveAll<IProvisioningOrchestrator>();
            services.AddScoped<IProvisioningOrchestrator, TccProvisioningOrchestrator>();
            services.RemoveAll<IProvisioningAppProvider>();
            services.AddSingleton<IProvisioningAppProvider>(new OneApp(() => new ProvisioningApp("places", _appUrl, AppKey)));
            services.AddHttpClient("Provisioning").ConfigurePrimaryHttpMessageHandler(() => _app);
        };
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    // ----- helpers -----

    private async Task<HttpClient> DirectoryAsync()
    {
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = Acme,
            Slug = "acme",
            DisplayName = "Acme",
            CreatedAt = DateTimeOffset.UtcNow,
            Domains = [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
        });
        var (_, token) = await _factory.SeedScimClientAsync("directory", Acme, [], organizationScoped: true);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>The ways a directory lets somebody in, each with the person as they are before it.</summary>
    public static TheoryData<string> WaysIn => ["create", "join", "invited", "suspended", "posted", "opened"];

    private async Task<AuthUser?> BeforeAsync(string way)
    {
        if (way == "create")
            return null;
        var account = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = "ada@acme.test",
            NormalizedEmail = "ADA@ACME.TEST",
            FirstName = "Given",
            LastName = "Family",
            IsActive = way is not ("suspended" or "opened"),
            // Made for somebody else, so nothing the app is told can come from here.
            OrganizationId = "org_other",
            SecurityStamp = "stamp",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _factory.UserStore.CreateAsync(account);
        if (way != "join")
            _factory.OrganizationMembershipStore.With(
                Acme, account.Id, way == "invited" ? MembershipStatus.Invited : way == "opened" ? MembershipStatus.Active : MembershipStatus.Suspended, "Editor");
        return account;
    }

    private static Task<HttpResponseMessage> LetInAsync(HttpClient directory, string way, string? id, CancellationToken ct = default) => way switch
    {
        "create" or "join" or "posted" => directory.PostAsJsonAsync(
            Users, new { userName = "ada@acme.test", externalId = "ext-1", active = true }, ct),
        "suspended" => directory.PutAsJsonAsync(
            $"{Users}/{id}", new { userName = "ada@acme.test", name = new { givenName = "Ada" }, active = true }, ct),
        _ => PatchAsync(directory, id!, ("active", "True"), ("name.givenName", "Ada")),
    };

    private static Task<HttpResponseMessage> PatchAsync(HttpClient directory, string id, params (string Path, object Value)[] edits) =>
        directory.PatchAsJsonAsync($"{Users}/{id}", new { Operations = edits.Select(e => new { op = "Replace", path = e.Path, value = e.Value }) });

    private async Task<string> StateAsync() => JsonSerializer.Serialize(new
    {
        Accounts = (await _factory.UserStore.ListAsync(null, 0, 100)).Users
            .Select(u => new { u.Id, u.Email, u.FirstName, u.LastName, u.IsActive, u.EmailConfirmed, u.OrganizationId, u.CustomAttributes }),
        Members = await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme),
        Records = (await _factory.UserProvisionStore.GetByUserAsync(
            (await _factory.UserStore.ListAsync(null, 0, 100)).Users.FirstOrDefault()?.Id ?? "")).Select(r => r.AppId),
    });

    /// <summary>The request was not done: nothing is stored, told, recorded or announced that was not before.</summary>
    private async Task NothingCameOfItAsync(string before)
    {
        await NothingIsLeftAsync(before);
        await _events.ExpectTypesAsync(Acme);
    }

    private async Task NothingIsLeftAsync(string before)
    {
        Assert.Equal(before, await StateAsync());
        Assert.Empty(_factory.AuthHook.UserCreations);
        Assert.Empty(_factory.AuthHook.UserUpdates);
        Assert.Empty(_factory.AuditLog.Entries);
    }

    private static async Task<string> DetailAsync(HttpResponseMessage response, HttpStatusCode status, string? scimType)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {body}");
        var error = JsonDocument.Parse(body).RootElement;
        Assert.Equal(scimType, error.TryGetProperty("scimType", out var type) ? type.GetString() : null);
        return error.GetProperty("detail").GetString()!;
    }

    // ----- who is asked about -----

    [Theory]
    [MemberData(nameof(WaysIn))]
    public async Task EveryWayIn_AsksTheApp_AboutThisOrganisation(string way)
    {
        var directory = await DirectoryAsync();
        var person = await BeforeAsync(way);
        (bool Member, bool? Open)? whileAsked = null;
        _app.Answer = async path =>
        {
            if (path == "/try")
                whileAsked = (
                    (await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme)).Any(m => m.Status == MembershipStatus.Active),
                    person is null ? null : (await _factory.UserStore.GetAsync(person.Id))!.IsActive);
            return null;
        };

        var answer = await LetInAsync(directory, way, person?.Id);

        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
        var id = (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        Assert.Equal(["/try", "/confirm"], _app.Calls.Select(c => c.Path));
        var asked = JsonDocument.Parse(_app.Calls[0].Body).RootElement;
        Assert.Equal((Acme, id), (asked.GetProperty("organizationId").GetString(), asked.GetProperty("userId").GetString()));
        // Nothing of it was written while the app was still being asked.
        Assert.Equal((way == "opened", person?.IsActive), whileAsked);

        var account = (await _factory.UserStore.GetAsync(id))!;
        Assert.True(account.IsActive);
        Assert.Equal(person?.OrganizationId ?? Acme, account.OrganizationId);
        Assert.Equal(MembershipStatus.Active, (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);
    }

    [Fact]
    public async Task NothingElse_AsksTheApp()
    {
        var directory = await DirectoryAsync();
        var body = new { userName = "ada@acme.test", externalId = "ext-1", active = true };
        var made = await directory.PostAsJsonAsync(Users, body);
        var id = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await _factory.UserStore.CreateAsync(new AuthUser { Id = "bob", Email = "bob@acme.test", NormalizedEmail = "BOB@ACME.TEST" });
        _app.Calls.Clear();

        foreach (var request in new Func<Task<HttpResponseMessage>>[]
                 {
                     () => directory.PutAsJsonAsync($"{Users}/{id}", body),
                     () => PatchAsync(directory, id, ("active", "True"), ("name.givenName", "Ada")),
                     () => PatchAsync(directory, id, ("active", "False")),
                     () => PatchAsync(directory, id, ("name.givenName", "Augusta")),
                     () => directory.PostAsJsonAsync(Users, new { userName = "off@acme.test", active = false }),
                 })
        {
            var answer = await request();
            Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
        }

        // Refused for what it asks, which is known before there is anything to ask an app.
        await DetailAsync(await PatchAsync(directory, id, ("active", "True"), ("emails[type eq \"work\"].value", "bob@acme.test")),
            HttpStatusCode.Conflict, "uniqueness");
        await DetailAsync(await PatchAsync(directory, id, ("active", "True"), ("emails[type eq \"work\"].value", "nobody")),
            HttpStatusCode.BadRequest, "invalidValue");
        Assert.Equal(HttpStatusCode.NoContent, (await directory.DeleteAsync($"{Users}/{id}")).StatusCode);

        Assert.Empty(_app.Calls);
    }

    // ----- no -----

    [Theory]
    [MemberData(nameof(WaysIn))]
    public async Task ARefusal_IsPassedOnInTheAppsWords_AndNothingCameOfIt(string way)
    {
        var directory = await DirectoryAsync();
        var person = await BeforeAsync(way);
        var before = await StateAsync();
        _app.On("/try", () => FakeApp.Json("""{"approved":false,"reason":"No places left on this plan","emailVerified":true,"customAttributes":{"plan":"basic"}}"""));

        var refused = await LetInAsync(directory, way, person?.Id);

        Assert.Equal(NoPlaces, await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue"));
        Assert.Equal(["/try", "/cancel"], _app.Calls.Select(c => c.Path));
        await NothingCameOfItAsync(before);

        _app.Answer = null;
        Assert.True((await LetInAsync(directory, way, person?.Id)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task ARefusalWithoutAReason_StillSaysSomething()
    {
        var directory = await DirectoryAsync();
        _app.On("/try", () => FakeApp.Json("""{"approved":false,"reason":" "}"""));

        Assert.Equal("The user was refused.",
            await DetailAsync(await LetInAsync(directory, "create", null), HttpStatusCode.BadRequest, "invalidValue"));
    }

    [Fact]
    public async Task AnyOtherFailure_IsOneFixed503_ThatSaysNothingOfTheApp()
    {
        var directory = await DirectoryAsync();
        var before = await StateAsync();
        var details = new List<string>();
        foreach (var (url, path, answer) in new (string, string, Func<HttpResponseMessage>)[]
                 {
                     (AppUrl, "/try", () => FakeApp.Json("""{"approved":false,"reason":"internal words"}""", HttpStatusCode.InternalServerError)),
                     (AppUrl, "/try", () => FakeApp.Json("""{"approved":false,"reason":"internal words"}""", HttpStatusCode.Forbidden)),
                     (AppUrl, "/try", () => throw new HttpRequestException($"could not connect to {AppUrl}")),
                     (AppUrl, "/try", () => throw new TaskCanceledException("timed out")),
                     (AppUrl, "/try", () => new HttpResponseMessage { Content = new StringContent("<html>internal words</html>", Encoding.UTF8, "text/html") }),
                     (AppUrl, "/confirm", () => FakeApp.Json("internal words", HttpStatusCode.InternalServerError)),
                     // The guard on outbound calls.
                     ("http://169.254.169.254/hooks", "/try", () => throw new InvalidOperationException("called")),
                 })
        {
            _appUrl = url;
            _app.On(path, answer);

            var response = await LetInAsync(directory, "create", null);

            details.Add(await DetailAsync(response, HttpStatusCode.ServiceUnavailable, null));
            var body = await response.Content.ReadAsStringAsync();
            foreach (var secret in new[] { "internal", "host.test", "169.254", AppKey, "places", "   at ", "Exception" })
                Assert.DoesNotContain(secret, body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Single(details.Distinct());
        await NothingCameOfItAsync(before);
    }

    // ----- names an earlier release could store -----

    // Releases up to 0.32.0 stored any attribute name of up to 64 characters that a registration sent, these two
    // among them. They say nothing about this server's writes.
    [Theory]
    [InlineData("posted", false)]
    [InlineData("posted", true)]
    [InlineData("opened", false)]
    [InlineData("opened", true)]
    public async Task AMemberCarryingAShortMarkName_IsAnsweredAsAnyMember(string way, bool both)
    {
        var directory = await DirectoryAsync();
        var person = (await BeforeAsync("join"))!;
        var account = (await _factory.UserStore.GetAsync(person.Id))!;
        account.CustomAttributes[$"authagonal:scim_pending_admission:{Acme}"] = "true";
        if (both)
            account.CustomAttributes["authagonal:scim_pending_organization"] = Acme;
        await _factory.UserStore.UpdateAsync(account);
        await _factory.OrganizationMembershipStore.UpsertAsync(new OrganizationMembership
        {
            OrganizationId = Acme, UserId = person.Id, Status = MembershipStatus.Active, Roles = ["Editor"],
            Scim = new OrganizationMembershipScim { UserName = "ada@acme.test", ExternalId = "ext-1" },
        });

        if (way == "posted")
            await DetailAsync(await LetInAsync(directory, way, person.Id), HttpStatusCode.Conflict, "uniqueness");
        else
            Assert.True((await PatchAsync(directory, person.Id, ("active", "True"))).IsSuccessStatusCode);

        Assert.Empty(_app.Calls);
        Assert.False((await _factory.OrganizationMembershipStore.GetAsync(Acme, person.Id))!.Scim!.CreatedAccount);
        Assert.Empty(_factory.AuthHook.UserCreations);
    }

    // ----- a create that never finished -----

    [Theory]
    [InlineData("other.test")]
    [InlineData("nobody.test")]
    public async Task ACreateThatStoppedWhileTheAppWasAsked_IsTakenUpByTheSamePost(string domain)
    {
        var (directory, body, left) = await LeftUnfinishedAsync(domain);

        var answer = await directory.PostAsJsonAsync(Users, body);

        Assert.True(answer.StatusCode == HttpStatusCode.Created, await answer.Content.ReadAsStringAsync());
        var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, left!.Id))!;
        Assert.Equal((MembershipStatus.Active, true), (row.Status, row.Scim!.CreatedAccount));
        var account = (await _factory.UserStore.GetAsync(left.Id))!;
        Assert.Equal(domain == "other.test" ? null : Acme, account.OrganizationId);
        Assert.Empty(account.CustomAttributes);
        Assert.Single(_factory.AuthHook.UserCreations);
        Assert.DoesNotContain("scim_pending", _app.Calls[^2].Body);
    }

    [Theory]
    [InlineData("other.test")]
    [InlineData("nobody.test")]
    public async Task ACreateThatStopped_AndIsRefusedWhenSentAgain_LeavesNoAccount(string domain)
    {
        var (directory, body, left) = await LeftUnfinishedAsync(domain);
        // Longer ago than any request is still asking.
        var account = (await _factory.UserStore.GetAsync(left.Id))!;
        account.CreatedAt = DateTimeOffset.UtcNow.AddHours(-1);
        await _factory.UserStore.UpdateAsync(account);
        _app.On("/try", () => FakeApp.Json("""{"approved":false,"reason":"No places left on this plan"}"""));

        Assert.Equal(NoPlaces, await DetailAsync(await directory.PostAsJsonAsync(Users, body), HttpStatusCode.BadRequest, "invalidValue"));

        Assert.Empty((await _factory.UserStore.ListAsync(null, 0, 100)).Users);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task ACreateThatStoppedAfterTheAppConfirmed_AndIsRefused_DeletesFromTheApp_OrOwesIt(HttpStatusCode deleted)
    {
        var (directory, body, left) = await LeftUnfinishedAsync("nobody.test");
        var account = (await _factory.UserStore.GetAsync(left.Id))!;
        account.CreatedAt = DateTimeOffset.UtcNow.AddHours(-1);
        await _factory.UserStore.UpdateAsync(account);
        // What the app's confirm left before the process stopped.
        await _factory.UserProvisionStore.StoreAsync(new UserProvision
        {
            UserId = left.Id, AppId = "places", ProvisionedAt = DateTimeOffset.UtcNow.AddHours(-1), TransactionId = "stopped",
        });
        _app.Answer = path => Task.FromResult(path switch
        {
            "/try" => FakeApp.Json("""{"approved":false,"reason":"No places left on this plan"}"""),
            "DELETE" => new HttpResponseMessage(deleted),
            _ => null,
        });

        await DetailAsync(await directory.PostAsJsonAsync(Users, body), HttpStatusCode.BadRequest, "invalidValue");

        Assert.Contains(_app.Calls, call => call.Path == "DELETE");
        var owed = await ((IOwedCompensationStore)_factory.OwedCompensationStore).GetAsync(left.Id, "places");
        Assert.Equal(deleted != HttpStatusCode.OK, owed is not null);
        Assert.Empty((await _factory.UserStore.ListAsync(null, 0, 100)).Users);
    }

    /// <summary>Asking the apps takes seconds, and revoking the token does not stop a request already let in.</summary>
    [Fact]
    public async Task ACreateWhoseOrganisationIsDeletedWhileTheAppIsAsked_LeavesNothingBehind()
    {
        var directory = await DirectoryAsync();
        _app.Answer = async path =>
        {
            if (path == "/try")
            {
                await using var scope = _factory.Services.CreateAsyncScope();
                var deleted = await scope.ServiceProvider.GetRequiredService<OrganizationOperations>()
                    .DeleteAsync(Acme, "admin", CancellationToken.None);
                Assert.True(deleted.Succeeded, deleted.Error);
            }
            return null;
        };

        var response = await LetInAsync(directory, "create", null);

        Assert.False(response.IsSuccessStatusCode);
        Assert.Empty(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.Empty((await _factory.UserStore.ListAsync(null, 0, 100)).Users);
    }

    [Fact]
    public async Task ARefusedSecondCreate_LeavesTheAccountTheFirstIsStillAskingAbout()
    {
        var directory = await DirectoryAsync();
        HttpStatusCode? second = null;
        _app.Answer = async path =>
        {
            if (path != "/try" || second is not null)
                return null;
            second = 0;
            _app.Answer = called => Task.FromResult<HttpResponseMessage?>(
                called == "/try" ? FakeApp.Json("""{"approved":false,"reason":"No places left on this plan"}""") : null);
            second = (await LetInAsync(directory, "create", null)).StatusCode;
            return null;
        };

        var first = (await LetInAsync(directory, "create", null)).StatusCode;

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.BadRequest), (first, second));
        var member = Assert.Single(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.NotNull(await _factory.UserStore.GetAsync(member.UserId));
    }

    [Fact]
    public async Task ACreateThatStopped_AndIsSentAgainWithAnotherName_HoldsTheNewOne()
    {
        var (directory, _, left) = await LeftUnfinishedAsync("nobody.test");

        var answer = await directory.PostAsJsonAsync(Users, new
        {
            userName = "ada@acme.test", emails = new[] { new { value = "ada@nobody.test", primary = true } },
            name = new { givenName = "Ada", familyName = "Jones" }, active = true,
        });

        Assert.True(answer.StatusCode == HttpStatusCode.Created, await answer.Content.ReadAsStringAsync());
        var account = (await _factory.UserStore.GetAsync(left.Id))!;
        Assert.Equal(("Ada", "Jones"), (account.FirstName, account.LastName));
    }

    private async Task<(HttpClient Directory, object Body, AuthUser Left)> LeftUnfinishedAsync(string domain)
    {
        var directory = await DirectoryAsync();
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = "org_other", Slug = "other", DisplayName = "Other", CreatedAt = DateTimeOffset.UtcNow,
            Domains = [new OrganizationDomain { Domain = "other.test", VerifiedAt = DateTimeOffset.UtcNow }],
        });
        var body = new { userName = "ada@acme.test", emails = new[] { new { value = $"ada@{domain}", primary = true } }, active = true };

        // The account as it is while the app is asked, put back after: what a restart there leaves.
        AuthUser? left = null;
        _app.Answer = async path =>
        {
            if (path != "/try")
                return null;
            left = await _factory.UserStore.FindByEmailAsync($"ada@{domain}");
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        };
        await DetailAsync(await directory.PostAsJsonAsync(Users, body), HttpStatusCode.ServiceUnavailable, null);
        await _factory.UserStore.CreateAsync(left!);
        _app.Answer = null;

        return (directory, body, left!);
    }

    [Theory]
    [InlineData("other.test")]
    [InlineData("nobody.test")]
    public async Task AnUnfinishedAccountSomebodyHasSinceSignedInto_IsNotTakenUp(string domain)
    {
        var (directory, body, left) = await LeftUnfinishedAsync(domain);
        await _factory.UserStore.AddLoginAsync(new ExternalLoginInfo { UserId = left.Id, Provider = "google", ProviderKey = "g-1" });

        var answer = await directory.PostAsJsonAsync(Users, body);

        if (domain == "other.test")
            await DetailAsync(answer, HttpStatusCode.Conflict, "uniqueness");
        else
            Assert.False((await _factory.OrganizationMembershipStore.GetAsync(Acme, left.Id))!.Scim!.CreatedAccount);
    }

    // ----- half way -----

    [Theory]
    [MemberData(nameof(WaysIn))]
    public async Task AWriteThatFailsAfterTheAppAgreed_PutsBackWhatThereWas(string way)
    {
        var directory = await DirectoryAsync();
        var person = await BeforeAsync(way);
        if (way == "opened")
            // Only the account is written for them, and that is then what fails.
            await _factory.OrganizationMembershipStore.UpsertAsync(new OrganizationMembership
            {
                OrganizationId = Acme, UserId = person!.Id, Status = MembershipStatus.Active, Roles = ["Editor"],
                Scim = new OrganizationMembershipScim { UserName = "ada@elsewhere.test" },
            });
        var before = await StateAsync();
        _app.On("/try", () => FakeApp.Json("""{"emailVerified":true,"customAttributes":{"plan":"basic"}}"""));

        foreach (var failure in new[] { Failure.BeforeStoring, Failure.AfterStoring })
        {
            _app.Calls.Clear();
            _members.FailNextUpsert = failure;
            var request = way == "opened"
                ? PatchAsync(directory, person!.Id, ("active", "True"), ("userName", "ada.king@elsewhere.test"))
                : LetInAsync(directory, way, person?.Id);

            await DetailAsync(await request, HttpStatusCode.ServiceUnavailable, null);

            // The app counts them no more: it had never heard of them, so the account it made for them goes.
            Assert.Equal(["/try", "/confirm", "DELETE"], _app.Calls.Select(c => c.Path));
            // What was stored for a moment and taken back is announced as taken back, so only the first says nothing.
            if (failure == Failure.BeforeStoring)
                await NothingCameOfItAsync(before);
            else
                await NothingIsLeftAsync(before);
        }

        Assert.True((await LetInAsync(directory, way, person?.Id)).IsSuccessStatusCode);
    }

    [Theory]
    [InlineData("invited")]
    [InlineData("create")]
    public async Task AGroupRoleSetBeforeAStoredWriteFails_DoesNotKeepThePersonIn(string way)
    {
        var directory = await DirectoryAsync();
        var person = await BeforeAsync(way);
        var before = await StateAsync();
        _members.FailNextUpsert = Failure.AfterStoring;
        _members.AfterStore = written => ((IOrganizationMembershipStore)_factory.OrganizationMembershipStore).SetGroupRolesAsync(
            Acme, written.UserId, ["mapped"], DateTimeOffset.UtcNow.AddSeconds(1));

        await DetailAsync(await LetInAsync(directory, way, person?.Id), HttpStatusCode.ServiceUnavailable, null);

        Assert.Equal(["/try", "/confirm", "DELETE"], _app.Calls.Select(c => c.Path));
        await NothingIsLeftAsync(before);
    }

    [Fact]
    public async Task AnAppThatHadThePersonAlready_IsToldToCancel_WhenTheWriteFails()
    {
        var directory = await DirectoryAsync();
        var person = (await BeforeAsync("suspended"))!;
        await _factory.UserProvisionStore.StoreAsync(new UserProvision { UserId = person.Id, AppId = "places", ProvisionedAt = DateTimeOffset.UtcNow });
        var before = await StateAsync();
        _members.FailNextUpsert = Failure.BeforeStoring;

        await DetailAsync(await LetInAsync(directory, "suspended", person.Id), HttpStatusCode.ServiceUnavailable, null);

        Assert.Equal(["/try", "/confirm", "/cancel"], _app.Calls.Select(c => c.Path));
        await NothingCameOfItAsync(before);
    }

    [Fact]
    public async Task ARollBackThatCannotRemoveTheMembership_KeepsTheAccount_AndTheSamePostSucceeds()
    {
        var directory = await DirectoryAsync();
        _members.FailNextUpsert = Failure.AfterStoring;
        _members.FailNextDelete = true;

        await DetailAsync(await LetInAsync(directory, "create", null), HttpStatusCode.ServiceUnavailable, null);

        var row = Assert.Single(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.NotNull(await _factory.UserStore.GetAsync(row.UserId));
        // Nobody the apps do not know of is in.
        Assert.NotEqual(MembershipStatus.Active, row.Status);
        _app.Calls.Clear();

        Assert.True((await LetInAsync(directory, "create", null)).IsSuccessStatusCode);

        var member = Assert.Single(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.Equal((row.UserId, MembershipStatus.Active), (member.UserId, member.Status));
        Assert.Equal(["/try", "/confirm"], _app.Calls.Select(c => c.Path));
    }

    [Theory]
    [InlineData("posted")]
    [InlineData("create")]
    public async Task APostWhoseAdmissionCouldNotBePutBack_AsksTheAppAgain_WhenSentAgain(string way)
    {
        var directory = await DirectoryAsync();
        var person = await BeforeAsync(way);
        // Stored and then thrown, and the put-back thrown before it stores.
        _members.FailNextUpsert = Failure.AfterStoring;
        _members.ThenFailUpsert = Failure.BeforeStoring;
        _members.FailNextDelete = way == "create";
        await DetailAsync(await LetInAsync(directory, way, person?.Id), HttpStatusCode.ServiceUnavailable, null);
        var row = Assert.Single(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.Equal(MembershipStatus.Active, row.Status);
        Assert.NotNull(row.Scim);
        _app.Calls.Clear();

        var again = await LetInAsync(directory, way, person?.Id);

        Assert.True(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());
        Assert.Equal(["/try", "/confirm"], _app.Calls.Select(c => c.Path));
        Assert.DoesNotContain("scim_pending", _app.Calls[0].Body);
        // Nothing of the unfinished write is left. That the account was adopted is kept.
        Assert.All((await _factory.UserStore.GetAsync(row.UserId))!.CustomAttributes.Keys,
            key => Assert.Equal(FederatedAdoptionReset.Attribute, key));
        if (way == "create")
            Assert.Single(_factory.AuthHook.UserCreations);
    }

    [Fact]
    public async Task AFailedAdmission_DoesNotBringBackARowRemovedWhileItWasWriting()
    {
        var directory = await DirectoryAsync();
        var person = (await BeforeAsync("suspended"))!;
        _members.BeforeUpsert = _ =>
        {
            _members.BeforeUpsert = null;
            _factory.OrganizationMembershipStore.DeleteAsync(Acme, person.Id).GetAwaiter().GetResult();
        };
        _members.FailNextUpsert = Failure.BeforeStoring;

        await DetailAsync(await LetInAsync(directory, "suspended", person.Id), HttpStatusCode.ServiceUnavailable, null);

        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync(Acme, person.Id));
    }

    [Theory]
    [InlineData("create")]
    [InlineData("join")]
    public async Task AFailedAdmission_LeavesAMembershipAnotherRequestMadeWhileItWasWriting(string way)
    {
        var directory = await DirectoryAsync();
        var person = await BeforeAsync(way);
        OrganizationMembership? theirs = null;
        _members.BeforeUpsert = _ =>
        {
            _members.BeforeUpsert = null;
            var userId = person?.Id ?? _factory.UserStore.FindByEmailAsync("ada@acme.test").GetAwaiter().GetResult()!.Id;
            theirs = new OrganizationMembership
            {
                OrganizationId = Acme, UserId = userId, Status = MembershipStatus.Active, Roles = ["Editor"],
                Scim = new OrganizationMembershipScim { UserName = "ada@acme.test", ExternalId = "ext-1" },
            };
            _factory.OrganizationMembershipStore.UpsertAsync(theirs).GetAwaiter().GetResult();
        };
        _members.FailNextUpsert = Failure.BeforeStoring;

        await DetailAsync(await LetInAsync(directory, way, person?.Id), HttpStatusCode.ServiceUnavailable, null);

        var row = Assert.Single(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.True(row.IsSameRowAs(theirs!));
        Assert.NotNull(await _factory.UserStore.GetAsync(row.UserId));
    }

    [Fact]
    public async Task ACreate_WhoseAccountASecondRequestRemovedWhileTheAppsWereAsked_IsNotAnswered201()
    {
        var directory = await DirectoryAsync();
        var asked = false;
        HttpStatusCode? second = null;
        _app.Answer = async path =>
        {
            if (path != "/try" || asked)
                return null;
            asked = true;
            // The apps have been at it for so long that nobody is thought to be still asking about the account.
            var account = (await _factory.UserStore.FindByEmailAsync("ada@acme.test"))!;
            account.CreatedAt = DateTimeOffset.UtcNow.AddHours(-1);
            await _factory.UserStore.UpdateAsync(account);
            _app.Answer = called => Task.FromResult(
                called == "/try" ? FakeApp.Json($$"""{"approved":false,"reason":"{{NoPlaces}}"}""") : null);
            second = (await LetInAsync(directory, "create", null)).StatusCode;
            return null;
        };

        var first = await LetInAsync(directory, "create", null);

        Assert.Equal(HttpStatusCode.BadRequest, second);
        await DetailAsync(first, HttpStatusCode.ServiceUnavailable, null);
        Assert.Empty(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.Null(await _factory.UserStore.FindByEmailAsync("ada@acme.test"));
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("put")]
    public async Task SomebodySuspendedAfterAFailedJoin_IsNotLetInByAPostThatDoesNotAsk(string verb)
    {
        var directory = await DirectoryAsync();
        var person = (await BeforeAsync("join"))!;
        _members.FailNextUpsert = Failure.AfterStoring;
        _members.FailNextDelete = true;
        await DetailAsync(await LetInAsync(directory, "join", person.Id), HttpStatusCode.ServiceUnavailable, null);

        var off = verb == "patch"
            ? await PatchAsync(directory, person.Id, ("active", "False"))
            : await directory.PutAsJsonAsync($"{Users}/{person.Id}", new { active = false });
        Assert.True(off.IsSuccessStatusCode, await off.Content.ReadAsStringAsync());
        _app.Calls.Clear();

        await directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", externalId = "ext-1" });

        Assert.Equal(MembershipStatus.Suspended, (await _factory.OrganizationMembershipStore.GetAsync(Acme, person.Id))!.Status);
        Assert.Empty(_app.Calls);
    }

    [Theory]
    [InlineData("patch", false)]
    [InlineData("put", false)]
    [InlineData("patch", true)]
    [InlineData("put", true)]
    public async Task SomebodyLeftByAFailedCreate_AndTurnedOnByAnUpdate_IsAnnouncedAsCreated(string verb, bool stillLinked)
    {
        var directory = await DirectoryAsync();
        _members.FailNextUpsert = Failure.AfterStoring;
        _members.FailNextDelete = true;
        // The store stays down for the suspending write too, so the row is left active and linked.
        if (stillLinked)
            _members.ThenFailUpsert = Failure.BeforeStoring;
        await DetailAsync(await LetInAsync(directory, "create", null), HttpStatusCode.ServiceUnavailable, null);
        var found = await directory.GetFromJsonAsync<JsonElement>(
            $"{Users}?filter={Uri.EscapeDataString("userName eq \"ada@acme.test\"")}");
        var id = found.GetProperty("Resources")[0].GetProperty("id").GetString()!;

        var on = verb == "patch"
            ? await PatchAsync(directory, id, ("active", "True"))
            : await directory.PutAsJsonAsync($"{Users}/{id}", new { userName = "ada@acme.test", active = true });

        Assert.True(on.IsSuccessStatusCode, await on.Content.ReadAsStringAsync());
        Assert.True((await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Scim!.CreatedAccount);
        Assert.Empty((await _factory.UserStore.GetAsync(id))!.CustomAttributes);
        Assert.Single(_factory.AuthHook.UserCreations);
        Assert.Single(_factory.AuditLog.Entries, e => e.Action == "scim.user_created");
    }

    /// <summary>Turning them on takes them in, so it asks what the POST asks.</summary>
    [Theory]
    [InlineData("patch", false)]
    [InlineData("put", false)]
    [InlineData("patch", true)]
    [InlineData("put", true)]
    public async Task SomebodyLeftByAFailedCreate_IsNotTurnedOnByAnUpdate_WhileTheDomainHasLapsed(string verb, bool stillLinked)
    {
        var directory = await DirectoryAsync();
        _members.FailNextUpsert = Failure.AfterStoring;
        _members.FailNextDelete = true;
        if (stillLinked)
            _members.ThenFailUpsert = Failure.BeforeStoring;
        await DetailAsync(await LetInAsync(directory, "create", null), HttpStatusCode.ServiceUnavailable, null);
        var id = (await _factory.UserStore.FindByEmailAsync("ada@acme.test"))!.Id;
        var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
        organization.Domains[0].LapsedAt = DateTimeOffset.UtcNow;
        await _factory.OrganizationStore.UpsertAsync(organization);
        // Written past the server, which otherwise keeps the domains it last read for a while.
        using (var scope = _factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<SignInRuleService>().Invalidate();
        var before = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        var asked = _app.Calls.Count;

        // Nor under a new name outside that domain: what is taken up is still the create made under it.
        foreach (var userName in new[] { "ada@acme.test", "ada@elsewhere.test" })
        {
            var refused = verb == "patch"
                ? await PatchAsync(directory, id, ("active", "True"), ("userName", userName))
                : await directory.PutAsJsonAsync($"{Users}/{id}", new { userName, active = true });
            Assert.Contains("has lapsed", await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue"));
        }

        Assert.Equal(asked, _app.Calls.Count);
        var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        Assert.Equal((before.Status, before.NeverAdmitted), (row.Status, row.NeverAdmitted));
        Assert.Empty(_factory.AuthHook.UserCreations);
        Assert.NotEmpty((await _factory.UserStore.GetAsync(id))!.CustomAttributes);
    }

    [Fact]
    public async Task AReactivationThatCouldNotBePutBack_AsksTheAppAgain_WhenSentAgain()
    {
        var directory = await DirectoryAsync();
        var person = (await BeforeAsync("suspended"))!;
        // Suspended with an open account, so that only the membership says they are not in.
        var account = (await _factory.UserStore.GetAsync(person.Id))!;
        account.IsActive = true;
        await _factory.UserStore.UpdateAsync(account);
        // Stored and then thrown, and the put-back thrown before it stores.
        _members.FailNextUpsert = Failure.AfterStoring;
        _members.ThenFailUpsert = Failure.BeforeStoring;
        await DetailAsync(await PatchAsync(directory, person.Id, ("active", "True")), HttpStatusCode.ServiceUnavailable, null);
        Assert.Equal(MembershipStatus.Active, (await _factory.OrganizationMembershipStore.GetAsync(Acme, person.Id))!.Status);
        _app.Calls.Clear();

        var again = await PatchAsync(directory, person.Id, ("active", "True"));

        Assert.True(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());
        Assert.Equal(["/try", "/confirm"], _app.Calls.Select(c => c.Path));
        Assert.DoesNotContain("scim_pending", _app.Calls[0].Body);
        Assert.Empty((await _factory.UserStore.GetAsync(person.Id))!.CustomAttributes);

        // The admission is finished, so it is not asked about a third time.
        _app.Calls.Clear();
        Assert.True((await PatchAsync(directory, person.Id, ("active", "True"))).IsSuccessStatusCode);
        Assert.Empty(_app.Calls);
    }

    [Fact]
    public async Task AMembershipWhoseAccountIsGone_TakesNoNameFromAnybody()
    {
        var directory = await DirectoryAsync();
        await _factory.OrganizationMembershipStore.UpsertAsync(new OrganizationMembership
        {
            OrganizationId = Acme, UserId = "gone", Status = MembershipStatus.Active,
            Scim = new OrganizationMembershipScim { UserName = "ada@acme.test", ExternalId = "ext-ada" },
        });

        var response = await directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", externalId = "ext-ada", active = true });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // ----- meanwhile -----

    [Theory]
    [InlineData("try")]
    [InlineData("confirm")]
    [InlineData("commit")]
    public async Task SomebodyLetInByASecondRequest_Stays_WhenTheFirstIsRefusedOrFails(string firstFailsAt)
    {
        var directory = await DirectoryAsync();
        HttpStatusCode? second = null;
        _app.Answer = async path =>
        {
            // The first request's confirm is the one that comes once the second request has been answered.
            if (path == "/confirm" && firstFailsAt == "confirm" && second is { } done && done != 0)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (path != "/try" || second is not null)
                return null;
            second = 0;
            // The directory gave up waiting and asks again; that request finds the account and is let in.
            second = (await directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", active = true })).StatusCode;
            if (firstFailsAt == "try")
                return FakeApp.Json("""{"approved":false,"reason":"No places left on this plan"}""");
            // The first request then writes its external id on the membership the second one made, and fails.
            if (firstFailsAt == "commit")
                _members.FailNextUpsert = Failure.BeforeStoring;
            return null;
        };

        var first = await LetInAsync(directory, "create", null);

        if (firstFailsAt == "try")
            Assert.Equal(NoPlaces, await DetailAsync(first, HttpStatusCode.BadRequest, "invalidValue"));
        else
            await DetailAsync(first, HttpStatusCode.ServiceUnavailable, null);

        Assert.Equal(HttpStatusCode.Created, second);
        var member = Assert.Single(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.Equal(MembershipStatus.Active, member.Status);
        Assert.NotNull(await _factory.UserStore.GetAsync(member.UserId));
        // The app still has them, and is still on record as having them.
        Assert.DoesNotContain(_app.Calls, c => c.Path == "DELETE");
        Assert.Equal("places", Assert.Single(await _factory.UserProvisionStore.GetByUserAsync(member.UserId)).AppId);
    }

    [Fact]
    public async Task TheSameJoinSentTwice_WhileTheAppIsAsked_LetsThePersonInOnce_AndTakesNothingBack()
    {
        var directory = await DirectoryAsync();
        var person = (await BeforeAsync("join"))!;
        HttpStatusCode? second = null;
        _app.Answer = async path =>
        {
            if (path == "/try" && second is null)
            {
                second = 0;
                second = (await LetInAsync(directory, "join", person.Id)).StatusCode;
            }
            return null;
        };

        var first = (await LetInAsync(directory, "join", person.Id)).StatusCode;

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (first, second));
        Assert.Equal(person.Id, Assert.Single(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme)).UserId);
        Assert.DoesNotContain(_app.Calls, c => c.Path is "DELETE" or "/cancel");
        await _events.ExpectTypesAsync(Acme, "organization.member.joined");
    }

    [Fact]
    public async Task TheSameCreateSentTwice_WhileTheAppIsAsked_AnnouncesThePersonOnce()
    {
        var directory = await DirectoryAsync();
        HttpStatusCode? second = null;
        _app.Answer = async path =>
        {
            if (path == "/try" && second is null)
            {
                second = 0;
                second = (await LetInAsync(directory, "create", null)).StatusCode;
            }
            return null;
        };

        var first = (await LetInAsync(directory, "create", null)).StatusCode;

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (first, second));
        Assert.Single(_factory.AuthHook.UserCreations);
        Assert.Single(_factory.AuditLog.Entries, e => e.Action == "scim.user_created");
        Assert.Empty(Assert.Single((await _factory.UserStore.ListAsync(null, 0, 100)).Users).CustomAttributes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SomebodyTurnedOffMeanwhile_IsNotLetInUnasked(bool account)
    {
        var directory = await DirectoryAsync();
        var id = (await (await LetInAsync(directory, "create", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        _app.Calls.Clear();
        // They are in when the request is judged, which therefore asks nobody, and turned off before it writes.
        _members.BeforeList = async () =>
        {
            _members.BeforeList = null;
            if (!account)
            {
                _factory.OrganizationMembershipStore.With(Acme, id, MembershipStatus.Suspended);
                return;
            }
            var closed = (await _factory.UserStore.GetAsync(id))!;
            closed.IsActive = false;
            await _factory.UserStore.UpdateAsync(closed);
        };

        var answer = await PatchAsync(directory, id, ("active", "True"), ("externalId", "ext-2"));

        await DetailAsync(answer, HttpStatusCode.ServiceUnavailable, null);
        Assert.Empty(_app.Calls);
        Assert.Equal(
            (account ? MembershipStatus.Active : MembershipStatus.Suspended, !account),
            ((await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status, (await _factory.UserStore.GetAsync(id))!.IsActive));

        // Sent again, it is judged on what is there by now, and asks.
        Assert.True((await PatchAsync(directory, id, ("active", "True"), ("externalId", "ext-2"))).IsSuccessStatusCode);
        Assert.Equal(["/try", "/confirm"], _app.Calls.Select(c => c.Path));
    }

    // ----- the caller -----

    [Fact]
    public async Task ADirectoryThatHangsUp_OnceTheAppHasConfirmed_FindsThePersonThere_AndOnRecord()
    {
        var directory = await DirectoryAsync();
        using var hangUp = new CancellationTokenSource();
        _members.BeforeUpsert = ct =>
        {
            hangUp.Cancel();
            Assert.False(ct.CanBeCanceled);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LetInAsync(directory, "create", null, hangUp.Token));

        await _events.WaitForCountAsync(Acme, 1);
        for (var i = 0; i < 100 && !_factory.AuditLog.Has("scim.user_created"); i++)
            await Task.Delay(50);
        Assert.True(_factory.AuditLog.Has("scim.user_created"));
        Assert.Single(_factory.AuthHook.UserCreations);
        var member = Assert.Single(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.NotNull(await _factory.UserStore.GetAsync(member.UserId));
        Assert.Equal(["/try", "/confirm"], _app.Calls.Select(c => c.Path));
    }

    // ----- doubles -----

    // ----- somebody never admitted, at a domain whose claim has lapsed -----

    // An account the directory did not make, holding nothing but an invitation, may be the domain's new holder's.
    [Theory]
    [InlineData("invited", "patch", true, false)]
    [InlineData("invited", "put", true, false)]
    [InlineData("invited", "delete", true, false)]
    [InlineData("invited", "patch", false, true)]
    [InlineData("accepted", "patch", true, true)]
    [InlineData("accepted", "delete", true, true)]
    [InlineData("made", "patch", true, true)]
    [InlineData("made", "delete", true, true)]
    public async Task AtALapsedDomain_ADirectoryClosesNoAccountItOnlyInvited(
        string kind, string by, bool lapsed, bool closes)
    {
        var directory = await DirectoryAsync();
        const string email = "ada@acme.test";
        string id;
        if (kind == "made")
        {
            var made = await directory.PostAsJsonAsync(Users, new { userName = email, active = true });
            Assert.Equal(HttpStatusCode.Created, made.StatusCode);
            id = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }
        else
        {
            id = await InvitedAtAsync(email);
            if (kind == "accepted")
                await ActivateAsAdministratorAsync(id);
        }

        await LapseAsync(lapsed);

        var path = $"{Users}/{id}";
        var response = by switch
        {
            "patch" => await PatchAsync(directory, id, ("active", false)),
            "put" => await directory.PutAsJsonAsync(path, new { userName = email, active = false }),
            _ => await directory.DeleteAsync(path),
        };

        await SucceedsAsync(response);
        Assert.Equal(!closes, (await _factory.UserStore.GetAsync(id))!.IsActive);
    }

    private async Task LapseAsync(bool lapsed = true)
    {
        var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
        organization.Domains[0].LapsedAt = lapsed ? DateTimeOffset.UtcNow : null;
        await _factory.OrganizationStore.UpsertAsync(organization);
        // Written past the server, which otherwise keeps the domains it last read for a while.
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<SignInRuleService>().Invalidate();
    }

    /// <summary>Somebody invited who has not accepted, or left suspended by a join that let nobody in. Neither has
    /// the mark of an unfinished create.</summary>
    private async Task<string> NeverAdmittedAsync(string kind)
    {
        var id = (await BeforeAsync("invited"))!.Id;
        if (kind == "neverAdmitted")
        {
            var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
            (row.Status, row.NeverAdmitted) = (MembershipStatus.Suspended, true);
            await _factory.OrganizationMembershipStore.UpsertAsync(row);
        }

        return id;
    }

    private static Task<HttpResponseMessage> TurnOnAsync(HttpClient directory, string verb, string id) => verb == "patch"
        ? PatchAsync(directory, id, ("active", "True"))
        : directory.PutAsJsonAsync($"{Users}/{id}", new { userName = "ada@acme.test", active = true });

    [Theory]
    [InlineData("invited", "patch")]
    [InlineData("invited", "put")]
    [InlineData("neverAdmitted", "patch")]
    [InlineData("neverAdmitted", "put")]
    public async Task AtALapsedDomain_AnUpdateTurnsOnNobodyNeverAdmitted(string kind, string verb)
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync(kind);
        await LapseAsync();
        var before = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status;

        var refused = await TurnOnAsync(directory, verb, id);

        Assert.Contains("has lapsed", await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue"));
        Assert.Equal(before, (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);
        Assert.Empty(_app.Calls);
    }

    [Theory]
    [InlineData("invited", "off")]
    [InlineData("neverAdmitted", "off")]
    [InlineData("invited", "named")]
    [InlineData("neverAdmitted", "named")]
    public async Task AtALapsedDomain_AnEarlierUpdateDoesNotMakeThemSomebodyAdmitted(string kind, string first)
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync(kind);
        await LapseAsync();
        var earlier = first == "off"
            ? await PatchAsync(directory, id, ("active", "False"))
            : await PatchAsync(directory, id, ("externalId", "ext-9"));
        Assert.True(earlier.IsSuccessStatusCode, await earlier.Content.ReadAsStringAsync());

        var refused = await TurnOnAsync(directory, "patch", id);

        Assert.Contains("has lapsed", await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue"));
        Assert.NotEqual(MembershipStatus.Active, (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);
        Assert.Empty(_app.Calls);

        // Once the record is found again the directory turns them on as it would anybody.
        await LapseAsync(lapsed: false);
        var on = await TurnOnAsync(directory, "patch", id);

        Assert.True(on.IsSuccessStatusCode, await on.Content.ReadAsStringAsync());
        var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        Assert.Equal((MembershipStatus.Active, false), (row.Status, row.NeverAdmitted));
        Assert.Equal(["/try", "/confirm"], _app.Calls.Select(c => c.Path));
    }

    // Linking says what the directory calls somebody. It does not let in one it turned off before they ever were.
    [Theory]
    [InlineData("invited", "patch")]
    [InlineData("invited", "put")]
    [InlineData("neverAdmitted", "patch")]
    [InlineData("neverAdmitted", "put")]
    public async Task ALinkMadeAfterTheyWereTurnedOff_DoesNotMakeThemSomebodyAdmitted(string kind, string verb)
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync(kind);
        await LapseAsync();
        var off = await PatchAsync(directory, id, ("active", "False"));
        Assert.True(off.IsSuccessStatusCode, await off.Content.ReadAsStringAsync());
        await LapseAsync(lapsed: false);

        var linked = verb == "patch"
            ? await PatchAsync(directory, id, ("externalId", "ext-9"))
            : await directory.PutAsJsonAsync($"{Users}/{id}", new { userName = "ada@acme.test", externalId = "ext-9" });
        Assert.True(linked.IsSuccessStatusCode, await linked.Content.ReadAsStringAsync());
        var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        Assert.Equal((MembershipStatus.Suspended, true, "ext-9"), (row.Status, row.NeverAdmitted, row.Scim!.ExternalId));
        await LapseAsync();

        var refused = await TurnOnAsync(directory, "patch", id);

        Assert.Contains("has lapsed", await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue"));
        Assert.Empty(_app.Calls);

        await LapseAsync(lapsed: false);
        var on = await TurnOnAsync(directory, "patch", id);

        Assert.True(on.IsSuccessStatusCode, await on.Content.ReadAsStringAsync());
        row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        Assert.Equal((MembershipStatus.Active, false), (row.Status, row.NeverAdmitted));
        Assert.Equal(["/try", "/confirm"], _app.Calls.Select(c => c.Path));
    }

    // The healthy write may itself say they are off, as a directory's PUT does: it admits them no more for that.
    [Theory]
    [InlineData("invited", "patch")]
    [InlineData("invited", "put")]
    [InlineData("invited", "post")]
    [InlineData("invited", "offAgain")]
    [InlineData("neverAdmitted", "patch")]
    [InlineData("neverAdmitted", "put")]
    [InlineData("neverAdmitted", "post")]
    [InlineData("neverAdmitted", "offAgain")]
    public async Task AHealthyWriteThatSaysTheyAreOff_DoesNotMakeThemSomebodyAdmitted(string kind, string write)
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync(kind);
        await LapseAsync();
        var off = await PatchAsync(directory, id, ("active", "False"));
        Assert.True(off.IsSuccessStatusCode, await off.Content.ReadAsStringAsync());
        await LapseAsync(lapsed: false);

        var again = write switch
        {
            "patch" => await PatchAsync(directory, id, ("externalId", "ext-9"), ("active", "False")),
            "put" => await directory.PutAsJsonAsync($"{Users}/{id}",
                new { userName = "ada@acme.test", externalId = "ext-9", active = false }),
            "post" => await directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", active = false }),
            _ => await PatchAsync(directory, id, ("active", "False")),
        };
        Assert.True(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());
        var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        Assert.Equal((MembershipStatus.Suspended, true), (row.Status, row.NeverAdmitted));
        await LapseAsync();

        var refused = await TurnOnAsync(directory, "patch", id);

        Assert.Contains("has lapsed", await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue"));
        Assert.Empty(_app.Calls);

        await LapseAsync(lapsed: false);
        var on = await TurnOnAsync(directory, "patch", id);

        Assert.True(on.IsSuccessStatusCode, await on.Content.ReadAsStringAsync());
        row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        Assert.Equal((MembershipStatus.Active, false), (row.Status, row.NeverAdmitted));
        Assert.Equal(["/try", "/confirm"], _app.Calls.Select(c => c.Path));
    }

    // A write with no status, by a directory that never turned them off: making the link is what ends their being one
    // never admitted. A write that makes none does not, and neither does one on a link already there.
    [Fact]
    public async Task ALinkMadeForSomebodyNeverAdmittedAndNotTurnedOff_EndsThat()
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync("neverAdmitted");

        var linked = await PatchAsync(directory, id, ("externalId", "ext-9"));

        Assert.True(linked.IsSuccessStatusCode, await linked.Content.ReadAsStringAsync());
        var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        Assert.Equal((MembershipStatus.Suspended, false, "ext-9"), (row.Status, row.NeverAdmitted, row.Scim!.ExternalId));
    }

    [Fact]
    public async Task AWriteThatMakesNoLink_LeavesSomebodyNeverAdmitted()
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync("neverAdmitted");

        var renamed = await PatchAsync(directory, id, ("name.givenName", "Augusta"));

        Assert.True(renamed.IsSuccessStatusCode, await renamed.Content.ReadAsStringAsync());
        var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        Assert.Equal((MembershipStatus.Suspended, true), (row.Status, row.NeverAdmitted));
    }

    [Fact]
    public async Task AWriteOnALinkAlreadyThere_LeavesSomebodyNeverAdmitted()
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync("neverAdmitted");
        // Linked while the domain had lapsed, which admits nobody and turns nobody off.
        await LapseAsync();
        var linked = await PatchAsync(directory, id, ("externalId", "ext-9"));
        Assert.True(linked.IsSuccessStatusCode, await linked.Content.ReadAsStringAsync());
        await LapseAsync(lapsed: false);
        var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        Assert.Equal((true, false), (row.NeverAdmitted, row.Scim!.Unlinked || row.Scim.TurnedOff));

        var again = await PatchAsync(directory, id, ("externalId", "ext-10"));

        Assert.True(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());
        row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        Assert.Equal((MembershipStatus.Suspended, true, "ext-10"), (row.Status, row.NeverAdmitted, row.Scim!.ExternalId));
    }

    /// <summary>Kept as somebody never admitted, the directory and an administrator still have them.</summary>
    [Theory]
    [InlineData("invited", "directory")]
    [InlineData("neverAdmitted", "directory")]
    [InlineData("invited", "administrator")]
    [InlineData("neverAdmitted", "administrator")]
    public async Task SomebodyTurnedOffWhileLapsed_IsStillShownChangedAndRemoved(string kind, string by)
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync(kind);
        await LapseAsync();
        var off = await PatchAsync(directory, id, ("active", "False"));
        Assert.True(off.IsSuccessStatusCode, await off.Content.ReadAsStringAsync());

        if (by == "directory")
        {
            var one = await directory.GetFromJsonAsync<JsonElement>($"{Users}/{id}");
            Assert.False(one.GetProperty("active").GetBoolean());
            var listed = await directory.GetFromJsonAsync<JsonElement>(Users);
            Assert.Equal(id, Assert.Single(listed.GetProperty("Resources").EnumerateArray()).GetProperty("id").GetString());
            var renamed = await PatchAsync(directory, id, ("name.givenName", "Adaeze"));
            Assert.True(renamed.IsSuccessStatusCode, await renamed.Content.ReadAsStringAsync());
            var removed = await directory.DeleteAsync($"{Users}/{id}");
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
            return;
        }

        using var scope = _factory.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OrganizationOperations>();
        var members = (await operations.ListMembersPageAsync(Acme, null, null, default)).Value!.Items;
        Assert.Equal((id, MembershipStatus.Suspended), (members.Single().UserId, members.Single().Status));
        var on = await operations.UpdateMemberAsync(Acme, id, MembershipStatus.Active, null, "admin", default);
        Assert.True(on.Succeeded, on.Error);
        Assert.False((await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.NeverAdmitted);
        var gone = await operations.RemoveMemberAsync(Acme, id, "admin", default);
        Assert.True(gone.Succeeded, gone.Error);
    }

    // An add that failed part way leaves the account marked as not let in yet. An administrator who makes the person
    // an active member has finished it, so no mark may go on saying otherwise once the domain lapses.
    [Theory]
    [InlineData("create", "set")]
    [InlineData("join", "set")]
    [InlineData("invited", "set")]
    [InlineData("create", "add")]
    public async Task SomebodyAnAdministratorMadeActiveAfterAFailedAdd_IsTurnedOnAsAnyMember(string way, string by)
    {
        var directory = await DirectoryAsync();
        await BeforeAsync(way);
        // Stored and then thrown, and nothing can be put back: the row says they are in.
        _members.FailNextUpsert = Failure.AfterStoring;
        _members.ThenFailUpsert = Failure.BeforeStoring;
        _members.FailNextDelete = true;
        var id = way == "create" ? null : (await _factory.UserStore.FindByEmailAsync("ada@acme.test"))!.Id;
        await DetailAsync(await LetInAsync(directory, way, id), HttpStatusCode.ServiceUnavailable, null);
        (_members.FailNextUpsert, _members.ThenFailUpsert, _members.FailNextDelete) = (Failure.None, Failure.None, false);
        id = (await _factory.UserStore.FindByEmailAsync("ada@acme.test"))!.Id;
        Assert.Contains((await _factory.UserStore.GetAsync(id))!.CustomAttributes.Keys, k => k.Contains("scim_pending_admission"));

        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OrganizationOperations>();
            if (by == "add")
            {
                var gone = await operations.RemoveMemberAsync(Acme, id, "admin", default);
                Assert.True(gone.Succeeded, gone.Error);
                var added = await operations.AddMemberAsync(Acme, id, null, MembershipStatus.Active, null, "admin", default);
                Assert.True(added.Succeeded, added.Error);
            }
            else
            {
                var on = await operations.UpdateMemberAsync(Acme, id, MembershipStatus.Active, null, "admin", default);
                Assert.True(on.Succeeded, on.Error);
            }
        }

        await LapseAsync();
        var off = await PatchAsync(directory, id, ("active", "False"));
        Assert.True(off.IsSuccessStatusCode, await off.Content.ReadAsStringAsync());

        var again = await TurnOnAsync(directory, "patch", id);

        Assert.True(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());
        Assert.Equal(MembershipStatus.Active, (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);
    }

    // The administrator's own request asks no app and announces nobody, so the directory's next write still has to.
    [Theory]
    [InlineData("create", false)]
    [InlineData("create", true)]
    [InlineData("join", false)]
    [InlineData("join", true)]
    public async Task AFailedAddAnAdministratorFinished_IsStillTakenUpByTheDirectorysNextWrite(string way, bool lapsed)
    {
        var directory = await DirectoryAsync();
        var id = await FailPartWayAsync(directory, way);
        await ActivateAsAdministratorAsync(id);
        if (lapsed)
            await LapseAsync();
        _app.Calls.Clear();

        var again = await TurnOnAsync(directory, "patch", id);

        Assert.True(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());
        Assert.Equal(["/try", "/confirm"], _app.Calls.Select(c => c.Path));
        Assert.Equal(way == "create" ? 1 : 0, _factory.AuthHook.UserCreations.Count);
        Assert.DoesNotContain((await _factory.UserStore.GetAsync(id))!.CustomAttributes.Keys, k => k.Contains("scim_pending"));
    }

    // What an administrator said of one membership says nothing of the next.
    [Fact]
    public async Task AnAddThatFailsAgain_AfterTheAdministratorsMemberWasRemoved_HasLetNobodyIn()
    {
        var directory = await DirectoryAsync();
        var id = await FailPartWayAsync(directory, "join");
        await ActivateAsAdministratorAsync(id);
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OrganizationOperations>();
            var gone = await operations.RemoveMemberAsync(Acme, id, "admin", default);
            Assert.True(gone.Succeeded, gone.Error);
        }
        await FailPartWayAsync(directory, "join", seed: false);
        await LapseAsync();
        var off = await PatchAsync(directory, id, ("active", "False"));
        Assert.True(off.IsSuccessStatusCode, await off.Content.ReadAsStringAsync());

        var refused = await TurnOnAsync(directory, "patch", id);

        Assert.Contains("has lapsed", await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue"));
    }

    // Stored and then thrown, and nothing can be put back: the row says they are in and the mark that they are not.
    private async Task<string> FailPartWayAsync(HttpClient directory, string way, bool seed = true)
    {
        if (seed)
            await BeforeAsync(way);
        var id = (await _factory.UserStore.FindByEmailAsync("ada@acme.test"))?.Id;
        _members.FailNextUpsert = Failure.AfterStoring;
        _members.ThenFailUpsert = Failure.BeforeStoring;
        _members.FailNextDelete = true;
        await DetailAsync(await LetInAsync(directory, way, id), HttpStatusCode.ServiceUnavailable, null);
        (_members.FailNextUpsert, _members.ThenFailUpsert, _members.FailNextDelete) = (Failure.None, Failure.None, false);
        id = (await _factory.UserStore.FindByEmailAsync("ada@acme.test"))!.Id;
        Assert.Contains((await _factory.UserStore.GetAsync(id))!.CustomAttributes.Keys, k => k.Contains("scim_pending_admission"));
        return id;
    }

    private async Task ActivateAsAdministratorAsync(string id)
    {
        using var scope = _factory.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OrganizationOperations>();
        var on = await operations.UpdateMemberAsync(Acme, id, MembershipStatus.Active, null, "admin", default);
        Assert.True(on.Succeeded, on.Error);
    }

    // A name refused earlier and kept on the row is still one the person would be let in under.
    [Fact]
    public async Task ARefusedNameTheRowKeeps_IsAskedAboutBeforeTheyAreTurnedOn()
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync("neverAdmitted");
        var row = (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;
        row.Scim = new OrganizationMembershipScim { UserName = "ada@acme.test", RefusedUserName = "ada@elsewhere.test" };
        await _factory.OrganizationMembershipStore.UpsertAsync(row);

        var refused = await TurnOnAsync(directory, "patch", id);

        Assert.Contains("elsewhere.test", await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue"));
        Assert.Equal(MembershipStatus.Suspended, (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);
        Assert.Empty(_app.Calls);
    }

    // Turned off while every check passed, somebody invited is a member like any other.
    [Theory]
    [InlineData("patch")]
    [InlineData("put")]
    public async Task SomebodyTurnedOffWhileTheChecksPassed_IsTurnedOnOnceTheDomainHasLapsed(string verb)
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync("invited");
        var off = await PatchAsync(directory, id, ("active", "False"));
        Assert.True(off.IsSuccessStatusCode, await off.Content.ReadAsStringAsync());
        await LapseAsync();

        var on = await TurnOnAsync(directory, verb, id);

        Assert.True(on.IsSuccessStatusCode, await on.Content.ReadAsStringAsync());
        Assert.Equal(MembershipStatus.Active, (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!.Status);
    }

    // ----- turning on somebody who is no member asks what the POST asks -----

    private static Task<HttpResponseMessage> SendAsync(
        HttpClient directory, string verb, string id, string userName, bool? active)
    {
        if (verb == "put")
        {
            return directory.PutAsJsonAsync($"{Users}/{id}", active is { } on
                ? new { userName, active = on }
                : (object)new { userName });
        }

        var edits = new List<(string, object)> { ("userName", userName) };
        if (active is { } value)
            edits.Add(("active", value ? "True" : "False"));
        return PatchAsync(directory, id, [.. edits]);
    }

    private static async Task SucceedsAsync(HttpResponseMessage response) =>
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

    private async Task<OrganizationMembership> RowOfAsync(string id) =>
        (await _factory.OrganizationMembershipStore.GetAsync(Acme, id))!;

    /// <summary>Somebody invited who has not accepted, at <paramref name="email"/>.</summary>
    private async Task<string> InvitedAtAsync(string email)
    {
        var account = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            OrganizationId = "org_other",
            SecurityStamp = "stamp",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _factory.UserStore.CreateAsync(account);
        _factory.OrganizationMembershipStore.With(Acme, account.Id, MembershipStatus.Invited, "Editor");
        return account.Id;
    }

    // With the address the account has sent beside the new name, the name is taken and the account stays where it is.
    [Theory]
    [InlineData("invited", "patch", "ada@unheld.test", true)]
    [InlineData("invited", "put", "ada@unheld.test", true)]
    [InlineData("neverAdmitted", "patch", "ada@unheld.test", true)]
    [InlineData("neverAdmitted", "put", "ada@unheld.test", true)]
    [InlineData("invited", "patch", "opaque-ada", true)]
    [InlineData("invited", "put", "opaque-ada", true)]
    [InlineData("invited", "patch", "ada@unheld.test", false)]
    [InlineData("invited", "put", "ada@unheld.test", false)]
    public async Task AtALapsedDomain_ARenameOutOfTheOrganizationsDomains_DoesNotLetThemBeTurnedOn(
        string kind, string verb, string name, bool sendsAddress)
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync(kind);
        await LapseAsync();
        var emails = new[] { new { value = "ada@acme.test", primary = true } };
        var renamed = verb == "put"
            ? await directory.PutAsJsonAsync($"{Users}/{id}", sendsAddress
                ? new { userName = name, emails }
                : (object)new { userName = name })
            : await PatchAsync(directory, id, sendsAddress
                ? [("userName", name), ("emails", emails)]
                : [("userName", name)]);
        await SucceedsAsync(renamed);

        var refused = verb == "put"
            ? await SendAsync(directory, verb, id, name, true)
            : await PatchAsync(directory, id, ("active", "True"));

        await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue");
        Assert.NotEqual(MembershipStatus.Active, (await RowOfAsync(id)).Status);
        Assert.Empty(_app.Calls);
    }

    [Theory]
    [InlineData("patch", "ada@eng.acme.test", "ada@eng.acme.test")]
    [InlineData("put", "ada@eng.acme.test", "ada@eng.acme.test")]
    [InlineData("patch", "ada@acme.test", "ada@unheld.test")]
    [InlineData("put", "ada@acme.test", "ada@unheld.test")]
    [InlineData("patch", "ada@unheld.test", "ada@acme.test")]
    [InlineData("put", "ada@unheld.test", "ada@acme.test")]
    [InlineData("patch", "ada@acme.test", "ada")]
    public async Task AnUpdate_TurnsOnNobodyNew_ByANameThePostWouldRefuse(string verb, string address, string userName)
    {
        var directory = await DirectoryAsync();
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = "org_labs", Slug = "labs", DisplayName = "Labs", CreatedAt = DateTimeOffset.UtcNow,
            Domains = [new OrganizationDomain { Domain = "eng.acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
        });
        var id = await InvitedAtAsync(address);
        // The name the POST refuses: the one the request gives, else the account's address.
        var refusedName = userName == "ada@acme.test" ? address : userName;
        var post = await directory.PostAsJsonAsync(Users, new { userName = refusedName, active = true });
        var expected = await DetailAsync(post, HttpStatusCode.BadRequest, "invalidValue");

        var refused = await SendAsync(directory, verb, id, userName, true);

        Assert.Equal(expected, await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue"));
        Assert.Equal(MembershipStatus.Invited, (await RowOfAsync(id)).Status);
        Assert.Empty(_app.Calls);
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("put")]
    public async Task AnUpdate_TurnsOnNobodyNew_OutsideTheTokensDomains(string verb)
    {
        await DirectoryAsync();
        var (_, token) = await _factory.SeedScimClientAsync(
            "directory-bound", Acme, allowedEmailDomains: ["second.test"], organizationScoped: true);
        var bound = _factory.CreateClient();
        bound.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var id = await InvitedAtAsync("ada@acme.test");

        var refused = await SendAsync(bound, verb, id, "ada@acme.test", true);

        Assert.Contains("not permitted", await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue"));
        Assert.Equal(MembershipStatus.Invited, (await RowOfAsync(id)).Status);
        Assert.Empty(_app.Calls);
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("put")]
    public async Task TurningThemOffFirst_DoesNotMakeThemSomebodyTheDirectoryMayTurnOn(string verb)
    {
        var directory = await DirectoryAsync();
        var id = await InvitedAtAsync("ada@unheld.test");
        await SucceedsAsync(await SendAsync(directory, verb, id, "ada@unheld.test", false));

        var refused = await SendAsync(directory, verb, id, "ada@unheld.test", true);

        await DetailAsync(refused, HttpStatusCode.BadRequest, "invalidValue");
        Assert.Equal(MembershipStatus.Suspended, (await RowOfAsync(id)).Status);
        Assert.Empty(_app.Calls);
    }

    // An admitted member is the organization's to turn on again, wherever their address is.
    [Theory]
    [InlineData("patch")]
    [InlineData("put")]
    public async Task ASuspendedMember_IsTurnedOn_AtAnAddressThePostWouldRefuse(string verb)
    {
        var directory = await DirectoryAsync();
        var id = await InvitedAtAsync("ada@unheld.test");
        var row = await RowOfAsync(id);
        row.Status = MembershipStatus.Suspended;
        await _factory.OrganizationMembershipStore.UpsertAsync(row);

        await SucceedsAsync(await SendAsync(directory, verb, id, "ada@unheld.test", true));

        Assert.Equal(MembershipStatus.Active, (await RowOfAsync(id)).Status);
    }

    [Theory]
    [InlineData("invited")]
    [InlineData("neverAdmitted")]
    public async Task SomebodyTurnedOffWhileLapsed_IsKeptOffByAPostThatDoesNotSayActive(string kind)
    {
        var directory = await DirectoryAsync();
        var id = await NeverAdmittedAsync(kind);
        await LapseAsync();
        await SucceedsAsync(await PatchAsync(directory, id, ("active", "False")));
        await LapseAsync(lapsed: false);

        var posted = await directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test" });

        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);
        Assert.False((await posted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("active").GetBoolean());
        Assert.Equal(MembershipStatus.Suspended, (await RowOfAsync(id)).Status);
        Assert.Empty(_app.Calls);

        // Nor did the POST make them a member: after another lapse they are still refused.
        await LapseAsync();
        await DetailAsync(await PatchAsync(directory, id, ("active", "True")), HttpStatusCode.BadRequest, "invalidValue");
        await LapseAsync(lapsed: false);
        await SucceedsAsync(await PatchAsync(directory, id, ("active", "True")));
        Assert.Equal(MembershipStatus.Active, (await RowOfAsync(id)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SomebodyLeftByAFailedCreate_IsKeptOffByAPost_OnlyWhereTheDirectoryTurnedThemOff(bool turnedOff)
    {
        var directory = await DirectoryAsync();
        _members.FailNextUpsert = Failure.AfterStoring;
        _members.FailNextDelete = true;
        await DetailAsync(await LetInAsync(directory, "create", null), HttpStatusCode.ServiceUnavailable, null);
        var id = (await _factory.UserStore.FindByEmailAsync("ada@acme.test"))!.Id;
        if (turnedOff)
        {
            await LapseAsync();
            await SucceedsAsync(await PatchAsync(directory, id, ("active", "False")));
            await LapseAsync(lapsed: false);
        }

        var posted = await directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test" });

        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);
        Assert.Equal(
            turnedOff ? MembershipStatus.Suspended : MembershipStatus.Active, (await RowOfAsync(id)).Status);
        if (!turnedOff)
            return;

        await SucceedsAsync(await PatchAsync(directory, id, ("active", "True")));
        Assert.Equal(MembershipStatus.Active, (await RowOfAsync(id)).Status);
        Assert.Single(_factory.AuthHook.UserCreations);
    }

    private sealed class OneApp(Func<ProvisioningApp> app) : IProvisioningAppProvider
    {
        public Task<IReadOnlyList<ProvisioningApp>> GetAppsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ProvisioningApp>>([app()]);
    }

    /// <summary>An app that agrees, with an empty 200, wherever a test does not say otherwise.</summary>
    private sealed class FakeApp : HttpMessageHandler
    {
        public List<(string Path, string Body)> Calls { get; } = [];

        public Func<string, Task<HttpResponseMessage?>>? Answer { get; set; }

        public void On(string path, Func<HttpResponseMessage> answer) =>
            Answer = called => Task.FromResult(called == path ? answer() : null);

        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.Method == HttpMethod.Delete ? "DELETE" : request.RequestUri!.AbsolutePath["/hooks".Length..];
            Calls.Add((path, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return (Answer is null ? null : await Answer(path)) ?? new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// A request for a member reads their row again before it saves it. What another request does to them between
    /// the two is not undone.
    /// </summary>
    [Theory]
    [InlineData("suspended")]
    [InlineData("removed")]
    public async Task ASaveOfARowChangedSinceItWasRead_DecidesAgain(string meanwhile)
    {
        var directory = await DirectoryAsync();
        var created = await LetInAsync(directory, "create", null);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        // The read that judges the request comes first: the hook is for the one the save is made from.
        _members.AfterGet = () =>
        {
            _members.AfterGet = async () =>
            {
                var other = meanwhile == "removed"
                    ? await directory.DeleteAsync($"{Users}/{id}")
                    : await PatchAsync(directory, id, ("active", "False"));
                other.EnsureSuccessStatusCode();
            };
            return Task.CompletedTask;
        };

        var response = await PatchAsync(directory, id, ("externalId", "ext-2"));

        var row = await _factory.OrganizationMembershipStore.GetAsync(Acme, id);
        if (meanwhile == "removed")
        {
            Assert.Null(row);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        else
        {
            Assert.Equal(MembershipStatus.Suspended, row!.Status);
            Assert.Equal("ext-2", row.Scim!.ExternalId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    private enum Failure { None, BeforeStoring, AfterStoring }

    /// <summary>The factory's own membership store, whose next write can fail and whose listing a test can act before.</summary>
    private sealed class HookedMembershipStore(IOrganizationMembershipStore inner) : IOrganizationMembershipStore
    {
        public Failure FailNextUpsert { get; set; }

        /// <summary>How the write after that one fails.</summary>
        public Failure ThenFailUpsert { get; set; }

        public Func<Task>? BeforeList { get; set; }

        /// <summary>Runs once, after the next read of a single membership and before it is answered.</summary>
        public Func<Task>? AfterGet { get; set; }

        public Action<CancellationToken>? BeforeUpsert { get; set; }

        /// <summary>Runs once, after the next write has stored and before it returns or fails.</summary>
        public Func<OrganizationMembership, Task>? AfterStore { get; set; }

        public async Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default)
        {
            var row = OrganizationEventDiff.Clone(await inner.GetAsync(organizationId, userId, ct));
            if (AfterGet is { } meanwhile)
            {
                AfterGet = null;
                await meanwhile();
            }
            return row;
        }

        public Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default) => inner.ListByUserAsync(userId, ct);

        public async Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default)
        {
            if (BeforeList is not null)
                await BeforeList();
            return await inner.ListByOrganizationAsync(organizationId, ct);
        }

        public async Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default)
        {
            BeforeUpsert?.Invoke(ct);
            var failure = FailNextUpsert;
            (FailNextUpsert, ThenFailUpsert) = (ThenFailUpsert, Failure.None);
            if (failure != Failure.BeforeStoring)
                await inner.UpsertAsync(membership, ct);
            if (AfterStore is { } meanwhile)
            {
                AfterStore = null;
                await meanwhile(membership);
            }
            if (failure != Failure.None)
                throw new IOException("the store is down");
        }

        public bool FailNextDelete { get; set; }

        public Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default)
        {
            var fails = FailNextDelete;
            FailNextDelete = false;
            return fails ? throw new IOException("the store is down") : inner.DeleteAsync(organizationId, userId, ct);
        }
    }
}
