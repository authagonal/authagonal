using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// A provider that writes a membership's two rows in turn answers false for a write made and then removed. Whoever
/// began with no row leaves the removal standing rather than make the membership a second time.
/// </summary>
public sealed class MembershipRemovedAsItWasMadeTests
{
    private const string Org = "org_acme";

    // The first write of a membership is made, removed, and answered false.
    private static IOrganizationMembershipStore RemovedOnce(IOrganizationMembershipStore inner)
    {
        var removed = false;
        return Intercept<IOrganizationMembershipStore>.Around(inner, (method, args, call) =>
        {
            if (removed || method.Name != nameof(IOrganizationMembershipStore.ReplaceIfUnchangedAsync))
                return call();
            removed = true;
            return MadeAndRemovedAsync((OrganizationMembership)args![1]!);

            async Task<bool> MadeAndRemovedAsync(OrganizationMembership made)
            {
                Assert.True(await (Task<bool>)call()!);
                await inner.DeleteAsync(made.OrganizationId, made.UserId);
                return false;
            }
        });
    }

    private static Organization Acme() => new()
    {
        Id = Org, Slug = "acme", DisplayName = "Acme", CreatedAt = DateTimeOffset.UtcNow,
        AllowAutoMembership = true, RequireMembershipForTokens = true,
        Domains = [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
    };

    [Fact]
    public async Task ACompanySignIn_LeavesItRemoved()
    {
        var members = new WritableOrganizationMembershipStore();

        await FederatedOrganizationBinding.BindAsync(
            RemovedOnce(members), Org, "user-1", "connection", NullLogger.Instance);

        Assert.Null(await members.GetAsync(Org, "user-1"));
    }

    [Fact]
    public async Task AnAutoJoin_LeavesItRemoved_AndRefusesAsForNoMember()
    {
        var organizations = new WritableOrganizationStore();
        await organizations.UpsertAsync(Acme());
        var members = new WritableOrganizationMembershipStore();
        var selector = new OrganizationSelector(
            organizations, RemovedOnce(members), NullLogger<OrganizationSelector>.Instance);
        var user = new AuthUser
        {
            Id = "user-1", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST", EmailConfirmed = true,
        };

        await Assert.ThrowsAsync<OrganizationAccessDeniedException>(
            () => selector.SelectAsync(user, client: null, requestedOrganization: "acme"));

        Assert.Null(await members.GetAsync(Org, user.Id));
    }

    // Answered as for any write that could not be completed: the directory sends it again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADirectorysCreate_LeavesItRemoved_AndAsksToBeSentAgain(bool accountHeld)
    {
        await using var factory = new AuthagonalTestFactory();
        factory.OverrideStores = services =>
            services.AddSingleton(RemovedOnce(factory.OrganizationMembershipStore));
        using var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        await factory.OrganizationStore.UpsertAsync(Acme());
        var (_, token) = await factory.SeedScimClientAsync("directory-acme", Org, organizationScoped: true);
        using var directory = factory.CreateClient();
        directory.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (accountHeld)
            await factory.UserStore.CreateAsync(new AuthUser
            {
                Id = "user-1", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST", EmailConfirmed = true,
            });

        var created = await directory.PostAsJsonAsync("/scim/v2/Users", new { userName = "ada@acme.test" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, created.StatusCode);
        Assert.Empty(await factory.OrganizationMembershipStore.ListByOrganizationAsync(Org));

        var again = await directory.PostAsJsonAsync("/scim/v2/Users", new { userName = "ada@acme.test" });

        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        Assert.Single(await factory.OrganizationMembershipStore.ListByOrganizationAsync(Org));
    }
}
