using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using DnsClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Authagonal.Tests;

/// <summary>
/// What a verified domain still admits once its DNS record has been gone for a long time, seen from the
/// sign-in that would join an address under it to the organisation.
/// </summary>
public sealed class OrganizationDomainRecheckEndpointTests : IAsyncLifetime
{
    private const string Domain = "acme.com";

    private readonly AuthagonalTestFactory _factory = new();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task AnAddressUnderADomainWhoseRecordIsLongGone_IsNotJoined()
    {
        var (orgId, recordName, _) = await VerifiedOrganizationAsync("acme");

        _factory.TxtResolver.Publish(recordName); // the record is deleted
        await DaysPassAsync(30);

        var userId = await SignInToOrganizationAsync("new.person@acme.com", "acme");

        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync(orgId, userId));
    }

    [Fact]
    public async Task AnAddressUnderADomainWhoseLookupFailsForGood_IsNotJoined()
    {
        var (orgId, recordName, _) = await VerifiedOrganizationAsync("acme");

        // Only the domain's own name fails: the control name is still answered.
        _factory.TxtResolver.Fail(recordName, new DnsResponseException(DnsResponseCode.ServerFailure, "SERVFAIL"));
        await DaysPassAsync(30);

        var userId = await SignInToOrganizationAsync("new.person@acme.com", "acme");

        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync(orgId, userId));
    }

    [Fact]
    public async Task AnAddressUnderADomainWhoseRecordIsStillThere_IsJoined()
    {
        var (orgId, _, _) = await VerifiedOrganizationAsync("acme");

        await DaysPassAsync(30);

        var userId = await SignInToOrganizationAsync("new.person@acme.com", "acme");

        var membership = await _factory.OrganizationMembershipStore.GetAsync(orgId, userId);
        Assert.Equal(MembershipStatus.Active, membership?.Status);
    }

    [Fact]
    public async Task SomeoneAlreadyInTheOrganization_StaysInIt_WhenTheDomainLapses()
    {
        var (orgId, recordName, _) = await VerifiedOrganizationAsync("acme");
        var userId = await SignInToOrganizationAsync("early.person@acme.com", "acme");

        _factory.TxtResolver.Publish(recordName);
        await DaysPassAsync(30);

        await AuthorizeAsync("acme");
        var membership = await _factory.OrganizationMembershipStore.GetAsync(orgId, userId);
        Assert.Equal(MembershipStatus.Active, membership?.Status);
    }

    [Fact]
    public async Task ALapsedDomainIsReported_AndVerifyingItAgainAdmitsAgain()
    {
        var (orgId, recordName, recordValue) = await VerifiedOrganizationAsync("acme");
        _factory.TxtResolver.Publish(recordName);
        await DaysPassAsync(30);

        var lapsed = await DomainAsync(orgId);
        Assert.True(lapsed.GetProperty("verified").GetBoolean());
        Assert.Equal(JsonValueKind.String, lapsed.GetProperty("lapsedAt").ValueKind);
        Assert.Equal(JsonValueKind.String, lapsed.GetProperty("firstMissedAt").ValueKind);
        Assert.Equal(JsonValueKind.String, lapsed.GetProperty("lastMissedAt").ValueKind);
        Assert.True(lapsed.GetProperty("missedChecks").GetInt32() >= 3);

        var verifyUrl = $"/api/v1/organizations/{orgId}/domains/{Domain}/verify";
        Assert.Equal(HttpStatusCode.Conflict, (await AdminAsync(HttpMethod.Post, verifyUrl)).StatusCode);

        _factory.TxtResolver.Publish(recordName, recordValue);
        Assert.Equal(HttpStatusCode.OK, (await AdminAsync(HttpMethod.Post, verifyUrl)).StatusCode);

        var restored = await DomainAsync(orgId);
        Assert.False(IsSet(restored, "lapsedAt"));
        Assert.False(IsSet(restored, "firstMissedAt"));
        Assert.True(IsSet(restored, "lastConfirmedAt"));

        var userId = await SignInToOrganizationAsync("new.person@acme.com", "acme");
        Assert.NotNull(await _factory.OrganizationMembershipStore.GetAsync(orgId, userId));
    }

    [Fact]
    public async Task ALapsedDomainCannotBeClaimedByAnotherOrganization()
    {
        var (_, recordName, _) = await VerifiedOrganizationAsync("acme");
        _factory.TxtResolver.Publish(recordName);
        await DaysPassAsync(30);

        var created = await AdminAsync(HttpMethod.Post, "/api/v1/organizations", new { slug = "other", name = "Other" });
        var otherId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var claimed = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{otherId}/domains", new { domain = Domain });

        Assert.Equal(HttpStatusCode.Conflict, claimed.StatusCode);
    }

    // ---- helpers -----------------------------------------------------------------------------------

    /// <summary>One run of the re-check a day, as the scheduled service would make it.</summary>
    private async Task DaysPassAsync(int days)
    {
        for (var day = 0; day < days; day++)
        {
            _clock.Advance(TimeSpan.FromDays(1));
            await using var scope = _factory.Services.CreateAsyncScope();
            var operations = ActivatorUtilities.CreateInstance<OrganizationOperations>(scope.ServiceProvider, _clock);
            await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);
        }
    }

    private async Task<JsonElement> DomainAsync(string orgId)
    {
        var response = await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("domains")[0];
    }

    private static bool IsSet(JsonElement domain, string property) =>
        domain.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null;

    private async Task<(string OrgId, string RecordName, string RecordValue)> VerifiedOrganizationAsync(string slug)
    {
        var created = await AdminAsync(HttpMethod.Post, "/api/v1/organizations",
            new { slug, name = $"Name {slug}", allowAutoMembership = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var orgId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var claimed = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = Domain });
        Assert.Equal(HttpStatusCode.Created, claimed.StatusCode);
        var claim = await claimed.Content.ReadFromJsonAsync<JsonElement>();
        var recordName = claim.GetProperty("recordName").GetString()!;
        var recordValue = claim.GetProperty("recordValue").GetString()!;

        _factory.TxtResolver.Publish(recordName, recordValue);
        var verified = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains/{Domain}/verify");
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);

        return (orgId, recordName, recordValue);
    }

    /// <summary>Signs a confirmed address in and asks for a token in the organisation. Returns the user id.</summary>
    private async Task<string> SignInToOrganizationAsync(string email, string slug)
    {
        var user = await _factory.SeedTestUserAsync(email);
        var login = await _client.PostAsJsonAsync("/api/auth/login", new { email, password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        await AuthorizeAsync(slug);
        return user.Id;
    }

    /// <summary>Asks for a code in the organisation, with whoever is signed in.</summary>
    private async Task AuthorizeAsync(string slug)
    {
        var authorize = await _client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
            $"&response_type=code&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            "&scope=openid&state=xyz&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM" +
            $"&code_challenge_method=S256&organization={slug}");
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        Assert.StartsWith("https://app.test/callback", authorize.Headers.Location!.ToString());
    }

    private Task<HttpResponseMessage> AdminAsync(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null) request.Content = JsonContent.Create(body);
        return _client.SendAsync(request);
    }
}
