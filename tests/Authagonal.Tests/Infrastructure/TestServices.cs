using Authagonal.Core.Models;
using Authagonal.Core.Services;

namespace Authagonal.Tests.Infrastructure;

public sealed class TestTenantContext(string issuer) : ITenantContext
{
    public string TenantId => "test";
    public string Issuer => issuer;

    /// <summary>
    /// Stands in for a multi-tenant host that pins an organisation per request (a custom domain, a
    /// per-organisation hostname). Null by default, which is what every single-tenant deployment
    /// reports and what keeps every pre-existing test on the tenant-wide path.
    /// </summary>
    public string? OrganizationId { get; set; }

    /// <summary>
    /// Whether <see cref="OrganizationId"/> is a pin the host insists on. False by default, which is
    /// what every pre-existing test (and every host that sets only <see cref="OrganizationId"/>) gets.
    /// </summary>
    public bool OrganizationIdIsAuthoritative { get; set; }

    /// <summary>Stands in for a control-plane tenant that lets an unconfirmed user sign in. True by default.</summary>
    public bool RequireConfirmedEmailForLogin { get; set; } = true;
}


/// <summary>
/// An <see cref="IEmailService"/> written before invitations existed: it implements only the original
/// members, so an invite reaches it through the default <c>SendUserInviteEmailAsync</c> and is recorded as a
/// password reset carrying the accept link.
/// </summary>
public sealed class TestEmailService : IEmailService
{
    public List<(string Email, string CallbackUrl, string Type)> SentEmails { get; } = [];

    /// <summary>When set, a password-reset send throws it, as a mail provider does when it is down.</summary>
    public Exception? FailPasswordResetWith { get; set; }

    public Task SendVerificationEmailAsync(string email, string callbackUrl, CancellationToken ct = default)
    {
        SentEmails.Add((email, callbackUrl, "verification"));
        return Task.CompletedTask;
    }

    public Task SendPasswordResetEmailAsync(string email, string callbackUrl, CancellationToken ct = default)
    {
        if (FailPasswordResetWith is not null) throw FailPasswordResetWith;
        SentEmails.Add((email, callbackUrl, "password_reset"));
        return Task.CompletedTask;
    }
}

/// <summary>
/// Scriptable client-credentials seam. Default: pass-through. Set <see cref="Handler"/> to force claims or
/// reject; every call is recorded so a test can assert what the endpoint forwarded.
/// </summary>
public sealed class TestClientCredentialsClaimsTransformer : Authagonal.Protocol.IClientCredentialsClaimsTransformer
{
    public List<(string ClientId, IReadOnlyList<string> Scopes, IReadOnlyDictionary<string, string> ExtraParameters)> Calls { get; } = [];

    public Func<OAuthClient, IReadOnlyList<string>, IReadOnlyDictionary<string, string>, Authagonal.Protocol.ClientCredentialsClaimsResult>? Handler { get; set; }

    public Task<Authagonal.Protocol.ClientCredentialsClaimsResult> TransformAsync(
        OAuthClient client,
        IReadOnlyList<string> grantedScopes,
        IReadOnlyDictionary<string, string> extraParameters,
        CancellationToken ct = default)
    {
        Calls.Add((client.ClientId, grantedScopes, extraParameters));
        return Task.FromResult(Handler?.Invoke(client, grantedScopes, extraParameters)
            ?? Authagonal.Protocol.ClientCredentialsClaimsResult.Allow());
    }
}

public sealed class TestAuthHook : IAuthHook
{
    public List<(string UserId, string Email, string Method)> Authentications { get; } = [];
    public List<(string UserId, string Email, string CreatedVia)> UserCreations { get; } = [];
    public List<(string Email, string Reason)> LoginFailures { get; } = [];
    public List<(string? SubjectId, string ClientId, string GrantType)> TokenIssuances { get; } = [];
    public List<(string UserId, string Email, string MfaMethod)> MfaVerifications { get; } = [];
    public List<(string UserId, string Email, string UpdatedVia)> UserUpdates { get; } = [];
    public List<(string UserId, string Email, string DeletedVia)> UserDeletions { get; } = [];

