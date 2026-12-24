using Authagonal.Core.Stores;
using Authagonal.Core.Models;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

public sealed class AdminEndpointTests : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private void SetAdminAuth() =>
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);

    // -----------------------------------------------------------------------
    // POST /api/v1/profile — RegisterUser
    // -----------------------------------------------------------------------

    [Fact]
    public async Task RegisterUser_ValidRequest_Returns201()
    {
        SetAdminAuth();

        var response = await _client.PostAsJsonAsync("/api/v1/profile/", new
        {
            email = "newuser@example.com",
            password = "Str0ng!Pass",
            firstName = "Jane",
            lastName = "Doe"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("newuser@example.com", json.GetProperty("email").GetString());
        Assert.Equal("Jane", json.GetProperty("firstName").GetString());
        Assert.False(json.GetProperty("emailConfirmed").GetBoolean());
    }

    [Fact]
    public async Task RegisterUser_SendsVerificationEmail()
    {
        SetAdminAuth();

        await _client.PostAsJsonAsync("/api/v1/profile/", new
        {
            email = "verify@example.com",
            password = "Str0ng!Pass",
            firstName = "V",
            lastName = "User"
        });

        Assert.Contains(_factory.EmailService.SentEmails, e => e.Email == "verify@example.com" && e.Type == "verification");
    }

    [Fact]
    public async Task RegisterUser_RunsProvisioningByDefault()
    {
        SetAdminAuth();

        var response = await _client.PostAsJsonAsync("/api/v1/profile/", new
        {
            email = "provisioned@example.com",
            password = "Str0ng!Pass"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        Assert.Contains(id, _factory.Provisioning.Provisioned);
    }

    /// <summary>
    /// The caller is itself the provisioning target and is already part-way through setting this user
    /// up — provisioning it here would call that app back about a user it is in the middle of
    /// creating, carrying only the attributes that survived the round trip.
    /// </summary>
    [Fact]
    public async Task RegisterUser_SkipProvisioning_CreatesTheUserWithoutProvisioningIt()
    {
        SetAdminAuth();

        var response = await _client.PostAsJsonAsync("/api/v1/profile/", new
        {
            email = "self-provisioned@example.com",
            password = "Str0ng!Pass",
            skipProvisioning = true
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        // The identity exists...
        Assert.NotNull(await _factory.UserStore.GetAsync(id!));
        // ...and nothing was asked to provision it.
        Assert.DoesNotContain(id, _factory.Provisioning.Provisioned);
    }

    /// <summary>
    /// The calling app has made the account itself, so a DELETE still owed to it for that id would delete what it
    /// has just made: the create discharges it, waiting out a DELETE already being sent.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisterUser_SkipProvisioning_DischargesTheDeleteOwedForTheId(bool deleteUnderWay)
    {
        SetAdminAuth();
        await _factory.ProvisioningAppStore.UpsertAsync(new ProvisioningAppConfig
        {
            AppId = "app-a", Name = "App A", CallbackUrl = "https://hooks.example.com/prov/",
        });
        await _factory.OwedCompensationStore.RecordAsync(new OwedCompensation
        {
            UserId = "made-by-the-app", AppId = "app-a", TransactionId = "earlier",
            OwedSince = DateTimeOffset.UtcNow.AddMinutes(-5), NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        if (deleteUnderWay)
            await _factory.UserProvisionStore.HoldAsync(new ProvisionHold
            {
                UserId = "made-by-the-app", AppId = "app-a", TransactionId = "deleting-retrier", HeldAt = DateTimeOffset.UtcNow,
            });

        var create = _client.PostAsJsonAsync("/api/v1/profile/", new
        {
            userId = "made-by-the-app",
            email = "made-by-the-app@example.com",
            password = "Str0ng!Pass",
            skipProvisioning = true
        });
        if (deleteUnderWay)
        {
            await Task.Delay(500);
            Assert.False(create.IsCompleted);
            await _factory.UserProvisionStore.ReleaseHoldAsync("made-by-the-app", "app-a", "deleting-retrier");
        }

        Assert.Equal(HttpStatusCode.Created, (await create).StatusCode);
        Assert.Null(await ((IOwedCompensationStore)_factory.OwedCompensationStore).GetAsync("made-by-the-app", "app-a"));
        Assert.Empty(await _factory.UserProvisionStore.GetHoldsAsync("made-by-the-app"));
    }

    /// <summary>A host with no provisioning app configured is off: its owed table is never read.</summary>
    [Fact]
    public async Task RegisterUser_SkipProvisioning_WithNoProvisioningApp_DoesNotReadTheOwedTable()
    {
        await using var factory = new AuthagonalTestFactory
        {
            AfterAuthagonalCore = services => services.AddSingleton(
                DispatchProxy.Create<IOwedCompensationStore, UnreadableOwedStore>()),
        };
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.SeedTestDataAsync();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(client));

        var response = await client.PostAsJsonAsync("/api/v1/profile/", new
        {
            email = "no-apps@example.com",
            password = "Str0ng!Pass",
            skipProvisioning = true
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    public class UnreadableOwedStore : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new InvalidOperationException("the owed table cannot be read");
    }

    [Fact]
    public async Task RegisterUser_DuplicateEmail_Returns409()
    {
        SetAdminAuth();
        await _factory.SeedTestUserAsync(email: "dupe@example.com");

        var response = await _client.PostAsJsonAsync("/api/v1/profile/", new
        {
            email = "dupe@example.com",
            password = "Str0ng!Pass"
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task RegisterUser_WeakPassword_Returns400()
    {
        SetAdminAuth();

        var response = await _client.PostAsJsonAsync("/api/v1/profile/", new
        {
            email = "weak@example.com",
            password = "short"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("weak_password", json.GetProperty("error").GetString());
    }

    [Fact]
    public async Task RegisterUser_NoAuth_Returns401()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/profile/", new
        {
            email = "noauth@example.com",
            password = "Str0ng!Pass"
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RegisterUser_FiresAuthHook()
    {
        SetAdminAuth();

        await _client.PostAsJsonAsync("/api/v1/profile/", new
        {
            email = "hooked@example.com",
            password = "Str0ng!Pass"
        });

        Assert.Contains(_factory.AuthHook.UserCreations, c => c.Email == "hooked@example.com" && c.CreatedVia == "admin");
    }

    // -----------------------------------------------------------------------
    // GET /api/v1/profile/{userId}
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GetUser_ExistingUser_ReturnsProfile()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "getme@example.com");

        var response = await _client.GetAsync($"/api/v1/profile/{user.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("getme@example.com", json.GetProperty("email").GetString());
        Assert.Equal("Test", json.GetProperty("firstName").GetString());
    }

    [Fact]
    public async Task GetUser_NonexistentUser_Returns404()
    {
        SetAdminAuth();

        var response = await _client.GetAsync("/api/v1/profile/nonexistent");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // -----------------------------------------------------------------------
    // PUT /api/v1/profile — UpdateUser
    // -----------------------------------------------------------------------

    [Fact]
    public async Task UpdateUser_ValidRequest_UpdatesFields()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "update@example.com");

        var response = await _client.PutAsJsonAsync("/api/v1/profile/", new
        {
            userId = user.Id,
            firstName = "Updated",
            lastName = "Name",
            companyName = "Acme Inc",
            phone = "+1234567890"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Updated", json.GetProperty("firstName").GetString());
        Assert.Equal("Acme Inc", json.GetProperty("companyName").GetString());
    }

    [Fact]
    public async Task UpdateUser_ChangedPhone_ClearsPhoneNumberConfirmed_AndSameNumberKeepsIt()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "phone-admin@example.com");
        user.Phone = "+61400000001";
        user.PhoneNumberConfirmed = true; // as a Duende migration carries it
        await _factory.UserStore.UpdateAsync(user);

        // The same number again changes nothing about what was confirmed.
        var same = await _client.PutAsJsonAsync("/api/v1/profile/", new { userId = user.Id, phone = "+61400000001" });
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        Assert.True((await same.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("phoneNumberConfirmed").GetBoolean());

        var response = await _client.PutAsJsonAsync("/api/v1/profile/", new { userId = user.Id, phone = "+61400000002" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("+61400000002", json.GetProperty("phone").GetString());
        Assert.False(json.GetProperty("phoneNumberConfirmed").GetBoolean(), "a new number was never confirmed");
        Assert.False((await _factory.UserStore.GetAsync(user.Id))!.PhoneNumberConfirmed);
    }

    [Fact]
    public async Task UpdateUser_OrgChange_InvalidatesTokens()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "orgchange@example.com");

        // Store a grant for this user
        await _factory.GrantStore.StoreAsync(new Core.Models.PersistedGrant
        {
            Key = "test-grant",
            Type = "refresh_token",
            SubjectId = user.Id,
            ClientId = "test-client",
            Data = "data",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        });

        await _client.PutAsJsonAsync("/api/v1/profile/", new
        {
            userId = user.Id,
            organizationId = "new-org"
        });

        // All grants for this user should be removed
        var grants = await _factory.GrantStore.GetBySubjectAsync(user.Id);
        Assert.Empty(grants);
    }

    // -----------------------------------------------------------------------
    // DELETE /api/v1/profile/{userId}
    // -----------------------------------------------------------------------

    [Fact]
    public async Task DeleteUser_ExistingUser_Returns204()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "delete@example.com");

        var response = await _client.DeleteAsync($"/api/v1/profile/{user.Id}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // Verify user is gone
        var getResponse = await _client.GetAsync($"/api/v1/profile/{user.Id}");
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);
    }

    /// A deleted account must not stay listed as a member of the organisations it had joined.
    [Fact]
    public async Task DeleteUser_RemovesTheirOrganizationMemberships()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "member-delete@example.com");
        _factory.OrganizationMembershipStore
            .With("org-a", user.Id)
            .With("org-b", user.Id, Authagonal.Core.Models.MembershipStatus.Invited)
            .With("org-a", "someone-else");

        var response = await _client.DeleteAsync($"/api/v1/profile/{user.Id}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await _factory.OrganizationMembershipStore.ListByUserAsync(user.Id));
        Assert.NotNull(await _factory.OrganizationMembershipStore.GetAsync("org-a", "someone-else"));
    }

    [Fact]
    public async Task DeleteUser_NonexistentUser_Returns404()
    {
        SetAdminAuth();

        var response = await _client.DeleteAsync("/api/v1/profile/nonexistent");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // -----------------------------------------------------------------------
    // POST /api/v1/profile/{userId}/identities — LinkExternalIdentity
    // -----------------------------------------------------------------------

    [Fact]
    public async Task LinkExternalIdentity_Returns201()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "link@example.com");

        var response = await _client.PostAsJsonAsync($"/api/v1/profile/{user.Id}/identities", new
        {
            provider = "google",
            providerKey = "google-123",
            displayName = "test@gmail.com"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("google", json.GetProperty("provider").GetString());
    }

    // -----------------------------------------------------------------------
    // DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}
    // -----------------------------------------------------------------------

    [Fact]
    public async Task UnlinkExternalIdentity_Returns204()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "unlink@example.com");
        await _factory.UserStore.AddLoginAsync(new Core.Models.ExternalLoginInfo
        {
            UserId = user.Id,
            Provider = "google",
            ProviderKey = "g-456"
        });

        var response = await _client.DeleteAsync($"/api/v1/profile/{user.Id}/identities/google/g-456");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Directory + support routes
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SearchUsers_FindsByEmailPrefix()
    {
        SetAdminAuth();
        await _factory.SeedTestUserAsync(email: "findme@example.com");

        var response = await _client.GetAsync("/api/v1/profile/search?q=findme");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(json.GetProperty("users").EnumerateArray(),
            u => u.GetProperty("email").GetString() == "findme@example.com");
    }

    /// <summary>
    /// Exact, unlike search — a caller resolving "this address" to "this account" wants one answer or
    /// none, not a prefix match that happens to include somebody else.
    /// </summary>
    [Fact]
    public async Task GetUserByEmail_ReturnsTheOneAccount()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "exact@example.com");

        var response = await _client.GetAsync("/api/v1/profile/by-email?email=exact@example.com");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(user.Id, json.GetProperty("id").GetString());
    }

    [Fact]
    public async Task GetUserByEmail_UnknownAddress_Returns404()
    {
        SetAdminAuth();

        var response = await _client.GetAsync("/api/v1/profile/by-email?email=nobody@example.com");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task UsersExist_ReturnsOnlyTheOnesThatDo()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "real@example.com");

        var response = await _client.PostAsJsonAsync("/api/v1/profile/exists",
            new { userIds = new[] { user.Id, "does-not-exist" } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var ids = json.GetProperty("userIds").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal([user.Id], ids);
        Assert.False(json.GetProperty("truncated").GetBoolean());
    }

    /// <summary>
    /// Callers have been sending isActive and emailVerified on update all along; the request model
    /// had neither, so both were silently dropped and a "blocked" user stayed enabled.
    /// </summary>
    [Fact]
    public async Task UpdateUser_HonoursIsActiveAndEmailVerified()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "toggle@example.com", emailConfirmed: false);

        var response = await _client.PutAsJsonAsync("/api/v1/profile",
            new { userId = user.Id, isActive = false, emailVerified = true });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await _factory.UserStore.GetAsync(user.Id);
        Assert.False(stored!.IsActive);
        Assert.True(stored.EmailConfirmed);
    }

    [Fact]
    public async Task SetPassword_ReplacesTheCredential()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "reset@example.com");
        var before = (await _factory.UserStore.GetAsync(user.Id))!.PasswordHash;

        var response = await _client.PostAsJsonAsync($"/api/v1/profile/{user.Id}/set-password",
            new { password = "An0ther!Pass" });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var after = (await _factory.UserStore.GetAsync(user.Id))!;
        Assert.NotEqual(before, after.PasswordHash);
    }

    [Fact]
    public async Task SetPassword_WeakPassword_IsRefused()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "weak@example.com");

        var response = await _client.PostAsJsonAsync($"/api/v1/profile/{user.Id}/set-password",
            new { password = "x" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task UnlockUser_ClearsTheLockoutAndTheFailureCount()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "locked@example.com");
        user.LockoutEnd = DateTimeOffset.UtcNow.AddHours(1);
        user.AccessFailedCount = 5;
        await _factory.UserStore.UpdateAsync(user);

        var response = await _client.PostAsync($"/api/v1/profile/{user.Id}/unlock", null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var stored = await _factory.UserStore.GetAsync(user.Id);
        Assert.Null(stored!.LockoutEnd);
        Assert.Equal(0, stored.AccessFailedCount);
    }

    // -----------------------------------------------------------------------
    // PhoneNumberConfirmed — carried across by the Duende migrator, read back by the admin API beside phone
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GetUser_ReturnsPhoneNumberConfirmedBesidePhone()
    {
        SetAdminAuth();
        var confirmed = await _factory.SeedTestUserAsync(email: "phone-confirmed@example.com");
        confirmed.Phone = "+15550100";
        confirmed.PhoneNumberConfirmed = true;
        await _factory.UserStore.UpdateAsync(confirmed);
        var unconfirmed = await _factory.SeedTestUserAsync(email: "phone-unconfirmed@example.com");
        unconfirmed.Phone = "+15550101";
        await _factory.UserStore.UpdateAsync(unconfirmed);

        var yes = await (await _client.GetAsync($"/api/v1/profile/{confirmed.Id}")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("+15550100", yes.GetProperty("phone").GetString());
        Assert.True(yes.GetProperty("phoneNumberConfirmed").GetBoolean());

        var no = await (await _client.GetAsync($"/api/v1/profile/{unconfirmed.Id}")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("+15550101", no.GetProperty("phone").GetString());
        Assert.False(no.GetProperty("phoneNumberConfirmed").GetBoolean());
    }

    [Fact]
    public async Task ListUsers_ReturnsPhoneNumberConfirmedBesidePhone()
    {
        SetAdminAuth();
        var confirmed = await _factory.SeedTestUserAsync(email: "list-confirmed@example.com");
        confirmed.Phone = "+15550100";
        confirmed.PhoneNumberConfirmed = true;
        await _factory.UserStore.UpdateAsync(confirmed);
        var unconfirmed = await _factory.SeedTestUserAsync(email: "list-unconfirmed@example.com");
        unconfirmed.Phone = "+15550101";
        await _factory.UserStore.UpdateAsync(unconfirmed);

        var list = await (await _client.GetAsync("/api/v1/profile/")).Content.ReadFromJsonAsync<JsonElement>();
        var users = list.GetProperty("users").EnumerateArray().ToList();

        var yes = users.Single(u => u.GetProperty("id").GetString() == confirmed.Id);
        Assert.Equal("+15550100", yes.GetProperty("phone").GetString());
        Assert.True(yes.GetProperty("phoneNumberConfirmed").GetBoolean());
        var no = users.Single(u => u.GetProperty("id").GetString() == unconfirmed.Id);
        Assert.Equal("+15550101", no.GetProperty("phone").GetString());
        Assert.False(no.GetProperty("phoneNumberConfirmed").GetBoolean());
    }

    /// <summary>
    /// A support console needs to tell "forgotten their password" from "never had one, they use
    /// SSO" — opposite advice for someone who cannot get in. Presence only; the hash never leaves.
    /// </summary>
    [Fact]
    public async Task GetUser_ReportsWhetherThereIsAPasswordWithoutReturningIt()
    {
        SetAdminAuth();
        var user = await _factory.SeedTestUserAsync(email: "haspw@example.com");

        var response = await _client.GetAsync($"/api/v1/profile/{user.Id}");

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("hasPassword").GetBoolean());
        Assert.True(json.GetProperty("isActive").GetBoolean());
        Assert.Equal(0, json.GetProperty("accessFailedCount").GetInt32());
        Assert.DoesNotContain("passwordHash", json.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// count reached the store unbounded, so ?count=10000000 asked one admin request to read — and with
    /// field encryption on, decrypt — the entire directory into memory in a single page. It is clamped;
    /// the continuation token is how a caller gets the rest.
    /// </summary>
    [Fact]
    public async Task ListUsers_ClampsThePageSize()
    {
        SetAdminAuth();
        for (var i = 0; i < 250; i++)
        {
            await _factory.UserStore.CreateAsync(new Authagonal.Core.Models.AuthUser
            {
                Id = $"bulk-{i:D4}",
                Email = $"bulk-{i:D4}@example.com",
                NormalizedEmail = $"BULK-{i:D4}@EXAMPLE.COM",
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        var response = await _client.GetAsync("/api/v1/profile/?count=10000000");
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("users").GetArrayLength() <= 200,
            $"page held {json.GetProperty("users").GetArrayLength()} users");
        Assert.False(string.IsNullOrEmpty(json.GetProperty("continuationToken").GetString()));
    }

    /// <summary>
    /// Provisioning refuses an admin-created user: 422 provisioning_rejected, the user is rolled back out of
    /// every store, and the same request sent again, once provisioning succeeds, creates it.
    /// </summary>
    [Fact]
    public async Task RegisterUser_ProvisioningFailure_LeavesUserInNoPlace_Answers422_AndRetrySucceeds()
    {
        SetAdminAuth();
        const string email = "rolled-back-admin@example.com";
        var body = new { email, password = "Str0ng!Pass", firstName = "Jane" };
        _factory.RefuseAfterARecord();

        var refused = await _client.PostAsJsonAsync("/api/v1/profile/", body);

        Assert.Equal((HttpStatusCode)422, refused.StatusCode);
        Assert.Equal("provisioning_rejected", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        await _factory.AssertUserInNoPlaceAsync(_factory.Provisioning.Provisioned.Single(), email);

        _factory.ProvisionSuccessfully();
        var retry = await _client.PostAsJsonAsync("/api/v1/profile/", body);

        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.NotNull(await _factory.UserStore.FindByEmailAsync(email));
    }
}
