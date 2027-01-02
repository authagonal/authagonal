using System.Security.Cryptography;
using System.Text;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// Inviting someone by email, and sending the invite again, as operations rather than HTTP handlers, so
/// the library's admin endpoints and any host surface doing the same job (a portal route, a tool) run the
/// same code and write the same audit rows.
/// </summary>
/// <remarks>
/// <para>
/// The invite link redeems a <c>password_reset</c> grant at the existing <c>/api/auth/reset-password</c>,
/// which sets the password, confirms the address and fires <see cref="IAuthHook.OnEmailConfirmedAsync"/>;
/// <see cref="OrganizationInviteActivationHook"/> turns the invitee's <c>invited</c> memberships active
/// there. There is no second redeem route.
/// </para>
/// <para>
/// Where the link points is the host's to decide through <see cref="IInviteLinkBuilder"/>. Rate limiting
/// resend and deciding who may invite into an organisation are likewise the host's policy and live in the
/// host's own surface.
/// </para>
/// </remarks>
public sealed class UserInviteOperations(
    IUserStore userStore,
    IOrganizationStore orgStore,
    IOrganizationMembershipStore membershipStore,
    IGrantStore grantStore,
    PasswordHasher passwordHasher,
    IEmailService emailService,
    IInviteLinkBuilder linkBuilder,
    IEnumerable<IAuthHook> hooks,
    IAuditLogger audit,
    IConfiguration configuration,
    ILogger<UserInviteOperations> logger,
    IMfaStore mfaStore,
    ISsoDomainStore ssoDomainStore,
    SignInRuleService signInRules,
    IRevokedTokenStore? revokedTokenStore = null)
{
    /// <summary>How long an invite link stays redeemable. An invite can sit in an inbox, so it is longer than a reset.</summary>
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// The custom attribute on an account naming the address it was last confirmed for, or that a provider trusted for
    /// it signed its holder in with; an invitation at that address counts as accepted. It holds
    /// <see cref="PasswordResetTokens.AddressHash"/> of the address, so it says nothing of one the account moves to,
    /// and counts again if the account moves back. It is written when an address is confirmed (by a mailed link, a
    /// verification token or an administrator), at a sign-in through a trusted provider, and by a write that takes a
    /// confirmed address or the confirmation away. Changing a membership says nothing of the address and writes
    /// nothing. This server's own note: no self-service caller may set it and no app is sent it.
    /// </summary>
    internal const string ConfirmedByLinkAttribute = OwnMarks.Record + "address_confirmed_by_link";

    /// <summary>
    /// Records <paramref name="address"/> on <paramref name="user"/> as the one the account was confirmed for, or signed
    /// in to through a trusted provider. Returns whether the account changed and is to be saved; an account with no room
    /// for the record is left as it was, and so is one whose address nobody has proven since a directory moved it.
    /// </summary>
    internal static bool NoteAccepted(AuthUser user, string address, ILogger logger) =>
        !MovedAddress.IsMarked(user)
        && !IsAcceptedFor(user, address)
        && OwnMarks.TryAdd(user, ConfirmedByLinkAttribute, PasswordResetTokens.AddressHash(address), logger);

    /// <summary>Whether the account has room for a record of an acceptance of the address it has now.</summary>
    internal static bool HasRoomToNoteAccepted(AuthUser user, ILogger logger) =>
        OwnMarks.Fits(user, ConfirmedByLinkAttribute, PasswordResetTokens.AddressHash(user.Email), logger);

    /// <summary>
    /// Whether the account records an acceptance for the address it has now. One from before a directory moved the
    /// account does not count while nobody has proven the address since (<see cref="MovedAddress"/>).
    /// </summary>
    internal static bool HasAccepted(AuthUser user) => !MovedAddress.IsMarked(user) && IsAcceptedFor(user, user.Email);

    private static bool IsAcceptedFor(AuthUser user, string address) =>
        user.CustomAttributes.TryGetValue(ConfirmedByLinkAttribute, out var held)
        && string.Equals(held, PasswordResetTokens.AddressHash(address), StringComparison.Ordinal);

    /// <summary>
    /// Invites someone by email. The account exists immediately but cannot be signed into: an unguessable
    /// password hash that is never sent anywhere, plus an unconfirmed address, mean the only way in is the
    /// single-use setup link.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With <paramref name="organizationId"/>, the invite is INTO that organisation: the account is created
    /// with an <see cref="MembershipStatus.Invited"/> membership carrying <paramref name="organizationRoles"/>,
    /// and the email wears the organisation's branding and names it. The activation hook promotes the
    /// membership to active when the invitee sets their password.
    /// </para>
    /// <para>
    /// Everything about the organisation is checked BEFORE the account is created: a refused organisation
    /// must not leave a stray pending user behind. New accounts only: an existing user is a 409, and joins
    /// an organisation through its members instead.
    /// </para>
    /// </remarks>
    public async Task<OperationResult<InvitedUser>> InviteAsync(
        string? email, string? firstName, string? lastName, string? locale,
        string? inviterLocale, string actor, CancellationToken ct,
        string? organizationId = null, List<string>? organizationRoles = null)
    {
        if (string.IsNullOrWhiteSpace(email))
            return OperationResult<InvitedUser>.Invalid("email_required");

        // The address becomes a storage key, so a value the storage service would reject is refused here
        // rather than after the account is half written; the library's other creation paths do the same.
        if (!StorageKeySafety.IsPlausibleEmail(email))
            return OperationResult<InvitedUser>.Invalid("invalid_email", "email must be a valid email address", ["email"]);

        Organization? organization = null;
        if (!string.IsNullOrWhiteSpace(organizationId))
        {
            organization = await orgStore.GetAsync(organizationId.Trim(), ct);
            if (organization is null)
                return OperationResult<InvitedUser>.NotFound("organization_not_found");
            if ((organizationRoles ?? []).Any(ReservedRolePrefixes.IsReserved))
                return OperationResult<InvitedUser>.Invalid("invalid_role",
                    "Organisation roles cannot carry a reserved prefix. Use a role name of your own.");
        }

        var existing = await userStore.FindByEmailAsync(email, ct);
        if (existing is not null)
            return OperationResult<InvitedUser>.Conflict("user_already_exists");

        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString(),
            Email = email.ToLowerInvariant(),
            NormalizedEmail = email.ToUpperInvariant(),
            PasswordHash = UnguessablePasswordHash(),
            FirstName = firstName,
            LastName = lastName,
            Locale = Locales.Normalize(locale),
            EmailConfirmed = false,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await userStore.CreateAsync(user, ct);

        // Before the hooks and the email, so the invite a user receives never names an organisation they
        // are not yet a member of.
        if (organization is not null)
        {
            var invitedAt = DateTimeOffset.UtcNow;
            var membership = new OrganizationMembership
            {
                OrganizationId = organization.Id,
                UserId = user.Id,
                Roles = organizationRoles ?? [],
                Status = MembershipStatus.Invited,
                // The audit actor, so the row keeps who invited this person through acceptance and any
                // later suspension. "unknown" is the actor's absence, not a person.
                InvitedByUserId = actor == "unknown" ? null : actor,
                InvitedAt = invitedAt,
                CreatedAt = invitedAt,
            };
            await membershipStore.UpsertAsync(membership, ct);
            if (await OrganizationOperations.TakeBackIfDeletedAsync(orgStore, userStore, membershipStore, membership, logger))
            {
                // A refused organisation must not leave a stray pending user behind.
                await userStore.DeleteAsync(user.Id, CancellationToken.None);
                return OperationResult<InvitedUser>.NotFound("organization_not_found");
            }
            await audit.LogAsync(new AuditEntry(actor, "organization.member.invited", "organization", organization.Id,
                $"user={user.Id}", OrganizationId: organization.Id), ct);
        }

        var token = await MintSetupGrantAsync(user, ct);

        foreach (var hook in hooks)
        {
            try { await hook.OnUserCreatedAsync(user.Id, user.Email, "admin", ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "OnUserCreated hook failed for {UserId}", user.Id);
            }
        }

        // Best-effort send: the pending user and the grant already exist, so a transient mail failure does
        // not lose the invite, it can be resent. This is the opposite choice from resend below, where
        // sending the mail IS the whole action.
        try
        {
            await emailService.SendUserInviteEmailAsync(
                user.Email, TenantName, await linkBuilder.BuildAcceptUrlAsync(token, organization, ct),
                inviterLocale, ct, organization);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to send invite email for {UserId}", user.Id);
        }

        // The entity id already carries the user id; the address is masked in detail so an audit dump
        // exposes no identity (domain kept for at-a-glance context).
        await audit.LogAsync(actor, "user.invited", "user", user.Id, MaskEmail(user.Email), ct);

        return OperationResult<InvitedUser>.Ok(new InvitedUser(user.Id, user.Email));
    }

    /// <summary>
    /// Resends a pending invite, minting a fresh setup grant. Only while the invite is still pending:
    /// once accepted, password reset is the right path instead.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A mail failure IS an error here, unlike the initial invite, because sending the message is the
    /// entire point of the action and silently succeeding would tell the operator the opposite.
    /// </para>
    /// <para>
    /// An account whose address was never confirmed may hold sign-in methods somebody else set up, having
    /// registered the address first. Unless an invitation had already been accepted at its address, they are removed,
    /// with its second factors, sessions and grants, before the link is sent. Somebody who accepts while that runs
    /// makes the answer <c>already_accepted</c>, with no mail. A password set by following a mailed link is kept.
    /// A sign-in through a trusted connection that completes after the password was cleared and before the external
    /// sign-in links were removed is left with neither; sending the invitation again then mails a link and removes
    /// nothing.
    /// </para>
    /// <para>
    /// So is an account whose address a directory changed, confirmed or not, until somebody proves the new address:
    /// what it accepted before does not count. The link then opens it to whoever has the new address. Where no password
    /// can sign in at that address (<see cref="MovedAddress.PasswordCanSignInAsync"/>) the link would open nothing, so
    /// the answer is <c>address_confirmation_required</c> and nothing is removed: an administrator confirms the address.
    /// </para>
    /// <para>
    /// The answer is the same for any account whose address an organisation's sign-in rule governs and leaves password
    /// out of: the link sets a password, and setting one is refused there.
    /// </para>
    /// </remarks>
    public async Task<OperationResult<SentResult>> ResendInviteAsync(
        string userId, string? inviterLocale, string actor, CancellationToken ct)
    {
        var user = await userStore.GetAsync(userId, ct);
        if (user is null)
            return OperationResult<SentResult>.NotFound("user_not_found");
        if (user.EmailConfirmed && !MovedAddress.IsMarked(user))
            return OperationResult<SentResult>.Invalid("already_accepted");

        if (MovedAddress.IsMarked(user)
            && !await MovedAddress.PasswordCanSignInAsync(user.Email, ssoDomainStore, signInRules, ct))
        {
            return OperationResult<SentResult>.Conflict("address_confirmation_required",
                "The address of this account has changed, and no password can sign in at the new one, so an invitation "
                + "would take away what the account signs in with and give nothing back. Confirm the address instead: "
                + "PUT /api/v1/profile with emailConfirmed: true and the new address as email.");
        }

        // Any account: setting a password through the link is refused under such a rule.
        var passwordRule = await signInRules.EvaluateAsync(user.Email, OrganizationSignInRules.Password, ct: ct);
        if (!passwordRule.IsAllowed)
        {
            var companySignIn = passwordRule.AllowedMethods.Any(m => m.Type is SignInMethodOption.Oidc or SignInMethodOption.Saml);
            return OperationResult<SentResult>.Conflict("address_confirmation_required",
                "The sign-in rule for this account's address leaves out password, so the invitation link would be "
                + "refused. Nothing was removed and no mail was sent. "
                + (companySignIn
                    ? "The person can sign in through the organization instead, where its connection may open this "
                        + "account: it lists the address's domain, or links accounts by address. "
                    : "")
                + "Confirming the address (PUT /api/v1/profile with emailConfirmed: true) mails nothing: after it a "
                + "resend answers already_accepted.");
        }

        if (!HasAccepted(user))
        {
            if (await RemoveEarlierSignInMethodsAsync(user.Id, ct) is not { } reset)
                return OperationResult<SentResult>.Invalid("already_accepted");
            user = reset;
        }

        var token = await MintSetupGrantAsync(user, ct);
        var organization = await PendingInviteOrganizationAsync(user.Id, ct);

        try
        {
            await emailService.SendUserInviteEmailAsync(
                user.Email, TenantName, await linkBuilder.BuildAcceptUrlAsync(token, organization, ct),
                inviterLocale, ct, organization);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to resend invite email for {UserId}", user.Id);
            return OperationResult<SentResult>.Failed("invite_email_failed");
        }

        await audit.LogAsync(new AuditEntry(actor, "user.invite_resent", "user", user.Id, MaskEmail(user.Email),
            OrganizationId: organization?.Id), ct);

        return OperationResult<SentResult>.Ok(new SentResult(true));
    }

    /// <summary>
    /// The account as a new invitation leaves one: nothing but the link about to be sent opens it. Null where its
    /// person accepted in the meantime; nothing more is removed or set then.
    /// </summary>
    private async Task<AuthUser?> RemoveEarlierSignInMethodsAsync(string userId, CancellationToken ct)
    {
        var accepted = false;
        try
        {
            await FederatedAdoptionReset.RemoveEarlierSignInMethodsAsync(
                userId, userStore, mfaStore, grantStore, revokedTokenStore, logger, keepMailedPasswordLinks: true,
                stillCalledFor: stored => !(accepted = IsAccepted(stored)), ct);
        }
        catch (InvalidOperationException) when (accepted)
        {
            return null;
        }

        // An account with no password at all is taken for one that signs in elsewhere, and is sent no reset link.
        var unguessable = UnguessablePasswordHash();
        var (outcome, user) = await AccountWrite.ApplyAsync(userStore, userId, stored =>
        {
            if (IsAccepted(stored))
                return Task.FromResult(false);
            stored.PasswordHash = unguessable;
            PasswordlessClaim.Forget(stored);
            stored.UpdatedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(true);
        }, ct);
        if (outcome == AccountWriteOutcome.Declined)
            return null;
        return user ?? throw new InvalidOperationException($"User {userId} could not be written while being invited again: {outcome}");
    }

    // A mailed link confirms the address; a sign-in through a trusted connection only records it. Neither says
    // anything of an address a directory has moved the account to since.
    private static bool IsAccepted(AuthUser account) =>
        !MovedAddress.IsMarked(account) && (account.EmailConfirmed || HasAccepted(account));

    private string UnguessablePasswordHash() =>
        passwordHasher.HashPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    /// <summary>
    /// The name the invite copy gives for the thing invited to when no organisation is named: the
    /// configured sender name (<c>Email:SenderName</c>), else <c>Authagonal</c>.
    /// </summary>
    private string TenantName =>
        string.IsNullOrWhiteSpace(configuration["Email:SenderName"]) ? "Authagonal" : configuration["Email:SenderName"]!;

    /// <summary>
    /// The organisation a resent invite is for: the one the user holds an invited membership of, when
    /// there is exactly one. Several (an operator added more by hand) cannot pick one honestly, so the
    /// resend falls back to the plain invite.
    /// </summary>
    private async Task<Organization?> PendingInviteOrganizationAsync(string userId, CancellationToken ct)
    {
        var invited = (await membershipStore.ListByUserAsync(userId, ct))
            .Where(m => m.Status == MembershipStatus.Invited)
            .ToList();
        return invited.Count == 1 ? await orgStore.GetAsync(invited[0].OrganizationId, ct) : null;
    }

    /// <summary>
    /// Mints the single-use password-setup grant an invite link redeems. It is the same "password_reset"
    /// grant the reset page uses, with a longer 7-day expiry because an invite can sit in an inbox.
    /// </summary>
    private async Task<string> MintSetupGrantAsync(AuthUser user, CancellationToken ct)
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

        var now = DateTimeOffset.UtcNow;
        await grantStore.StoreAsync(new PersistedGrant
        {
            Key = tokenHash,
            Type = "password_reset",
            SubjectId = user.Id,
            ClientId = "auth",
            Data = user.Id,
            CreatedAt = now,
            ExpiresAt = now.Add(InviteLifetime),
            SentToHash = PasswordResetTokens.AddressHash(user.Email),
        }, ct);

        return token;
    }

    /// <summary><c>***@domain</c>: the local part dropped, the domain kept.</summary>
    internal static string MaskEmail(string email)
    {
        var at = email.LastIndexOf('@');
        return at < 0 ? "***" : $"***{email[at..]}";
    }
}
