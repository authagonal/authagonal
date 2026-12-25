using System.Net.Http;
using Authagonal.Core.Models;

namespace Authagonal.Tests;

/// <summary>
/// A suspended member of a backfilled organisation inherits no organisation, although the account's tag is
/// the legacy value and not the organisation's id.
/// </summary>
public sealed class OrganizationBackfilledSuspensionTests : BackfilledOrganizationTestBase
{
    [Fact]
    public async Task ASuspendedMember_GetsNoOrgId_AtSignIn()
    {
        var (user, organization) = await BackfilledMemberAsync();
        await SuspendAsync(organization.Id, user.Id);

        AssertOrganization(await SignInAndRedeemAsync(), expected: null);
    }

    [Fact]
    public async Task ASuspendedMember_GetsNoOrgId_OnRefresh()
    {
        var (user, organization) = await BackfilledMemberAsync();
        var tokens = await SignInAndRedeemAsync();
        AssertOrganization(tokens, expected: Legacy);
        await SuspendAsync(organization.Id, user.Id);

        AssertOrganization(await RefreshAsync(tokens), expected: null);
    }

    [Fact]
    public async Task AnActiveMember_KeepsTheLegacyValueAsItsOrgId()
    {
        await BackfilledMemberAsync();

        var tokens = await SignInAndRedeemAsync();
        var refreshed = await RefreshAsync(tokens);

        AssertOrganization(tokens, expected: Legacy);
        AssertOrganization(refreshed, expected: Legacy);
    }

    [Fact]
    public async Task ASuspensionInAnotherOrganization_LeavesTheLegacyValue()
    {
        var (user, _) = await BackfilledMemberAsync();
        _factory.OrganizationStore.With("org-beta", "beta", "Beta Industries");
        _factory.OrganizationMembershipStore.With("org-beta", user.Id, MembershipStatus.Suspended);

        AssertOrganization(await SignInAndRedeemAsync(), expected: Legacy);
    }

    private Task SuspendAsync(string organizationId, string userId) => AdminAsync(HttpMethod.Put,
        $"/api/v1/organizations/{organizationId}/members/{userId}", new { status = "suspended" });
}
