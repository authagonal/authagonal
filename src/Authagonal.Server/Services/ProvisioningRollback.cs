using System.Runtime.ExceptionServices;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// The one rollback every user-creating caller (register, admin create, SAML ACS, OIDC callback, SCIM POST)
/// runs when provisioning refuses the user it has just created, so the user ends up in no store and the same
/// request sent again succeeds.
/// </summary>
/// <remarks>
/// Removes, in this order: the user's provision records, the SCIM external-id index entry the create set (if
/// it set one), and the user. Every removal runs on <see cref="CancellationToken.None"/>, never the request's
/// token: the request has already failed, and a client that hangs up while this runs must not leave the user
/// half deleted. Removing something that is not there is not an error in any store. One removal failing does
/// not stop the others; once all have been tried the failures are thrown together, so the caller never
/// reports a rollback that did not happen.
///
/// The orchestrator's owed compensations (<see cref="IOwedCompensationStore"/>) are not touched: they are the
/// retrier's, they describe deletes still to be made from downstream apps, and they outlive the user.
/// </remarks>
public static class ProvisioningRollback
{
    public static async Task RollBackAsync(AuthUser user, IUserStore userStore, IUserProvisionStore? provisionStore)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(userStore);

        var failures = new List<Exception>();

        // A host that composes with AddAuthagonalCore and registers no provision store has written no provision
        // record, so there is nothing to remove; the store is resolved by the caller only when it exists.
        if (provisionStore is not null)
            await TryAsync(() => provisionStore.RemoveAllByUserAsync(user.Id, CancellationToken.None), failures);

        // The SCIM create indexes the external id under the client that made it, and that is the one place
        // either is set; a user from any other create has neither and nothing to remove.
        if (!string.IsNullOrEmpty(user.ExternalId) && !string.IsNullOrEmpty(user.ScimProvisionedByClientId))
        {
            await TryAsync(
                () => userStore.RemoveExternalIdAsync(user.Id, user.ScimProvisionedByClientId, user.ExternalId, CancellationToken.None),
                failures);
        }

        await TryAsync(() => userStore.DeleteAsync(user.Id, CancellationToken.None), failures);

        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1)
            throw new AggregateException($"Rolling back user {user.Id} after a provisioning failure left {failures.Count} removals undone.", failures);
    }

    private static async Task TryAsync(Func<Task> removal, List<Exception> failures)
    {
        try
        {
            await removal();
        }
        catch (Exception ex)
        {
            failures.Add(ex);
        }
    }
}