    /// <summary>Whether the last update was told on a token a caller hanging up would cancel.</summary>
    public bool UpdateCouldBeCancelled { get; private set; }

    /// <summary>Set to override MFA policy resolution. Null = return clientPolicy unchanged.</summary>
    public Func<string, string, MfaPolicy, string, MfaPolicy>? MfaPolicyOverride { get; set; }

    /// <summary>Set to act between a verified sign-in and the cookie being issued.</summary>
    public Func<string, Task>? Authenticated { get; set; }

    public Task OnUserAuthenticatedAsync(string userId, string email, string method, string? clientId = null, CancellationToken ct = default)
    {
        Authentications.Add((userId, email, method));
        return Authenticated?.Invoke(userId) ?? Task.CompletedTask;
    }

    public Task OnUserCreatedAsync(string userId, string email, string createdVia, CancellationToken ct = default)
    {
        UserCreations.Add((userId, email, createdVia));
        return Task.CompletedTask;
    }

    public Task OnLoginFailedAsync(string email, string reason, CancellationToken ct = default)
    {
        LoginFailures.Add((email, reason));
        return Task.CompletedTask;
    }

    public Task OnTokenIssuedAsync(string? subjectId, string clientId, string grantType, CancellationToken ct = default)
    {
        TokenIssuances.Add((subjectId, clientId, grantType));
        return Task.CompletedTask;
    }

    /// <summary>Every pre-mint gate invocation, in order — with the subject id, unlike
    /// <see cref="TokenIssuances"/>, which the token endpoint always calls with null.</summary>
    public List<TokenIssuanceContext> IssuanceGateCalls { get; } = [];

    /// <summary>
    /// Set to refuse an issuance: returning a non-null string throws it as the refusal reason, which
    /// the mint turns into <c>access_denied</c>. Returning null allows.
    /// </summary>
    public Func<TokenIssuanceContext, string?>? RefuseIssuance { get; set; }

    /// <summary>Set to refuse with a named OAuth error instead, which the mint passes through
    /// verbatim rather than flattening to access_denied.</summary>
    public (string Error, string Description)? ThrowProtocolError { get; set; }

    public Task OnTokenIssuingAsync(TokenIssuanceContext context, CancellationToken ct = default)
    {
        IssuanceGateCalls.Add(context);
        if (ThrowProtocolError is { } named)
            throw new Authagonal.Protocol.ProtocolTokenException(named.Error, named.Description);
        if (RefuseIssuance?.Invoke(context) is { } reason)
            throw new InvalidOperationException(reason);
        return Task.CompletedTask;
    }

    public Task<MfaPolicy> ResolveMfaPolicyAsync(string userId, string email, MfaPolicy clientPolicy, string clientId, CancellationToken ct = default)
    {
        var result = MfaPolicyOverride?.Invoke(userId, email, clientPolicy, clientId) ?? clientPolicy;
        return Task.FromResult(result);
    }

    public Task OnMfaVerifiedAsync(string userId, string email, string mfaMethod, CancellationToken ct = default)
    {
        MfaVerifications.Add((userId, email, mfaMethod));
        return Task.CompletedTask;
    }

    public Task OnUserUpdatedAsync(string userId, string email, string updatedVia, CancellationToken ct = default)
    {
        UserUpdates.Add((userId, email, updatedVia));
        UpdateCouldBeCancelled = ct.CanBeCanceled;
        return Task.CompletedTask;
    }

    public Task OnUserDeletedAsync(string userId, string email, string deletedVia, CancellationToken ct = default)
    {
        UserDeletions.Add((userId, email, deletedVia));
        return Task.CompletedTask;
    }
}

public sealed class TestProvisioningOrchestrator : IProvisioningOrchestrator
{
    /// <summary>Ids of the users provisioning ran for, so a test can prove it did NOT run.</summary>
    public List<string> Provisioned { get; } = [];

