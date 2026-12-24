using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// A sign-in writes a membership from a row read earlier. What a directory or an administrator did to the row
/// in between must stand: a suspension stays, a removal is not undone, a row made meanwhile keeps its link.
/// </summary>
public sealed class OrganizationSignInRaceTests
{
    private const string OrgId = "org_acme";
    private const string UserId = "user-1";

    private readonly WritableOrganizationMembershipStore _members = new();

    private static OrganizationMembership Row(string status, bool linked = false) => new()
    {
        OrganizationId = OrgId,
        UserId = UserId,
        Status = status,
        Roles = linked ? ["auditor"] : [],
        Scim = linked ? new OrganizationMembershipScim { UserName = "jane", ExternalId = "ext-1" } : null,
        CreatedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
    };

    /// <summary>The store, with <paramref name="race"/> applied to the row after the first read through <paramref name="read"/>.</summary>
    private async Task<IOrganizationMembershipStore> RacingAsync(string read, string race)
    {
        if (race != "create")
            await _members.UpsertAsync(Row(MembershipStatus.Invited));
        var raced = false;
        return Intercept<IOrganizationMembershipStore>.Around(_members, (method, _, call) =>
        {
            var result = call();
            if (method.Name == read && !raced)
            {
                raced = true;
                var task = race switch
                {
                    "suspend" => _members.UpsertAsync(Row(MembershipStatus.Suspended)),
                    "delete" => _members.DeleteAsync(OrgId, UserId),
                    _ => _members.UpsertAsync(Row(MembershipStatus.Suspended, linked: true)),
                };
                task.Wait();
            }
            return result;
        });
    }

    private async Task AssertTheRaceStoodAsync(string race)
    {
        var row = await _members.GetAsync(OrgId, UserId);
        if (race == "delete")
        {
            Assert.Null(row);
            return;
        }
        Assert.Equal(MembershipStatus.Suspended, row!.Status);
        if (race == "create")
            Assert.Equal("ext-1", row.Scim?.ExternalId);
    }

    [Theory]
    [InlineData("suspend")]
    [InlineData("delete")]
    [InlineData("create")]
    public async Task AConnectionSignIn_DoesNotUndoAWriteMadeSinceItsRead(string race)
    {
        var store = await RacingAsync(nameof(IOrganizationMembershipStore.GetAsync), race);

        await FederatedOrganizationBinding.BindAsync(store, OrgId, UserId, "connection", NullLogger.Instance);

        await AssertTheRaceStoodAsync(race);
    }

    [Theory]
    [InlineData("suspend")]
    [InlineData("delete")]
    [InlineData("create")]
    public async Task AnAutoJoin_DoesNotUndoAWriteMadeSinceItsRead(string race)
    {
        var orgs = new WritableOrganizationStore();
        await orgs.UpsertAsync(new Organization
        {
            Id = OrgId,
            Slug = "acme",
            DisplayName = "Acme",
            AllowAutoMembership = true,
            RequireMembershipForTokens = true,
            Domains = [new OrganizationDomain { Domain = "acme.com", VerificationToken = "tok", VerifiedAt = DateTimeOffset.UtcNow }],
        });
        var store = await RacingAsync(nameof(IOrganizationMembershipStore.GetAsync), race);
        var selector = new OrganizationSelector(orgs, store, NullLogger<OrganizationSelector>.Instance);
        var user = new AuthUser { Id = UserId, Email = "jane@acme.com", NormalizedEmail = "JANE@ACME.COM", EmailConfirmed = true, IsActive = true };
        var client = new OAuthClient { ClientId = "client-1", ClientName = "Client One" };

        await Assert.ThrowsAsync<OrganizationAccessDeniedException>(() => selector.SelectAsync(user, client, "acme"));

        await AssertTheRaceStoodAsync(race);
    }

    [Theory]
    [InlineData("suspend")]
    [InlineData("delete")]
    public async Task AnInviteActivation_DoesNotUndoAWriteMadeSinceItsRead(string race)
    {
        var store = await RacingAsync(nameof(IOrganizationMembershipStore.ListByUserAsync), race);
        var audit = new RecordingAuditLogger();
        var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton<IAuditLogger>(audit)
            .BuildServiceProvider();
        var hook = new OrganizationInviteActivationHook(new HttpContextAccessor(),
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<OrganizationInviteActivationHook>.Instance);

        await hook.OnEmailConfirmedAsync(UserId, "jane@acme.com");

        await AssertTheRaceStoodAsync(race);
        Assert.Empty(audit.Entries);
    }
}
