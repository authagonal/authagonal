using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// Accepting an invitation, or an administrator adding the member, where the account write that drops the note of an
/// open invitation fails: what was asked is done, and the note goes at the next event that ends the invitation.
/// </summary>
public sealed class OrganizationInvitationNoteFailureTests : IAsyncLifetime
{
    private const string Acme = "org-acme";
    private const string Beta = "org-beta";
    private const string Invited = "person@acme.test";
    private const string Note = "never_accepted:";

    private readonly AuthagonalTestFactory _factory = new();
    private DropRefusal _refusal = null!;
    private HttpClient _client = null!;
    private HttpClient _admin = null!;

    private IOrganizationMembershipStore Memberships => _factory.Services.GetRequiredService<IOrganizationMembershipStore>();

    public async Task InitializeAsync()
    {
        var users = DispatchProxy.Create<IUserStore, DropRefusal>();
        _refusal = (DropRefusal)users;
        _refusal.Inner = _factory.UserStore;
        _factory.UserStoreOverride = users;
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        foreach (var (id, domain) in new[] { (Acme, "acme.test"), (Beta, "beta.test") })
        {
            await _factory.OrganizationStore.UpsertAsync(new Organization
            {
                Id = id,
                Slug = id,
                DisplayName = id,
                CreatedAt = DateTimeOffset.UtcNow,
                Domains = [new OrganizationDomain { Domain = domain, VerifiedAt = DateTimeOffset.UtcNow }],
            });
        }
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task AFailureToDropTheNote_DoesNotStopTheActivation_AndTheNextLinkDropsIt()
    {
        var userId = await InviteAsync();
        var invitation = LastMailedToken();
        // A note for the acceptance to drop: invited to Beta too, and removed from it.
        await AddAsync(userId, Beta, MembershipStatus.Invited);
        await RemoveAsync(userId, Beta);

        _refusal.Armed = true;
        await FollowAsync(invitation);
        _refusal.Armed = false;

        Assert.True(_refusal.Refused > 0);
        var row = (await Memberships.GetAsync(Acme, userId))!;
        Assert.Equal(MembershipStatus.Active, row.Status);
        Assert.NotNull(row.JoinedAt);
        Assert.True(await NotedAsync(userId));

        // Confirmed by now, so this link confirms nothing: it still ends the invitations.
        await ExpectAsync(_client.PostAsJsonAsync("/api/auth/forgot-password", new { email = Invited }), HttpStatusCode.OK);
        await FollowAsync(LastMailedToken());

        Assert.False(await NotedAsync(userId));
    }

    [Fact]
    public async Task AFailureToDropTheNote_DoesNotFailTheAdministratorsAdd_AndSettingActiveAgainDropsIt()
    {
        var userId = await InviteAsync();
        await RemoveAsync(userId, Acme);
        Assert.True(await NotedAsync(userId));

        _refusal.Armed = true;
        await AddAsync(userId, Acme, MembershipStatus.Active);
        _refusal.Armed = false;

        Assert.True(_refusal.Refused > 0);
        Assert.Equal(MembershipStatus.Active, (await Memberships.GetAsync(Acme, userId))!.Status);
        Assert.True(await NotedAsync(userId));

        await ExpectAsync(_admin.PutAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members/{userId}", new { status = MembershipStatus.Active }), HttpStatusCode.OK);

        Assert.False(await NotedAsync(userId));
    }

    private async Task<string> InviteAsync()
    {
        await ExpectAsync(
            _admin.PostAsJsonAsync("/api/v1/profile/invite", new { email = Invited, organizationId = Acme }),
            HttpStatusCode.OK);
        return (await _factory.UserStore.FindByEmailAsync(Invited))!.Id;
    }

    private Task AddAsync(string userId, string organizationId, string status) => ExpectAsync(
        _admin.PostAsJsonAsync($"/api/v1/organizations/{organizationId}/members", new { userId, status }),
        HttpStatusCode.Created);

    private Task RemoveAsync(string userId, string organizationId) => ExpectAsync(
        _admin.DeleteAsync($"/api/v1/organizations/{organizationId}/members/{userId}"), HttpStatusCode.NoContent);

    private string LastMailedToken() =>
        HttpUtility.ParseQueryString(new Uri(_factory.EmailService.SentEmails.Last().CallbackUrl).Query)["p"]!;

    private Task FollowAsync(string token) => ExpectAsync(
        _client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "Test1234!" }), HttpStatusCode.OK);

    private async Task<bool> NotedAsync(string userId) =>
        (await _factory.UserStore.GetAsync(userId))!.CustomAttributes.Keys.Any(k => k.Contains(Note));

    private static async Task ExpectAsync(Task<HttpResponseMessage> request, HttpStatusCode status)
    {
        var response = await request;
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    /// <summary>While armed, refuses an account write that would leave fewer notes than the account holds.</summary>
    public class DropRefusal : DispatchProxy
    {
        public IUserStore Inner { get; set; } = null!;
        public bool Armed { get; set; }
        public int Refused { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (Armed && targetMethod!.Name == nameof(IUserStore.UpdateAsync) && args![0] is AuthUser user
                && Notes(Inner.GetAsync(user.Id).GetAwaiter().GetResult()) > Notes(user))
            {
                Refused++;
                return Task.FromException(new IOException("one failed account write"));
            }
            return targetMethod!.Invoke(Inner, args);
        }

        private static int Notes(AuthUser? user) => user?.CustomAttributes.Keys.Count(k => k.Contains(Note)) ?? 0;
    }
}
