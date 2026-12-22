using Authagonal.Core.Models;
using Authagonal.Core.Services;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// What the five user-creating callers' tests share: a provisioning that refuses after leaving a provision
/// record behind, and the check that a rolled-back user is in no store.
/// </summary>
public static class ProvisioningRollbackAsserts
{
    /// <summary>
    /// Provisioning that writes a provision record for the user and then refuses, as an app whose Try
    /// refuses after another app already took the user does. Assign to <see cref="TestProvisioningOrchestrator.OnProvision"/>.
    /// </summary>
    public static void RefuseAfterARecord(this AuthagonalTestFactory factory)
        => factory.Provisioning.OnProvision = async user =>
        {
            await factory.UserProvisionStore.StoreAsync(new UserProvision
            {
                UserId = user.Id,
                AppId = "app1",
                ProvisionedAt = DateTimeOffset.UtcNow,
            });
            throw new ProvisioningException("app2", "Try refused");
        };

    /// <summary>Provisioning that succeeds, so the same request sent again can create the user.</summary>
    public static void ProvisionSuccessfully(this AuthagonalTestFactory factory)
        => factory.Provisioning.OnProvision = null;

    /// <summary>
    /// The user the failed create made is in no store: not by id, not by email, with no provision record,
    /// and (when the create carried one) no SCIM external id still held for it.
    /// </summary>
    public static async Task AssertUserInNoPlaceAsync(
        this AuthagonalTestFactory factory, string userId, string email,
        string? scimClientId = null, string? externalId = null)
    {
        Assert.Null(await factory.UserStore.GetAsync(userId));
        Assert.False(await factory.UserStore.ExistsAsync(userId));
        Assert.Null(await factory.UserStore.FindByEmailAsync(email));
        Assert.Empty(await factory.UserProvisionStore.GetByUserAsync(userId));
        if (scimClientId is not null && externalId is not null)
            Assert.Null(await factory.UserStore.FindByExternalIdAsync(scimClientId, externalId));
    }
}
