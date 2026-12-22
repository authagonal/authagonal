using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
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

    private enum Failure { None, BeforeStoring, AfterStoring }

    /// <summary>The factory's own membership store, whose next write can fail and whose listing a test can act before.</summary>
    private sealed class HookedMembershipStore(IOrganizationMembershipStore inner) : IOrganizationMembershipStore
    {
        public Failure FailNextUpsert { get; set; }

        public Func<Task>? BeforeList { get; set; }

        public Action<CancellationToken>? BeforeUpsert { get; set; }

        public Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default) => inner.GetAsync(organizationId, userId, ct);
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
            FailNextUpsert = Failure.None;
            if (failure != Failure.BeforeStoring)
                await inner.UpsertAsync(membership, ct);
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
