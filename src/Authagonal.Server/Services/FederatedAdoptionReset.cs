using System.Security.Cryptography;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Protocol.Services;
using Authagonal.Server.Endpoints;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// The account could not be written while it was being adopted, so nothing is to be linked to it. A sign-in sends
/// the browser back on <see cref="Outcome"/>; other callers take it as any <see cref="InvalidOperationException"/>.
/// </summary>
internal sealed class AdoptionNotWrittenException(string message, AccountWriteOutcome outcome)
    : InvalidOperationException(message)
{
    public AccountWriteOutcome Outcome { get; } = outcome;
}

/// <summary>
/// What adopting an account by email does when that account never confirmed the address: whatever could sign in
/// to it before stops working. Shared by the SAML ACS, the OIDC callback and an organisation directory's create.
/// </summary>
/// <remarks>
/// An account with a confirmed address is not passed here and keeps everything, unless a directory changed that
/// address and nobody has proven the new one (<see cref="MovedAddress"/>). Adoption does not confirm the
/// address, so the account remembers that this has been done (<see cref="Attribute"/>), and what it holds
/// afterwards is not removed by the next connection to adopt it.
/// </remarks>
public static class FederatedAdoptionReset
{
    /// <summary>
    /// The custom attribute in which an account remembers that its address has been dealt with: the scope, a
    /// <c>|</c>, and the normalised address, so that it says nothing of an address the account moves to. The scope
    /// is <c>trusted</c> (adopted by a connection trusted for the address), <c>organization:{id}</c> (adopted by
    /// that organisation's connection or directory at a domain it has not verified, or whose claim has lapsed, which
    /// spares it from that organisation's only) or <c>created</c> (made by a connection that belongs to no organisation
    /// and vouches for the address).
    /// </summary>
    internal const string Attribute = OwnMarks.Record + "federated_adoption";

    private const string Trusted = "trusted";
    private const string Created = "created";

    /// <summary>
    /// Whether adopting <paramref name="account"/> for <paramref name="organizationId"/> (null for a connection
    /// that belongs to no organisation) leaves its sign-in methods as they are.
    /// </summary>
    internal static bool IsSpared(AuthUser account, string? organizationId) =>
        // What was remembered of an address before a directory moved the account back to it says nothing of who has
        // it now.
        !MovedAddress.IsMarked(account)
        && (Remembers(account, Trusted)
            // Never had a local password, set or staged: nobody prepared it.
            || (Remembers(account, Created)
                && string.IsNullOrEmpty(account.PasswordHash)
                && string.IsNullOrEmpty(account.PendingPasswordHash)
                && string.IsNullOrEmpty(account.PendingClaimJson))
            || (!string.IsNullOrWhiteSpace(organizationId) && Remembers(account, OrganizationScope(organizationId))));

    /// <summary>
    /// Whether a first sign-in that adopts the account by its address starts the account's sign-in methods afresh:
    /// nobody has confirmed the address, or not since a directory moved the account to it.
    /// </summary>
    internal static bool StartsAfresh(AuthUser account) => !account.EmailConfirmed || MovedAddress.IsMarked(account);

    /// <summary>
    /// Notes on an account that a connection belonging to no organisation, and vouching for the address, is about to
    /// create.
    /// </summary>
    internal static void RememberCreated(AuthUser account, ILogger logger)
    {
        account.CustomAttributesRoom ??= OwnMarks.RoomBeforeItIsRead;
        Remember(account, Created, logger);
    }

