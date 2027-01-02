using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Migration;
using Authagonal.Protocol.Services;
using Authagonal.Server.Endpoints;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Scim;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// The custom attributes that are the server's own record of an account: nothing that takes custom attributes
/// writes one, and no token carries one.
/// </summary>
public sealed class OwnMarksTests : IAsyncLifetime
{
    private static readonly string[] Marks =
    [
        FederatedAdoptionReset.Attribute,
        MovedAddress.Attribute,
        MovedAddress.ProvenAttribute,
        OrganizationOperations.ClearedTagAttribute + "org-a",
        OrganizationOperations.DirectoryHadAttribute + "org-a",
    ];

    private readonly AuthagonalTestFactory _factory = new()
    {
        ConfigureAuthOptions = o => o.AllowPasswordlessAccountClaim = true,
    };
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    // Since v0.22.0 a registration's attribute names have been limited to this length, so a longer name is one that
    // nobody registering on such a release can have put on an account.
    [Fact]
    public void EveryMarkIsLongerThanARegistrationCouldWrite() =>
        Assert.All(
            (string[])
            [
                FederatedAdoptionReset.Attribute,
                MovedAddress.Attribute,
                MovedAddress.ProvenAttribute,
                OrganizationOperations.ClearedTagAttribute,
                OrganizationOperations.DirectoryHadAttribute,
            ],
            name => Assert.True(name.Length > AuthEndpoints.MaxSelfServiceAttributeKeyLength, $"{name.Length}: {name}"));

    [Fact]
    public async Task AnAdministratorsRegistration_CannotWriteOne()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/profile/")
        {
            Content = JsonContent.Create(new
            {
                email = "made@example.com",
                password = "NewPass1234!",
                customAttributes = Attributes(),
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));

        var response = await _client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        var user = await _factory.UserStore.FindByEmailAsync("made@example.com");
        Assert.Equal(["harmless"], user!.CustomAttributes.Keys);
    }

    // What an earlier release staged for a claim of a passwordless account is applied when the link is clicked.
    [Fact]
    public async Task AStagedClaim_CannotWriteOne()
    {
        // An account without a password, which a registration for its address claims.
        var passwordless = await _factory.SeedTestUserAsync("staged@example.com");
        passwordless.PasswordHash = null;
        await _factory.UserStore.UpdateAsync(passwordless);
        var response = await _client.PostAsJsonAsync("/api/auth/register",
            new { email = "staged@example.com", password = "NewPass1234!" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var user = (await _factory.UserStore.FindByEmailAsync("staged@example.com"))!;
        user.PendingClaimJson = JsonSerializer.Serialize(new { customAttributes = Attributes() });
        await _factory.UserStore.UpdateAsync(user);

        var sent = _factory.EmailService.SentEmails.Last(e => e.Type == "verification" && e.Email == "staged@example.com");
        var token = System.Web.HttpUtility.ParseQueryString(new Uri(sent.CallbackUrl).Query)["token"]!;
        var confirm = await _client.PostAsJsonAsync("/api/auth/confirm-email", new { token });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);

        var after = (await _factory.UserStore.FindByEmailAsync("staged@example.com"))!;
        // The server's own records of the link just followed are the only other names on the account.
        string[] records = [UserInviteOperations.ConfirmedByLinkAttribute, PasswordlessClaim.ConfirmedAttribute];
        Assert.Equal(records.Order(), after.CustomAttributes.Keys.Where(OwnMarks.Is).Order());
        Assert.Equal(["harmless"], after.CustomAttributes.Keys.Where(k => !OwnMarks.Is(k)));
    }

    [Fact]
    public void AnImportedLine_CannotWriteOne()
    {
        var record = new NdjsonUserRecord { Email = "imported@example.com", Attributes = Attributes() };

        var user = NdjsonUserMapper.ToNewAuthUser(record, DateTimeOffset.UtcNow);
        Assert.Equal(["harmless"], user.CustomAttributes.Keys);

        user.CustomAttributes[FederatedAdoptionReset.Attribute] = "held";
        NdjsonUserMapper.ApplyToExisting(user, record, DateTimeOffset.UtcNow);
        Assert.Equal("held", user.CustomAttributes[FederatedAdoptionReset.Attribute]);
    }

    [Fact]
    public void AMigratedClaim_CannotWriteOne()
    {
        var user = new AuthUser { Id = "u", Email = "u@example.com", NormalizedEmail = "U@EXAMPLE.COM" };

        DuendeMappings.ApplyClaims(user, Attributes(), overwrite: true);

        Assert.Equal(["harmless"], user.CustomAttributes.Keys);
    }

    [Fact]
    public async Task NoTokenCarriesOne_WhateverAScopeLists()
    {
        string[] names = [.. Marks, OrganizationScimWriter.PendingCreateAttribute, "department"];
        var clients = _factory.Services.GetRequiredService<IClientStore>();
        var client = (await clients.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.AllowedScopes = [.. client.AllowedScopes, "profile.extras"];
        await _factory.ClientStore.UpsertAsync(client);
        await _factory.ScopeStore.CreateAsync(new Scope { Name = "profile.extras", UserClaims = [.. names] });

        var user = await _factory.SeedTestUserAsync();
        foreach (var name in names)
            user.CustomAttributes[name] = "value";
        await _factory.UserStore.UpdateAsync(user);

        using var scope = _factory.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<IProtocolTokenService>();
        var subject = await scope.ServiceProvider.GetRequiredService<UserStoreOidcSubjectResolver>()
            .BuildSubjectAsync(user, client);

        foreach (var token in (string[])
                 [
                     await tokens.CreateAccessTokenAsync(subject, client, ["openid", "profile.extras"]),
                     await tokens.CreateIdTokenAsync(subject, client, ["openid", "profile.extras"]),
                 ])
        {
            var claims = new JsonWebTokenHandler().ReadJsonWebToken(token).Claims.Select(c => c.Type).ToList();
            Assert.Contains("department", claims);
            Assert.DoesNotContain(claims, c => c.StartsWith("authagonal:", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static Dictionary<string, string> Attributes() =>
        Marks.ToDictionary(m => m, _ => "planted").Concat([new("harmless", "fine")]).ToDictionary();
}
