using Authagonal.Core.Models;

namespace Authagonal.Core.Services;

/// <summary>
/// Orchestrates user provisioning into downstream apps using TCC (Try-Confirm-Cancel).
/// </summary>
public interface IProvisioningOrchestrator
{
    /// <summary>
    /// Ensures the user is provisioned into all required apps.
    /// Apps the user is already provisioned into are skipped.
    /// Throws <see cref="ProvisioningException"/> if any app rejects or a callback fails.
    /// </summary>
    Task ProvisionAsync(AuthUser user, IReadOnlyList<string> requiredAppIds, CancellationToken ct = default);

    /// <summary>
    /// Provisions the user into all apps discovered from the registered <see cref="IProvisioningAppProvider"/>.
    /// </summary>
    Task ProvisionAsync(AuthUser user, CancellationToken ct = default);

    /// <summary>
    /// Re-runs the Try/Confirm cycle for every discovered app even if the user is already provisioned
    /// into it. Use when the user's relationship to the downstream materially CHANGES and the app must
    /// react again — e.g. a passwordless-account claim (guest → standard-user upgrade), where the
    /// original provisioning was a lightweight adoption and the claim now carries real signup context
    /// (organization name, etc.). A plain re-login must NOT use this (that's <see cref="ProvisionAsync(AuthUser, CancellationToken)"/>,
    /// which skips already-provisioned apps). Throws <see cref="ProvisioningException"/> if any app rejects.
    /// </summary>
    /// <remarks>
    /// Defaults to a no-op so adding this method doesn't source-break external implementors — a consumer
    /// that predates it keeps compiling and simply won't reprovision on upgrade until it overrides this.
    /// The shipped <c>TccProvisioningOrchestrator</c> overrides it.
    /// </remarks>
    Task ReprovisionAsync(AuthUser user, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Admits the user to an organisation: asks every discovered app whether they have a place for them there, even
    /// where the user is already provisioned into it, and runs <paramref name="commit"/>, which writes the
    /// membership, once all of them have agreed. Use it when somebody is added to an organisation or let back in.
    /// </summary>
    /// <param name="user">The person. Their own <see cref="AuthUser.OrganizationId"/> may name another organisation, or none.</param>
    /// <param name="organizationId">The organisation they are being admitted to, which is what the apps are asked about.</param>
    /// <param name="commit">
    /// Writes the admission. It runs last, so when it returns the person is in, and once at most: never when an app
    /// refused or failed. If it fails part way it puts back what it wrote before it throws, because nobody else
    /// knows what that was. What it throws comes out of this method as it was thrown.
    /// </param>
    /// <exception cref="ProvisioningException">
    /// An app refused (<see cref="ProvisioningException.Refused"/>), or one could not be asked. Nobody was admitted.
    /// </exception>
    /// <remarks>
    /// Defaults to <see cref="ReprovisionAsync"/> and then <paramref name="commit"/>, so an implementation that
    /// predates it keeps compiling. That tells the apps nothing of <paramref name="organizationId"/>, and leaves
    /// them holding a place for somebody when <paramref name="commit"/> fails: an implementation that counts places
    /// overrides it, as the shipped <c>TccProvisioningOrchestrator</c> does.
    /// </remarks>
    async Task ProvisionOrganizationMemberAsync(
        AuthUser user, string organizationId, Func<CancellationToken, Task> commit, CancellationToken ct = default)
    {
        await ReprovisionAsync(user, ct).ConfigureAwait(false);
        await commit(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deprovisions a user from all apps they are provisioned into.
    /// Best-effort: logs failures but does not throw.
    /// </summary>
    Task DeprovisionAllAsync(string userId, CancellationToken ct = default);

    /// <summary>
    /// Deletes from every app it has a record for a user who is being removed because it was never let in, and
    /// leaves owed each DELETE that is not done. Call it before the provision records are removed.
    /// </summary>
    Task AbandonAllAsync(string userId, CancellationToken ct = default) => DeprovisionAllAsync(userId, ct);
}

public sealed class ProvisioningException : Exception
{
    public string AppId { get; }
    public string? Reason { get; }

    /// <summary>
    /// True when the app answered, and its answer was no: <see cref="Reason"/> is then what it said, and asking again
    /// gets the same answer until something changes there. False for every other failure (the app could not be
    /// reached, timed out or answered with an error, or something here failed), which may pass by itself.
    /// </summary>
    public bool Refused { get; init; }

    public ProvisioningException(string appId, string? reason)
        : base($"Provisioning failed for app '{appId}': {reason ?? "unknown error"}")
    {
        AppId = appId;
        Reason = reason;
    }

    public ProvisioningException(string appId, string? reason, Exception inner)
        : base($"Provisioning failed for app '{appId}': {reason ?? "unknown error"}", inner)
    {
        AppId = appId;
        Reason = reason;
    }
}