    /// <summary>
    /// Removes the earlier sign-in methods of an account being adopted whose address nobody has proven, unless it
    /// remembers that there is nothing to remove, and has it remember this adoption. Returns the account as it now
    /// stands.
    /// </summary>
    /// <param name="trusted">The connection, or directory, is trusted for the account's address.</param>
    /// <param name="organizationId">The organisation it belongs to, or null.</param>
    /// <param name="provesAddress">A person has signed in asserting the address, so one a directory moved the account
    /// to is proven. A directory's own request proves nothing of it.</param>
    internal static async Task<AuthUser> AdoptAsync(
        AuthUser account,
        bool trusted,
        string? organizationId,
        IUserStore userStore,
        IMfaStore mfaStore,
        IGrantStore grantStore,
        IRevokedTokenStore? revokedTokenStore,
        ILogger logger,
        bool provesAddress,
        bool keepMailedPasswordLinks = false,
        CancellationToken ct = default)
    {
        if (IsSpared(account, organizationId))
        {
            if (!trusted || Remembers(account, Trusted))
                return account;
        }
        else
        {
            // Whether to clear is decided again on the account as read for that write: somebody who has confirmed
            // the address in the meantime keeps their password.
            await RemoveEarlierSignInMethodsAsync(
                account.Id, userStore, mfaStore, grantStore, revokedTokenStore, logger, keepMailedPasswordLinks,
                stored => !IsSpared(stored, organizationId)
                    && SameAddress(stored, account)
                    && (stored.IsActive || !account.IsActive)
                    && (StartsAfresh(stored) || !StartsAfresh(account)),
                ct);
        }

        // Written last: a removal that failed part way is not remembered, and runs again. So does one on an account
        // with no room for the record, at the next first-time link.
        var scope = trusted || string.IsNullOrWhiteSpace(organizationId) ? Trusted : OrganizationScope(organizationId);
        AuthUser? stored = null;
        var moved = false;
        var (outcome, _) = await AccountWrite.ApplyAsync(userStore, account.Id, user =>
        {
            stored = user;
            // The record says the address has been dealt with, which is not so of one the account has moved to.
            moved = !SameAddress(user, account);
            // The mark of a moved address goes only here, once everything from before the move has: until then the
            // account stays closed to it. It goes first, which also makes room for the record.
            var proven = !moved && provesAddress && MovedAddress.Clear(user);
            if (moved || !(Remember(user, scope, logger) | proven))
                return Task.FromResult(false);
            user.UpdatedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(true);
        }, ct);

        // Declined for want of room: the account goes on as read.
        if (outcome == AccountWriteOutcome.Declined && !moved)
            return stored!;
        ThrowUnlessWritten(outcome, account.Id);
        return await ReadAsync(userStore, account.Id, ct);
    }

    private static bool SameAddress(AuthUser a, AuthUser b) =>
        string.Equals(a.NormalizedEmail, b.NormalizedEmail, StringComparison.Ordinal);

    private static void ThrowUnlessWritten(AccountWriteOutcome outcome, string userId)
    {
        if (outcome == AccountWriteOutcome.NotFound)
            throw new UserNotFoundException(userId);
        if (outcome != AccountWriteOutcome.Written)
            throw new AdoptionNotWrittenException($"User {userId} could not be written while being adopted: {outcome}", outcome);
    }

    // Made again on the account as stored where another write got there first. It throws unless written, so that
    // nothing is linked to an account that still has what was to be removed.
    private static async Task WriteAsync(
        IUserStore userStore, string userId, Func<AuthUser, bool> change, CancellationToken ct)
    {
        var (outcome, _) = await AccountWrite.ApplyAsync(userStore, userId, user => Task.FromResult(change(user)), ct);
        ThrowUnlessWritten(outcome, userId);
    }

    private static string OrganizationScope(string organizationId) => "organization:" + organizationId;

    private static bool Remember(AuthUser account, string scope, ILogger logger) =>
        OwnMarks.TryAdd(account, Attribute, scope + "|" + account.NormalizedEmail, logger);

    private static bool Remembers(AuthUser account, string scope) =>
        account.CustomAttributes.TryGetValue(Attribute, out var held)
        && string.Equals(held, scope + "|" + account.NormalizedEmail, StringComparison.Ordinal);

    /// <summary>
    /// Removes the password (set or staged), MFA factors and recovery codes, external logins, sessions and
    /// refresh tokens of <paramref name="userId"/>, and returns the account as it now stands.
    /// </summary>
    /// <remarks>
    /// The stores offer no transaction across these, so the caller links the account only after this returns. A
    /// failure part way throws, leaves the account unadopted, and the next attempt runs the whole removal again.
    /// </remarks>
    public static Task<AuthUser> RemoveEarlierSignInMethodsAsync(
        string userId,
        IUserStore userStore,
        IMfaStore mfaStore,
        IGrantStore grantStore,
        IRevokedTokenStore? revokedTokenStore,
        ILogger logger,
        CancellationToken ct = default) =>
        RemoveEarlierSignInMethodsAsync(
            userId, userStore, mfaStore, grantStore, revokedTokenStore, logger, keepMailedPasswordLinks: false,
            stillCalledFor: null, ct);

