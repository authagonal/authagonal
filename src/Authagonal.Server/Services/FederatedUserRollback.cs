using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol.Services;

namespace Authagonal.Server.Services;

/// <summary>
/// Takes back a user that a federated sign-in created and then could not link to the upstream identity, so
/// a failed first sign-in does not leave an account nobody can reach through that connection. A link that
/// landed although its write failed keeps the user, who can be reached and may already have been signed in.
/// A removed user takes with them what provisioning or the created hook attached to their id, grants included.
/// </summary>
internal static class FederatedUserRollback
{
    /// <summary>
    /// Best effort: every step runs and a failed one is logged, so the caller's own error is the one that
    /// surfaces. Call only for a user the current request created. Not cancellable, because the usual
    /// cancellation here is the browser going away.
    /// </summary>
    public static async Task RunAsync(
        AuthUser user, ExternalLoginInfo login, string createdVia,
        IUserStore userStore, IProvisioningOrchestrator provisioning, IEnumerable<IAuthHook> authHooks,
        IServiceProvider services, ILogger logger)
    {
        var none = CancellationToken.None;

        async Task StepAsync(string step, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not {Step} while rolling back {CreatedVia} user {UserId}", step, createdVia, user.Id);
            }
        }

        var (provider, providerKey) = (login.Provider, login.ProviderKey);

        // A forward row naming this user is one another sign-in can already have followed, so the user is no
        // longer this request's alone to remove. A lookup that fails shows no such thing, and the removal goes on.
        var landed = false;
        await StepAsync("look up the login link", async () =>
            landed = (await userStore.FindLoginAsync(provider, providerKey, none))?.UserId == user.Id);
        if (landed)
        {
            // The row the user's own links are listed from may be the one that was not written.
            await StepAsync("finish the login link", () => userStore.AddLoginAsync(login, none));
            return;
        }

        // The link may be half written. Only a row that points at this user is this request's to remove.
        await StepAsync("remove the login link", async () =>
        {
            if ((await userStore.FindLoginAsync(provider, providerKey, none))?.UserId == user.Id)
                await userStore.RemoveLoginAsync(user.Id, provider, providerKey, none);
        });
        await StepAsync("deprovision", () => provisioning.DeprovisionAllAsync(user.Id, none));
        // Its own step, so a purge that fails does not leave the unreachable account behind as well.
        await StepAsync("purge the account's artefacts", () => AccountArtefactPurge.PurgeAsync(
            user.Id, services.GetService<IMfaStore>(), services.GetService<IScimGroupStore>(),
            services.GetService<IOrganizationMembershipStore>(), none));
        await StepAsync("revoke the user's grants", () => GrantRevocation.RevokeAllSubjectGrantsAsync(
            services.GetRequiredService<IGrantStore>(), services.GetService<IRevokedTokenStore>(), user.Id, logger, none));
        await StepAsync("delete the user", () => userStore.DeleteAsync(user.Id, none));
        await StepAsync("run the deletion hooks", () => authHooks.RunOnUserDeletedAsync(user.Id, user.Email, createdVia, none));
    }
}