    /// <summary>
    /// Runs inside <see cref="ProvisionAsync(Core.Models.AuthUser, CancellationToken)"/>, after the user is
    /// recorded, so a test can make provisioning refuse the way a downstream app's Try does (throw a
    /// <see cref="ProvisioningException"/>), and leave what a half-run provisioning leaves behind (a provision
    /// record) for the caller's rollback to clear. Null, the default, provisions nothing and succeeds.
    /// </summary>
    public Func<Core.Models.AuthUser, Task>? OnProvision { get; set; }

    public async Task ProvisionAsync(Core.Models.AuthUser user, CancellationToken ct = default)
    {
        Provisioned.Add(user.Id);
        if (OnProvision is not null) await OnProvision(user);
    }

    public async Task ProvisionAsync(Core.Models.AuthUser user, IReadOnlyList<string> requiredAppIds, CancellationToken ct = default)
    {
        Provisioned.Add(user.Id);
        if (OnProvision is not null) await OnProvision(user);
    }

    /// <summary>
    /// Runs inside <see cref="ReprovisionAsync"/>, so a test can act while the round-trip is in flight.
    /// </summary>
    /// <remarks>
    /// The provisioning call is the window that matters on the claim path: it is a network call to a
    /// downstream app and takes seconds, and the handler re-reads the row afterwards precisely because
    /// anything may have happened to it meanwhile. Without a seam here no test can put anything in that
    /// window, which is why the rebase's own failure modes were unreachable from the suite.
    /// </remarks>
    public Func<Core.Models.AuthUser, Task>? DuringReprovision { get; set; }

    public Task ReprovisionAsync(Core.Models.AuthUser user, CancellationToken ct = default)
        => DuringReprovision?.Invoke(user) ?? Task.CompletedTask;

    /// <summary>The organisation each admission asked about, in order; the user is in <see cref="Provisioned"/> too.</summary>
    public List<string> AdmittedTo { get; } = [];

    /// <summary>Runs <see cref="OnProvision"/> where a downstream app would be asked, then the caller's write.</summary>
    public async Task ProvisionOrganizationMemberAsync(
        Core.Models.AuthUser user, string organizationId, Func<CancellationToken, Task> commit, CancellationToken ct = default)
    {
        AdmittedTo.Add(organizationId);
        await ProvisionAsync(user, ct);
        await commit(ct);
    }

    /// <summary>Ids of the users deprovisioning ran for.</summary>
    public List<string> Deprovisioned { get; } = [];

    public Task DeprovisionAllAsync(string userId, CancellationToken ct = default)
    {
        Deprovisioned.Add(userId);
        return Task.CompletedTask;
    }
}

/// <summary>Mutable token-exchange transformer double: tests set <see cref="OnTransform"/> to
/// inject binding claims / reject / reshape lifetimes; null (default) passes every exchange
/// through unchanged, mirroring <c>NullTokenExchangeSubjectTransformer</c>. Records every call.</summary>
public sealed class TestTokenExchangeSubjectTransformer : Authagonal.Protocol.ITokenExchangeSubjectTransformer
{
    /// <summary>Every call. <c>SubjectClientId</c> is the client that obtained the subject token,
    /// which is not the same as <c>ClientId</c> (the client performing the exchange).</summary>
    public List<(string SubjectId, string ClientId, IReadOnlyList<string> Scopes, IReadOnlyDictionary<string, string> ExtraParameters, string? SubjectClientId)> Calls { get; } = [];

    public Func<Authagonal.Protocol.OidcSubject, OAuthClient, IReadOnlyList<string>, IReadOnlyDictionary<string, string>, Authagonal.Protocol.OidcSubjectResult>? OnTransform { get; set; }