    /// <param name="keepMailedPasswordLinks">
    /// Leaves the password links mailed to the address, an invitation's among them, redeemable. Where the account
    /// also holds a password token that a sign-in handed out instead, none is kept: the store removes grants by
    /// type, and that token is one of the earlier methods.
    /// </param>
    /// <param name="stillCalledFor">
    /// Judges the account as read for the first write. Where it answers false nothing is removed and this throws.
    /// Null removes whatever the account has become.
    /// </param>
    internal static async Task<AuthUser> RemoveEarlierSignInMethodsAsync(
        string userId,
        IUserStore userStore,
        IMfaStore? mfaStore,
        IGrantStore grantStore,
        IRevokedTokenStore? revokedTokenStore,
        ILogger logger,
        bool keepMailedPasswordLinks,
        Func<AuthUser, bool>? stillCalledFor,
        CancellationToken ct)
    {
        await WriteAsync(userStore, userId, user =>
        {
            if (stillCalledFor?.Invoke(user) == false)
                return false;
            user.PasswordHash = null;
            user.PendingPasswordHash = null;
            user.PendingClaimJson = null;
            user.SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            user.UpdatedAt = DateTimeOffset.UtcNow;
            return true;
        }, ct);

        foreach (var login in await userStore.GetLoginsAsync(userId, ct))
            await userStore.RemoveLoginAsync(userId, login.Provider, login.ProviderKey, ct);

        // The stamp again, now that the logins have gone: a session one of them opened since the write above ends here,
        // and with it goes what that session enrolled.
        await WriteAsync(userStore, userId, user =>
        {
            user.MfaEnabled = false;
            user.SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            user.UpdatedAt = DateTimeOffset.UtcNow;
            return true;
        }, ct);
        if (mfaStore is not null)
            await mfaStore.DeleteAllCredentialsAsync(userId, ct);

        if (keepMailedPasswordLinks)
            await RevokeAllButMailedPasswordLinksAsync(userId, grantStore, revokedTokenStore, logger, ct);
        else
            await GrantRevocation.RevokeAllSubjectGrantsAsync(grantStore, revokedTokenStore, userId, logger, ct);

        logger.LogWarning(
            "Removed the earlier sign-in methods of user {UserId}, whose address nobody had proven",
            userId);
        return await ReadAsync(userStore, userId, ct);
    }

    /// <summary>
    /// Removes the second factors once more, switches multi-factor off where none has been confirmed since, and
    /// replaces the security stamp. Not cancellable, as the caller has made a change that cannot be asked for again.
    /// </summary>
    internal static async Task RemoveSecondFactorsAsync(string userId, IUserStore userStore, IMfaStore mfaStore)
    {
        await mfaStore.DeleteAllCredentialsAsync(userId, CancellationToken.None);
        // Where this is not written, sign-in finds nothing to ask for and has the person enrol. The stamp is replaced
        // in any case: one of those factors may have signed somebody in without a password.
        await AccountWrite.ApplyAsync(userStore, userId, async user =>
        {
            if (user.MfaEnabled
                && !(await mfaStore.GetCredentialsAsync(userId, CancellationToken.None)).Any(MfaSetupEndpoints.IsConfirmed))
                user.MfaEnabled = false;
            user.SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            user.UpdatedAt = DateTimeOffset.UtcNow;
            return true;
        }, CancellationToken.None);
    }

    /// <summary>
    /// Ends the grants of <paramref name="userId"/>, and the access tokens they gave, but not the password links mailed
    /// to the address, an invitation's among them. Where the account also holds a password token that a sign-in handed
    /// out instead, those go too: the store removes grants by type.
    /// </summary>
    internal static async Task RevokeAllButMailedPasswordLinksAsync(
        string userId, IGrantStore grantStore, IRevokedTokenStore? revokedTokenStore, ILogger logger, CancellationToken ct)
    {
        var grants = await grantStore.GetBySubjectAsync(userId, ct);
        if (grants.Any(g => g.Type == PasswordResetTokens.GrantType && !PasswordResetTokens.Read(g.Data).Mailed))
        {
            await GrantRevocation.RevokeAllSubjectGrantsAsync(grantStore, revokedTokenStore, userId, logger, ct);
            return;
        }

        foreach (var grant in grants.Where(g => g.Type == PersistedGrantTypes.RefreshToken))
            await GrantRevocation.RevokeTrackedAccessTokensAsync(revokedTokenStore, grant, logger, ct);
        await grantStore.RemoveBySubjectAsync(userId,
            [.. grants.Select(g => g.Type).Union(PersistedGrantTypes.SessionBound).Where(t => t != PasswordResetTokens.GrantType)],
            ct: ct);
    }

    private static async Task<AuthUser> ReadAsync(IUserStore userStore, string userId, CancellationToken ct) =>
        await userStore.GetAsync(userId, ct)
        ?? throw new AdoptionNotWrittenException($"User {userId} disappeared while being adopted", AccountWriteOutcome.NotFound);
}
