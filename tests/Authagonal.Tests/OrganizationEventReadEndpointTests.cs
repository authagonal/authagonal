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

namespace Authagonal.Tests;

/// <summary>
/// <c>GET /api/v1/organizations/{id}/events</c> (D-9): an organisation's recorded events, newest first,
/// paged as the members listing is, behind the admin policy, and absent (404) while events are off.
/// </summary>
public sealed class OrganizationEventReadEndpointTests : IAsyncLifetime
{
    private const string LimitedClientId = "limited-client";
    private const string LimitedClientSecret = "limited-secret-789";

    private readonly AuthagonalTestFactory _factory = new();
    private OrganizationEventLog? _log;
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    /// <summary>The host, with events on or off, the seed data and an admin token.</summary>
    private async Task BootAsync(bool events)
    {
        if (events) _log = _factory.EnableOrganizationEvents();
        _client = _factory.CreateClient();
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    private static HttpRequestMessage Build(HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return request;
    }

    private Task<HttpResponseMessage> AdminAsync(HttpMethod method, string url, object? body = null) =>
        _client.SendAsync(Build(method, url, _adminToken, body));

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<string> CreateOrgAsync(string slug)
    {
        var response = await AdminAsync(HttpMethod.Post, "/api/v1/organizations", new { slug, name = $"Name {slug}" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("id").GetString()!;
    }

    /// <summary>
    /// Writes through the host's decorated membership store, so each write records an event: the user
    /// is invited, joins, then is made an administrator (three events).
    /// </summary>
    private Task WriteMemberLifecycleAsync(string orgId, string userId) => Task.Run(async () =>
    {
        var members = _factory.Services.GetRequiredService<IOrganizationMembershipStore>();
        var created = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        OrganizationMembership At(string status, string role) => new()
        {
            OrganizationId = orgId,
            UserId = userId,
            Status = status,
            Roles = [role],
            CreatedAt = created,
            JoinedAt = status == MembershipStatus.Active ? created : null,
        };
        await members.UpsertAsync(At(MembershipStatus.Invited, "Member"));
        await members.UpsertAsync(At(MembershipStatus.Active, "Member"));
        await members.UpsertAsync(At(MembershipStatus.Active, "Administrator"));
    });

    /// <summary>
    /// Two organisations with events: <c>Org</c> has seven (created, then three for each of two users),
    /// the other two (created, one member invited). Returns once the sink has been handed all of them.
    /// </summary>
    private async Task<(string Org, string Other)> SeedEventsAsync()
    {
        var org = await CreateOrgAsync("events-a");
        var other = await CreateOrgAsync("events-b");
        await WriteMemberLifecycleAsync(org, "user-1");
        await WriteMemberLifecycleAsync(org, "user-2");
        await _factory.Services.GetRequiredService<IOrganizationMembershipStore>().UpsertAsync(new OrganizationMembership
        {
            OrganizationId = other, UserId = "user-9", Status = MembershipStatus.Invited, Roles = ["Member"],
            CreatedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
        });
        await _log!.WaitForCountAsync(org, 7);
        await _log.WaitForCountAsync(other, 2);
        return (org, other);
    }

    private async Task<string> GetLimitedTokenAsync()
    {
        var hasher = _factory.Services.GetRequiredService<PasswordHasher>();
        await _factory.ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = LimitedClientId,
            ClientName = "Limited Client",
            RequireClientSecret = true,
            RequirePkce = false,
            ClientSecretHashes = [hasher.HashPassword(LimitedClientSecret)],
            AllowedGrantTypes = ["client_credentials"],
            AllowedScopes = ["openid"],
            AccessTokenLifetimeSeconds = 3600,
        });

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["scope"] = "openid",
        });
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{LimitedClientId}:{LimitedClientSecret}"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/token") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        // Guard the premise: the token must really lack the admin scope.
        Assert.DoesNotContain(AuthagonalTestFactory.AdminScope, json.GetProperty("scope").GetString()!.Split(' '));
        return json.GetProperty("access_token").GetString()!;
    }

    private static List<string> Ids(JsonElement page) =>
        [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!)];

    [Fact]
    public async Task ListsTheOrganisationsEvents_NewestFirst()
    {
        await BootAsync(events: true);
        var (org, _) = await SeedEventsAsync();

        var response = await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{org}/events");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await JsonAsync(response);
        // The sink is handed events in commit order, so newest first is its reverse.
        var expected = _log!.For(org).Select(e => e.Id).Reverse().ToList();
        Assert.Equal(7, expected.Count);
        Assert.Equal(expected, Ids(page));
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);

        // The serialised event: the library's JSON member names.
        var newest = page.GetProperty("items")[0];
        Assert.Equal("organization.member.roles_changed", newest.GetProperty("type").GetString());
        Assert.Equal(org, newest.GetProperty("organizationId").GetString());
        Assert.Equal("user-2", newest.GetProperty("membership").GetProperty("userId").GetString());
        var oldest = page.GetProperty("items")[6];
        Assert.Equal("organization.created", oldest.GetProperty("type").GetString());
        Assert.Equal("events-a", oldest.GetProperty("organization").GetProperty("slug").GetString());
    }

    [Fact]
    public async Task TheListedEvents_CarryTheStoredModelsFieldNames_NotTheAdminApisDtoNames()
    {
        await BootAsync(events: true);
        var org = await CreateOrgAsync("events-names");
        var add = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{org}/domains", new { domain = "names.test" });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var claim = await JsonAsync(add);
        _factory.TxtResolver.Publish(claim.GetProperty("recordName").GetString()!, claim.GetProperty("recordValue").GetString()!);
        Assert.Equal(HttpStatusCode.OK,
            (await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{org}/domains/names.test/verify")).StatusCode);
        await _log!.WaitForCountAsync(org, 3);

        var page = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{org}/events"));

        var created = page.GetProperty("items").EnumerateArray()
            .Single(e => e.GetProperty("type").GetString() == "organization.created");
        var organization = created.GetProperty("organization");
        Assert.Equal("Name events-names", organization.GetProperty("displayName").GetString());
        Assert.False(organization.TryGetProperty("name", out _));

        var verified = page.GetProperty("items").EnumerateArray()
            .Single(e => e.GetProperty("type").GetString() == "organization.domain.verified");
        var domain = verified.GetProperty("domain");
        Assert.Equal("names.test", domain.GetProperty("domain").GetString());
        Assert.False(string.IsNullOrEmpty(domain.GetProperty("verificationToken").GetString()));
        Assert.NotEqual(JsonValueKind.Null, domain.GetProperty("createdAt").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, domain.GetProperty("verifiedAt").ValueKind);
        Assert.False(domain.TryGetProperty("verified", out _));
    }

    [Fact]
    public async Task AnotherOrganisationsEvents_AreNotListed()
    {
        await BootAsync(events: true);
        var (org, other) = await SeedEventsAsync();

        var page = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{org}/events"));
        var otherPage = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{other}/events"));

        Assert.All(page.GetProperty("items").EnumerateArray(),
            e => Assert.Equal(org, e.GetProperty("organizationId").GetString()));
        Assert.Empty(Ids(page).Intersect(Ids(otherPage)));
        Assert.Equal(_log!.For(other).Select(e => e.Id).Reverse(), Ids(otherPage));
        Assert.Equal(2, Ids(otherPage).Count);
    }

    [Fact]
    public async Task PagesAcrossTwoPages_EveryEventOnce_NewestFirst()
    {
        await BootAsync(events: true);
        var (org, _) = await SeedEventsAsync();
        var expected = _log!.For(org).Select(e => e.Id).Reverse().ToList();

        var first = await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{org}/events?limit=4");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstJson = await JsonAsync(first);
        Assert.Equal(expected.Take(4), Ids(firstJson));
        var cursor = firstJson.GetProperty("nextCursor").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));

        var second = await AdminAsync(HttpMethod.Get,
            $"/api/v1/organizations/{org}/events?limit=4&cursor={Uri.EscapeDataString(cursor!)}");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondJson = await JsonAsync(second);
        Assert.Equal(expected.Skip(4), Ids(secondJson));
        Assert.Equal(JsonValueKind.Null, secondJson.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    public async Task NoToken_Answers401_AndATokenWithoutTheAdminScope_Answers403()
    {
        await BootAsync(events: true);
        var (org, _) = await SeedEventsAsync();
        var url = $"/api/v1/organizations/{org}/events";

        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(Build(HttpMethod.Get, url, null))).StatusCode);

        var limited = await GetLimitedTokenAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(Build(HttpMethod.Get, url, limited))).StatusCode);
    }

    [Fact]
    public async Task AnUnknownOrganisation_Answers404_AsTheMembersListingDoes()
    {
        await BootAsync(events: true);

        var events = await AdminAsync(HttpMethod.Get, "/api/v1/organizations/no-such-org/events");
        var members = await AdminAsync(HttpMethod.Get, "/api/v1/organizations/no-such-org/members");

        Assert.Equal(HttpStatusCode.NotFound, events.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, members.StatusCode);
        var json = await JsonAsync(events);
        Assert.Equal("organization_not_found", json.GetProperty("error").GetString());
        Assert.Equal(await members.Content.ReadAsStringAsync(), await events.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ADeletedOrganisationsEvents_StayReadable_NewestFirst()
    {
        await BootAsync(events: true);
        var org = await CreateOrgAsync("events-gone");
        await WriteMemberLifecycleAsync(org, "user-1");
        await _log!.WaitForCountAsync(org, 4);

        var deleted = await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{org}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{org}/members")).StatusCode);
        await Task.Run(async () =>
        {
            for (var i = 0; i < 100 && !_log.For(org).Any(e => e.Type == "organization.deleted"); i++)
                await Task.Delay(50);
        });

        var response = await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{org}/events");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await JsonAsync(response);
        var expected = _log.For(org).Select(e => e.Id).Reverse().ToList();
        Assert.True(expected.Count >= 5);
        Assert.Equal(expected, Ids(page));
        Assert.Equal("organization.deleted", page.GetProperty("items")[0].GetProperty("type").GetString());
        Assert.Equal("organization.created", page.GetProperty("items")[expected.Count - 1].GetProperty("type").GetString());
    }

    [Fact]
    public async Task AMalformedCursor_Answers400InvalidCursor_AsTheMembersListingDoes()
    {
        await BootAsync(events: true);
        var (org, _) = await SeedEventsAsync();

        var events = await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{org}/events?cursor=zzz");
        var members = await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{org}/members?cursor=zzz");

        Assert.Equal(HttpStatusCode.BadRequest, events.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, members.StatusCode);
        Assert.Equal("invalid_cursor", (await JsonAsync(events)).GetProperty("error").GetString());
        Assert.Equal(await members.Content.ReadAsStringAsync(), await events.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WithEventsOff_TheRouteAnswers404_ForAnExistingOrganisation()
    {
        await BootAsync(events: false);
        var org = await CreateOrgAsync("events-off");

        var response = await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{org}/events");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("organization_events_not_enabled", (await JsonAsync(response)).GetProperty("error").GetString());
        // The members listing beside it is unaffected.
        Assert.Equal(HttpStatusCode.OK, (await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{org}/members")).StatusCode);
    }
}