    public Task<Authagonal.Protocol.OidcSubjectResult> TransformAsync(
        Authagonal.Protocol.OidcSubject subject,
        OAuthClient client,
        IReadOnlyList<string> grantedScopes,
        IReadOnlyDictionary<string, string> extraParameters,
        Authagonal.Protocol.TokenExchangeContext context,
        CancellationToken ct = default)
    {
        Calls.Add((subject.SubjectId, client.ClientId, grantedScopes, extraParameters, context.SubjectClientId));
        var result = OnTransform?.Invoke(subject, client, grantedScopes, extraParameters)
            ?? Authagonal.Protocol.OidcSubjectResult.Allow(subject);
        return Task.FromResult(result);
    }
}

/// <summary>
/// Records every audit row an admin write produces, so a test can assert the write is attributable.
/// </summary>
/// <remarks>
/// The factory registers this in place of <c>NullAuditLogger</c> — which is what AddAuthagonal
/// TryAddSingletons — because the interesting property of an admin mutation is not only that it happened
/// but that the trail names who did it. Several of the highest-impact writes (SCIM token mint, SSO
/// connection create, role and scope edits) produced no row at all.
/// </remarks>
/// <summary>
/// An <see cref="Authagonal.Core.Services.ITxtResolver"/> that answers from a dictionary, so a test can
/// publish (or withhold, or break) the record an organisation domain verification looks for.
/// </summary>
public sealed class FakeTxtResolver : Authagonal.Core.Services.ITxtResolver
{
    private readonly Dictionary<string, List<string>> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Exception> _failures = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Queried { get; } = [];

    /// <summary>When set, every lookup throws it, as a resolver does on a network failure.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Sets the records at <paramref name="name"/>, which is answered from then on.</summary>
    public void Publish(string name, params string[] values)
    {
        _records[name] = [.. values];
        _failures.Remove(name);
    }

    /// <summary>Lookups of <paramref name="name"/> alone throw <paramref name="failure"/>.</summary>
    public void Fail(string name, Exception failure) => _failures[name] = failure;

    public Task<IReadOnlyList<string>> ResolveTxtAsync(string name, CancellationToken ct = default)
    {
        Queried.Add(name);
        if (Failure is not null) throw Failure;
        if (_failures.TryGetValue(name, out var failure)) throw failure;
        return Task.FromResult<IReadOnlyList<string>>(
            _records.TryGetValue(name, out var values) ? [.. values] : []);
    }
}

public sealed class RecordingAuditLogger : IAuditLogger
{
    public List<(string Actor, string Action, string EntityType, string? EntityId, string? Detail)> Entries { get; } = [];

    public Task LogAsync(string actor, string action, string entityType, string? entityId = null, string? detail = null, CancellationToken ct = default)
    {
        Entries.Add((actor, action, entityType, entityId, detail));
        return Task.CompletedTask;
    }

    /// <summary>Every row written through the AuditEntry member, with its organisation; each is also in <see cref="Entries"/>.</summary>
    public List<AuditEntry> EntryRows { get; } = [];

    public Task LogAsync(AuditEntry entry, CancellationToken ct = default)
    {
        EntryRows.Add(entry);
        return LogAsync(entry.Actor, entry.Action, entry.EntityType, entry.EntityId, entry.Detail, ct);
    }

    public bool Has(string action) => Entries.Any(e => e.Action == action);
}

/// <summary>
/// Captures every log record the host writes, so a test can assert what is NOT in the log.
/// </summary>
/// <remarks>
/// "This value must never reach the log" is a guard like any other, and the only way to hold it is to
/// read the log back. The SCIM bearer handler wrote the presented token's length and a hash prefix on
/// every request, successes included — a per-token fingerprint for anyone with log read access.
/// </remarks>
public sealed class RecordingLoggerProvider : Microsoft.Extensions.Logging.ILoggerProvider
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

    public IReadOnlyCollection<string> Messages => _messages;

    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Sink(_messages);

    public void Dispose() { }

    private sealed class Sink(System.Collections.Concurrent.ConcurrentQueue<string> messages)
        : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => messages.Enqueue(formatter(state, exception));
    }
}
