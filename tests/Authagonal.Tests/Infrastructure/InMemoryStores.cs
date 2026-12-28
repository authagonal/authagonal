using System.Text.Json;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Tests.Infrastructure;

public sealed class InMemoryUserStore : IUserStore
{
    private readonly ConcurrentDictionary<string, AuthUser> _users = new();
    private readonly ConcurrentDictionary<string, string> _emailToId = new(); // normalizedEmail -> userId (models the Table email index)
    private readonly ConcurrentDictionary<string, ExternalLoginInfo> _logins = new(); // key: provider|providerKey
    private readonly ConcurrentDictionary<string, string> _externalIds = new(); // key: clientId|externalId -> userId

    /// <summary>
    /// Reads hand back a detached copy, as every real store does — they deserialize a document or map a
    /// table entity.
    /// </summary>
    /// <remarks>
    /// <see cref="InMemoryMfaStore"/> was given this for the same reason and this store was left as the
    /// sibling that never got it, which had a specific cost: sharing the stored instance made
    /// <c>ConfirmEmailAsync</c>'s rebase branch DEAD CODE under the suite. That handler re-reads the row
    /// after its provisioning round-trip and guards the copy with <c>!ReferenceEquals(confirmed, user)</c>;
    /// against this store the two were the same object, so the branch never ran and the claim tests passed
    /// only because <c>user</c> had already been mutated in place — exactly as they would have against the
    /// unfixed code. A test cannot observe a rebase that never happens.
    /// <para>
    /// Collections are copied too, not shared: a caller mutating <c>Roles</c> or <c>CustomAttributes</c> on
    /// a read instance must not reach the stored row without a write.
    /// </para>
    /// <para>
    /// <c>ConcurrencyToken</c> is still not enforced — that stays a documented fail-open for the
    /// non-persistent stores, so no endpoint-level test can observe a REFUSED stale write. Detaching is what
    /// makes the rebase observable; enforcing the token is a separate change.
    /// </para>
    /// </remarks>
    private static AuthUser? Detach(AuthUser? u) => u is null ? null : new()
    {
        Id = u.Id,
        Email = u.Email,
        NormalizedEmail = u.NormalizedEmail,
        PasswordHash = u.PasswordHash,
        PendingPasswordHash = u.PendingPasswordHash,
        PendingClaimJson = u.PendingClaimJson,
        EmailConfirmed = u.EmailConfirmed,
        FirstName = u.FirstName,
        LastName = u.LastName,
        CompanyName = u.CompanyName,
        Phone = u.Phone,
        PhoneNumberConfirmed = u.PhoneNumberConfirmed,
        PasswordChangeRequired = u.PasswordChangeRequired,
        Locale = u.Locale,
        OrganizationId = u.OrganizationId,
        AccessFailedCount = u.AccessFailedCount,
        LockoutEnabled = u.LockoutEnabled,
        LockoutEnd = u.LockoutEnd,
        SecurityStamp = u.SecurityStamp,
        MfaEnabled = u.MfaEnabled,
        ExternalId = u.ExternalId,
        IsActive = u.IsActive,
        ScimProvisionedByClientId = u.ScimProvisionedByClientId,
        ScimDeletedAt = u.ScimDeletedAt,
        Roles = [.. u.Roles],
        CustomAttributes = new Dictionary<string, string>(u.CustomAttributes),
        CreatedAt = u.CreatedAt,
        UpdatedAt = u.UpdatedAt,
        LastLoginAt = u.LastLoginAt,
        ConcurrencyToken = u.ConcurrencyToken,
    };

    public Task<AuthUser?> GetAsync(string userId, CancellationToken ct = default)
        => Task.FromResult(Detach(_users.GetValueOrDefault(userId)));

    public Task<AuthUser?> FindByEmailAsync(string email, CancellationToken ct = default)
    {
        // Index-based lookup (mirrors the Table store), so an in-flight, not-yet-persisted mutation
        // to a user object can't change which user currently "owns" an email.
        var normalized = email.ToUpperInvariant();
        if (_emailToId.TryGetValue(normalized, out var id) && _users.TryGetValue(id, out var user))
            return Task.FromResult(Detach(user));
        return Task.FromResult<AuthUser?>(null);
    }

    public Task CreateAsync(AuthUser user, CancellationToken ct = default)
    {
        _users[user.Id] = Detach(user)!;
        _emailToId[user.NormalizedEmail] = user.Id;
        return Task.CompletedTask;
    }

    /// <summary>Runs once, ahead of the next update, with the id of the user being written.</summary>
    public Action<string>? BeforeNextUpdate { get; set; }

    public Task UpdateAsync(AuthUser user, CancellationToken ct = default)
    {
        var queued = BeforeNextUpdate;
        BeforeNextUpdate = null;
        queued?.Invoke(user.Id);

        // Stored detached as well: keeping the caller's instance would leave them holding a live handle on
        // the row, so a later mutation would "persist" with no write — the same property the reads above
        // exist to remove, arriving through the other door.
        if (!_users.ContainsKey(user.Id)) throw new UserNotFoundException(user.Id);
        _users[user.Id] = Detach(user)!;
        // Re-home the email index: drop any stale mapping for this user, then claim the current one.
        foreach (var stale in _emailToId.Where(e => e.Value == user.Id && e.Key != user.NormalizedEmail).Select(e => e.Key).ToList())
            _emailToId.TryRemove(stale, out _);
        _emailToId[user.NormalizedEmail] = user.Id;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string userId, CancellationToken ct = default)
    {
        _users.TryRemove(userId, out _);
        foreach (var key in _emailToId.Where(e => e.Value == userId).Select(e => e.Key).ToList())
            _emailToId.TryRemove(key, out _);
        foreach (var key in _externalIds.Where(e => e.Value == userId).Select(e => e.Key).ToList())
            _externalIds.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string userId, CancellationToken ct = default)
        => Task.FromResult(_users.ContainsKey(userId));

    public Task<AuthUser?> FindByExternalIdAsync(string clientId, string externalId, CancellationToken ct = default)
    {
        if (_externalIds.TryGetValue($"{clientId}|{externalId}", out var userId))
            return Task.FromResult(_users.GetValueOrDefault(userId));
        return Task.FromResult<AuthUser?>(null);
    }

    public Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListAsync(string? organizationId, int startIndex, int count, CancellationToken ct = default)
    {
        var all = _users.Values.AsEnumerable();
        if (organizationId is not null)
            all = all.Where(u => u.OrganizationId == organizationId);

        var list = all.OrderBy(u => u.CreatedAt).Skip(Math.Max(0, startIndex)).ToList();
        var paged = list.Take(count).ToList();
        return Task.FromResult<(IReadOnlyList<AuthUser>, bool)>((paged, list.Count > count));
    }

    public Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListByScimClientAsync(string scimClientId, int startIndex, int count, CancellationToken ct = default)
    {
        var all = _users.Values.Where(u =>
            string.Equals(u.ScimProvisionedByClientId, scimClientId, StringComparison.Ordinal));

        var list = all.OrderBy(u => u.CreatedAt).Skip(Math.Max(0, startIndex)).ToList();
        var paged = list.Take(count).ToList();
        return Task.FromResult<(IReadOnlyList<AuthUser>, bool)>((paged, list.Count > count));
    }

    /// <summary>
    /// Filters the dictionary rather than modelling a reverse index — the Table store's index is what
    /// the index tests exercise; here the point is only that callers get the right ANSWER.
    /// </summary>
    public Task<IReadOnlyList<AuthUser>> ListUsersInRoleAsync(string roleName, int maxResults = 200, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AuthUser>>(string.IsNullOrWhiteSpace(roleName)
            ? []
            : _users.Values
                .Where(u => u.Roles.Contains(roleName, StringComparer.OrdinalIgnoreCase))
                .Take(maxResults)
                .ToList());

    public Task<IReadOnlyList<AuthUser>> SearchAsync(string query, int maxResults = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Task.FromResult<IReadOnlyList<AuthUser>>([]);

        query = query.Trim();
        var results = new List<AuthUser>();

        // Exact userId
        if (_users.TryGetValue(query, out var byId))
            results.Add(byId);

        // Email prefix match
        var prefix = query.ToUpperInvariant();
        foreach (var u in _users.Values)
        {
            if (results.Count >= maxResults) break;
            if (u.NormalizedEmail.StartsWith(prefix, StringComparison.Ordinal) && results.All(r => r.Id != u.Id))
                results.Add(u);
        }

        return Task.FromResult<IReadOnlyList<AuthUser>>(results);
    }

    public Task SetExternalIdAsync(string userId, string clientId, string externalId, CancellationToken ct = default)
    {
        _externalIds[$"{clientId}|{externalId}"] = userId;
        return Task.CompletedTask;
    }

    public Task RemoveExternalIdAsync(string userId, string clientId, string externalId, CancellationToken ct = default)
    {
        _externalIds.TryRemove($"{clientId}|{externalId}", out _);
        return Task.CompletedTask;
    }

    public Task AddLoginAsync(ExternalLoginInfo login, CancellationToken ct = default)
    {
        _logins[$"{login.Provider}|{login.ProviderKey}"] = login;
        return Task.CompletedTask;
    }

    public Task RemoveLoginAsync(string userId, string provider, string providerKey, CancellationToken ct = default)
    {
        // As the persistent stores do: a link that names another user is that user's to remove.
        var key = $"{provider}|{providerKey}";
        if (_logins.TryGetValue(key, out var link) && link.UserId == userId)
            _logins.TryRemove(KeyValuePair.Create(key, link));
        return Task.CompletedTask;
    }

    public Task<ExternalLoginInfo?> FindLoginAsync(string provider, string providerKey, CancellationToken ct = default)
        => Task.FromResult(_logins.GetValueOrDefault($"{provider}|{providerKey}"));

    public Task<IReadOnlyList<ExternalLoginInfo>> GetLoginsAsync(string userId, CancellationToken ct = default)
    {
        var logins = _logins.Values.Where(l => l.UserId == userId).ToList();
        return Task.FromResult<IReadOnlyList<ExternalLoginInfo>>(logins);
    }
}

public sealed class InMemoryClientStore : IClientStore
{
    private readonly ConcurrentDictionary<string, OAuthClient> _clients = new();

    public Task<OAuthClient?> GetAsync(string clientId, CancellationToken ct = default)
        => Task.FromResult(_clients.GetValueOrDefault(clientId));

    public Task<IReadOnlyList<OAuthClient>> GetAllAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<OAuthClient>>(_clients.Values.ToList());

    public Task UpsertAsync(OAuthClient client, CancellationToken ct = default)
    {
        _clients[client.ClientId] = client;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string clientId, CancellationToken ct = default)
    {
        _clients.TryRemove(clientId, out _);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Compare-and-set on the one hash entry, under a lock — the in-memory stand-in for the ETag CAS the Azure
    /// store performs.
    /// </summary>
    /// <remarks>
    /// Implemented rather than left on the interface default because the default is <c>false</c>, which would
    /// silently disable legacy-hash upgrades across the whole suite and make the tests that cover them pass for
    /// the wrong reason.
    /// </remarks>
    public Task<bool> TryUpgradeSecretHashAsync(
        string clientId, int index, string expectedHash, string newHash, CancellationToken ct = default)
    {
        lock (_upgradeGate)
        {
            if (!_clients.TryGetValue(clientId, out var client)) return Task.FromResult(false);
            if (index >= client.ClientSecretHashes.Count) return Task.FromResult(false);
            if (!string.Equals(client.ClientSecretHashes[index], expectedHash, StringComparison.Ordinal))
                return Task.FromResult(false);

            var upgraded = new List<string>(client.ClientSecretHashes) { [index] = newHash };
            client.ClientSecretHashes = upgraded;
            return Task.FromResult(true);
        }
    }

    private readonly object _upgradeGate = new();
}

public sealed class InMemoryGrantStore : IGrantStore
{
    private readonly ConcurrentDictionary<string, PersistedGrant> _grants = new();
    private readonly object _consumeGate = new();

    // Kept beside the rows rather than on them, so that only GetAsync hands a version out, as the real stores do.
    private readonly ConcurrentDictionary<string, string> _versions = new();
    private long _lastVersion;

    private void Changed(string key) => _versions[key] = Interlocked.Increment(ref _lastVersion).ToString();

    public Task StoreAsync(PersistedGrant grant, CancellationToken ct = default)
    {
        // Mirror TableGrantStore: an empty Key means the caller re-stored a fetched grant without
        // re-setting the handle — on the real store that write would land in the SHA-256("") partition.
        if (string.IsNullOrEmpty(grant.Key))
            throw new ArgumentException(
                "PersistedGrant.Key is empty. Grants read back from storage have no Key — set it explicitly before storing.",
                nameof(grant));

        lock (_consumeGate)
        {
            _grants[grant.Key] = Clone(grant, grant.Key);
            Changed(grant.Key);
        }

        return Task.CompletedTask;
    }

    public Task<PersistedGrant?> GetAsync(string key, CancellationToken ct = default)
    {
        // Mirror TableGrantStore: the plaintext handle is never read back (Key comes back empty),
        // and the caller gets a detached copy, not a live reference into the store.
        lock (_consumeGate)
        {
            if (!_grants.TryGetValue(key, out var grant))
                return Task.FromResult<PersistedGrant?>(null);

            var copy = Clone(grant, string.Empty);
            copy.Version = _versions[key];
            return Task.FromResult<PersistedGrant?>(copy);
        }
    }

    /// <remarks>
    /// A hand-written field list, which is the shape that already cost this suite once:
    /// <c>InMemorySamlProviderStore.Clone</c> was four fields behind its model, so every test configuring one
    /// of those fields asserted against the DEFAULT and an Azure-only defect sailed through the shared parity
    /// tests. Any field added to <see cref="PersistedGrant"/> has to be added here too, or a session-scoped
    /// revocation test would pass against a double that silently drops the session id.
    /// </remarks>
    private static PersistedGrant Clone(PersistedGrant grant, string key) => new()
    {
        Key = key,
        Type = grant.Type,
        SubjectId = grant.SubjectId,
        ClientId = grant.ClientId,
        Data = grant.Data,
        CreatedAt = grant.CreatedAt,
        ExpiresAt = grant.ExpiresAt,
        ConsumedAt = grant.ConsumedAt,
        SessionId = grant.SessionId,
        Issuer = grant.Issuer,
        SentToHash = grant.SentToHash,
    };

    public Task ConsumeAsync(string key, CancellationToken ct = default)
    {
        lock (_consumeGate)
        {
            if (_grants.TryGetValue(key, out var grant))
            {
                grant.ConsumedAt = DateTimeOffset.UtcNow;
                Changed(key);
            }
        }

        return Task.CompletedTask;
    }

    public Task<bool> TryConsumeAsync(string key, CancellationToken ct = default)
        => Task.FromResult(_grants.TryRemove(key, out _)); // atomic single-use

    public Task<bool> TryUpdateDataIfUnconsumedAsync(PersistedGrant grant, CancellationToken ct = default)
    {
        // Mirrors the real stores: Data only, and only while the row exists, is un-consumed and, for a grant
        // that was read from here, is as it was read. Sharing the
        // consume gate is what makes the check-and-set atomic here, as the ETag / condition expression does
        // for the durable backends — so a concurrent consume and a concurrent data update cannot both win.
        if (string.IsNullOrEmpty(grant.Key))
            throw new ArgumentException(
                "PersistedGrant.Key is empty. Grants read back from storage have no Key — set it explicitly before updating.",
                nameof(grant));

        lock (_consumeGate)
        {
            if (!_grants.TryGetValue(grant.Key, out var existing) || existing.ConsumedAt is not null
                || (grant.Version is not null && grant.Version != _versions[grant.Key]))
                return Task.FromResult(false);

            existing.Data = grant.Data;
            Changed(grant.Key);
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryMarkConsumedAsync(PersistedGrant grant, CancellationToken ct = default)
    {
        // Mirror TableGrantStore: fail loudly on an empty handle, and let exactly one concurrent caller
        // win the un-consumed → consumed transition. The gate serialises the check-and-set the real
        // store gets from its ETag-conditional update.
        if (string.IsNullOrEmpty(grant.Key))
            throw new ArgumentException(
                "PersistedGrant.Key is empty. Grants read back from storage have no Key — set it explicitly before marking consumed.",
                nameof(grant));

        lock (_consumeGate)
        {
            if (!_grants.TryGetValue(grant.Key, out var existing) || existing.ConsumedAt is not null)
                return Task.FromResult(false);

            existing.ConsumedAt = grant.ConsumedAt ?? DateTimeOffset.UtcNow;
            existing.Data = grant.Data;
            Changed(grant.Key);
            return Task.FromResult(true);
        }
    }

    public Task RemoveAsync(string key, CancellationToken ct = default)
    {
        _grants.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task RemoveAllBySubjectAsync(string subjectId, CancellationToken ct = default)
    {
        foreach (var key in _grants.Where(kvp => kvp.Value.SubjectId == subjectId).Select(kvp => kvp.Key))
            _grants.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task RemoveAllBySubjectAndClientAsync(string subjectId, string clientId, CancellationToken ct = default)
    {
        foreach (var key in _grants.Where(kvp => kvp.Value.SubjectId == subjectId && kvp.Value.ClientId == clientId).Select(kvp => kvp.Key))
            _grants.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task<int> RemoveWithinSessionAsync(
        string subjectId,
        IReadOnlyCollection<string> types,
        string sessionId,
        Func<PersistedGrant, bool> match,
        CancellationToken ct = default)
    {
        var keys = _grants
            .Where(kvp => kvp.Value.SubjectId == subjectId && types.Contains(kvp.Value.Type)
                          && kvp.Value.SessionId == sessionId && match(kvp.Value))
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in keys)
            _grants.TryRemove(key, out _);

        return Task.FromResult(keys.Count);
    }

    public Task<int> RemoveBySessionAsync(
        string subjectId,
        IReadOnlyCollection<string> types,
        string sessionId,
        bool invert = false,
        CancellationToken ct = default)
    {
        if (types.Count == 0 || string.IsNullOrEmpty(sessionId)) return Task.FromResult(0);

        var wanted = new HashSet<string>(types, StringComparer.Ordinal);
        var keys = _grants
            .Where(kvp => kvp.Value.SubjectId == subjectId
                          && wanted.Contains(kvp.Value.Type)
                          // A null SessionId is never matched, in either direction — see IGrantStore.
                          && !string.IsNullOrEmpty(kvp.Value.SessionId)
                          && string.Equals(kvp.Value.SessionId, sessionId, StringComparison.Ordinal) != invert)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in keys)
            _grants.TryRemove(key, out _);

        return Task.FromResult(keys.Count);
    }

    public Task RemoveBySubjectAsync(
        string subjectId,
        IReadOnlyCollection<string> types,
        string? clientId = null,
        CancellationToken ct = default)
    {
        var wanted = new HashSet<string>(types, StringComparer.Ordinal);
        var keys = _grants
            .Where(kvp => kvp.Value.SubjectId == subjectId
                          && wanted.Contains(kvp.Value.Type)
                          && (clientId is null || kvp.Value.ClientId == clientId))
            .Select(kvp => kvp.Key);
        foreach (var key in keys)
            _grants.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PersistedGrant>> GetBySubjectAsync(string subjectId, CancellationToken ct = default)
    {
        var grants = _grants.Values.Where(g => g.SubjectId == subjectId).ToList();
        return Task.FromResult<IReadOnlyList<PersistedGrant>>(grants);
    }

    public Task RemoveExpiredAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        foreach (var key in _grants.Where(kvp => kvp.Value.ExpiresAt <= cutoff).Select(kvp => kvp.Key))
            _grants.TryRemove(key, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemorySigningKeyStore : ISigningKeyStore
{
    private readonly ConcurrentDictionary<string, SigningKeyInfo> _keys = new();

    public Task<SigningKeyInfo?> GetActiveKeyAsync(CancellationToken ct = default)
    {
        var active = _keys.Values.FirstOrDefault(k => k.IsActive && k.ExpiresAt > DateTimeOffset.UtcNow);
        return Task.FromResult(active);
    }

    public Task<IReadOnlyList<SigningKeyInfo>> GetAllAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SigningKeyInfo>>(_keys.Values.ToList());

    public Task StoreAsync(SigningKeyInfo key, CancellationToken ct = default)
    {
        _keys[key.KeyId] = key;
        return Task.CompletedTask;
    }

    public Task DeactivateKeyAsync(string keyId, CancellationToken ct = default)
    {
        if (_keys.TryGetValue(keyId, out var key))
        {
            key.IsActive = false;
            key.Deactivated = true;
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string keyId, CancellationToken ct = default)
    {
        _keys.TryRemove(keyId, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemorySsoDomainStore : ISsoDomainStore
{
    private readonly ConcurrentDictionary<string, SsoDomain> _domains = new(StringComparer.Ordinal);

    public Task<SsoDomain?> GetAsync(string domain, CancellationToken ct = default)
        => Task.FromResult(_domains.GetValueOrDefault(Authagonal.Core.Services.EmailDomain.Normalize(domain)));

    public Task<IReadOnlyList<SsoDomain>> GetAllAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SsoDomain>>(_domains.Values.ToList());

    public Task UpsertAsync(SsoDomain domain, CancellationToken ct = default)
    {
        _domains[Authagonal.Core.Services.EmailDomain.Normalize(domain.Domain)] = domain;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string domain, CancellationToken ct = default)
    {
        _domains.TryRemove(Authagonal.Core.Services.EmailDomain.Normalize(domain), out _);
        return Task.CompletedTask;
    }

    public Task DeleteByConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        foreach (var key in _domains.Where(kvp => kvp.Value.ConnectionId == connectionId).Select(kvp => kvp.Key))
            _domains.TryRemove(key, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemorySamlProviderStore : ISamlProviderStore
{
    private readonly ConcurrentDictionary<string, SamlProviderConfig> _providers = new();

    /// <summary>
    /// Clone on store and on read, so the store never aliases the caller's object.
    /// </summary>
    /// <remarks>
    /// The real Table and Dynamo stores round-trip through an entity, so a caller that mutates a config
    /// after Upsert — the create endpoint masks <c>SpCertificate</c> before returning it in the HTTP
    /// response — must not affect stored state.
    /// <para>
    /// A serialisation round-trip rather than a hand-written field list. The list silently fell four
    /// fields behind the model: <c>ChallengeMfaAfterLogin</c>, <c>ProvisioningAttributeParams</c>,
    /// <c>AllowUninvitedJit</c> and <c>AllowUnsolicitedResponses</c> were all dropped on every read, so a
    /// test that configured any of them through this store was quietly asserting against the DEFAULT
    /// instead — including "the tenant trusts the IdP's own MFA", which turns the local challenge off.
    /// Nothing failed; the setting simply never arrived. This cannot drift again.
    /// </para>
    /// </remarks>
    private static SamlProviderConfig Clone(SamlProviderConfig c)
        => System.Text.Json.JsonSerializer.Deserialize<SamlProviderConfig>(
               System.Text.Json.JsonSerializer.Serialize(c))!;

    public Task<SamlProviderConfig?> GetAsync(string connectionId, CancellationToken ct = default)
        => Task.FromResult(_providers.TryGetValue(connectionId, out var c) ? Clone(c) : null);

    public Task<IReadOnlyList<SamlProviderConfig>> GetAllAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SamlProviderConfig>>(_providers.Values.Select(Clone).ToList());

    public Task<IReadOnlyList<SamlProviderConfig>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SamlProviderConfig>>(
            [.. _providers.Values.Where(c => string.Equals(c.OrganizationId, organizationId, StringComparison.Ordinal)).Select(Clone)]);

    public Task UpsertAsync(SamlProviderConfig config, CancellationToken ct = default)
    {
        _providers[config.ConnectionId] = Clone(config);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string connectionId, CancellationToken ct = default)
    {
        _providers.TryRemove(connectionId, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryOidcProviderStore : IOidcProviderStore
{
    private readonly ConcurrentDictionary<string, OidcProviderConfig> _providers = new();

    public Task<OidcProviderConfig?> GetAsync(string connectionId, CancellationToken ct = default)
        => Task.FromResult(_providers.GetValueOrDefault(connectionId));

    public Task<IReadOnlyList<OidcProviderConfig>> GetAllAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<OidcProviderConfig>>(_providers.Values.ToList());

    public Task<IReadOnlyList<OidcProviderConfig>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<OidcProviderConfig>>(
            [.. _providers.Values.Where(c => string.Equals(c.OrganizationId, organizationId, StringComparison.Ordinal))]);

    public Task UpsertAsync(OidcProviderConfig config, CancellationToken ct = default)
    {
        _providers[config.ConnectionId] = config;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string connectionId, CancellationToken ct = default)
    {
        _providers.TryRemove(connectionId, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryUserProvisionStore : IUserProvisionStore
{
    private readonly ConcurrentDictionary<string, UserProvision> _provisions = new(); // key: userId|appId
    private readonly ConcurrentDictionary<(string, string, string), ProvisionHold> _holds = new();

    // Its own holds, not the process-wide defaults: every test is its own server, and they share user ids.
    public Task HoldAsync(ProvisionHold hold, CancellationToken ct = default)
    {
        _holds[(hold.UserId, hold.AppId, hold.TransactionId)] = hold;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ProvisionHold>> GetHoldsAsync(string userId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ProvisionHold>>(_holds.Values.Where(h => h.UserId == userId).ToList());

    public Task ReleaseHoldAsync(string userId, string appId, string transactionId, CancellationToken ct = default)
    {
        _holds.TryRemove((userId, appId, transactionId), out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<UserProvision>> GetByUserAsync(string userId, CancellationToken ct = default)
    {
        var provisions = _provisions.Values.Where(p => p.UserId == userId).ToList();
        return Task.FromResult<IReadOnlyList<UserProvision>>(provisions);
    }

    public Task StoreAsync(UserProvision provision, CancellationToken ct = default)
    {
        _provisions[$"{provision.UserId}|{provision.AppId}"] = provision;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string userId, string appId, CancellationToken ct = default)
    {
        _provisions.TryRemove($"{userId}|{appId}", out _);
        return Task.CompletedTask;
    }

    public Task RemoveAllByUserAsync(string userId, CancellationToken ct = default)
    {
        foreach (var key in _provisions.Where(kvp => kvp.Value.UserId == userId).Select(kvp => kvp.Key))
            _provisions.TryRemove(key, out _);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Owed compensating deletes, kept apart from <see cref="InMemoryUserProvisionStore"/> as every provider keeps
/// them. Hands back and keeps detached copies, as a real store does, so a caller that changes a record it
/// listed changes nothing until it records it.
/// </summary>
public sealed class InMemoryOwedCompensationStore : IOwedCompensationStore
{
    private readonly ConcurrentDictionary<string, OwedCompensation> _owed = new(); // key: OwedCompensation.KeyFor

    public Task RecordAsync(OwedCompensation owed, CancellationToken ct = default)
    {
        _owed[OwedCompensation.KeyFor(owed.UserId, owed.AppId)] = Copy(owed);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<OwedCompensation>> ListAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<OwedCompensation>>(_owed.Values.Select(Copy).ToList());

    public Task RemoveAsync(string userId, string appId, CancellationToken ct = default)
    {
        _owed.TryRemove(OwedCompensation.KeyFor(userId, appId), out _);
        return Task.CompletedTask;
    }

    public Task<bool> RemoveIfUnchangedAsync(OwedCompensation expected, CancellationToken ct = default)
    {
        lock (_owed)
        {
            var key = OwedCompensation.KeyFor(expected.UserId, expected.AppId);
            if (!_owed.TryGetValue(key, out var cur) || cur.TransactionId != expected.TransactionId || cur.OwedSince != expected.OwedSince)
                return Task.FromResult(false);
            return Task.FromResult(_owed.TryRemove(key, out _));
        }
    }

    public Task<bool> ReplaceIfUnchangedAsync(OwedCompensation expected, OwedCompensation replacement, CancellationToken ct = default)
    {
        lock (_owed)
        {
            var key = OwedCompensation.KeyFor(expected.UserId, expected.AppId);
            if (!_owed.TryGetValue(key, out var cur) || cur.TransactionId != expected.TransactionId || cur.OwedSince != expected.OwedSince)
                return Task.FromResult(false);
            _owed[key] = Copy(replacement);
            return Task.FromResult(true);
        }
    }

    private static OwedCompensation Copy(OwedCompensation o) => new()
    {
        UserId = o.UserId,
        AppId = o.AppId,
        TransactionId = o.TransactionId,
        OwedSince = o.OwedSince,
        Attempts = o.Attempts,
        NextAttemptAt = o.NextAttemptAt,
        LastError = o.LastError,
    };
}

public sealed class InMemoryMfaStore : IMfaStore
{
    private readonly ConcurrentDictionary<string, MfaCredential> _credentials = new(); // key: userId|credentialId
    private readonly ConcurrentDictionary<string, MfaChallenge> _challenges = new();    // key: challengeId
    private readonly ConcurrentDictionary<string, (string UserId, string CredentialId)> _webAuthnIndex = new(); // key: sha256(webAuthnCredId) hex

    /// <summary>Makes every credential listing fail, as an unreachable or undecryptable store would.</summary>
    public bool FailCredentialReads { get; set; }

    public Task<IReadOnlyList<MfaCredential>> GetCredentialsAsync(string userId, CancellationToken ct = default)
    {
        if (FailCredentialReads) throw new InvalidOperationException("The credential store is unavailable.");
        var creds = _credentials.Values.Where(c => c.UserId == userId).Select(Detach).ToList();
        return Task.FromResult<IReadOnlyList<MfaCredential>>(creds);
    }

    public Task<MfaCredential?> GetCredentialAsync(string userId, string credentialId, CancellationToken ct = default)
    {
        var credential = _credentials.GetValueOrDefault($"{userId}|{credentialId}");
        return Task.FromResult(credential is null ? null : Detach(credential));
    }

    public Task CreateCredentialAsync(MfaCredential credential, CancellationToken ct = default)
    {
        _credentials[$"{credential.UserId}|{credential.Id}"] = credential;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Drops the unconditional <see cref="UpdateCredentialAsync"/> write, leaving the single-use claim
    /// as the only thing that can advance a credential.
    /// </summary>
    /// <remarks>
    /// The real stores make the claim conditional (version CAS on SQL and DynamoDB, ETag on Azure
    /// Table), and the losing writer's blind write is what never lands. In-process there is nothing to
    /// lose a race against, so a fake that also persists the blind write would pass whether or not the
    /// caller ever consults the claim. Suppressing it is what makes "the claim IS the write"
    /// observable without depending on thread scheduling.
    /// </remarks>
    public bool SuppressBlindCredentialWrites { get; set; }

    public Task UpdateCredentialAsync(MfaCredential credential, CancellationToken ct = default)
    {
        if (SuppressBlindCredentialWrites) return Task.CompletedTask;
        _credentials[$"{credential.UserId}|{credential.Id}"] = credential;
        return Task.CompletedTask;
    }

    // Reads hand back a detached copy, as every real store does — they deserialize a document or map
    // a table entity. Sharing the stored instance let a caller's in-memory mutation "persist" without
    // any write at all, which is not a property any backend has.
    private static MfaCredential Detach(MfaCredential c) => new()
    {
        Id = c.Id,
        UserId = c.UserId,
        Type = c.Type,
        Name = c.Name,
        SecretProtected = c.SecretProtected,
        PublicKeyJson = c.PublicKeyJson,
        SignCount = c.SignCount,
        LastTotpStep = c.LastTotpStep,
        IsConsumed = c.IsConsumed,
        CreatedAt = c.CreatedAt,
        LastUsedAt = c.LastUsedAt,
    };

    public Task DeleteCredentialAsync(string userId, string credentialId, CancellationToken ct = default)
    {
        if (_credentials.TryRemove($"{userId}|{credentialId}", out var removed))
            CleanWebAuthnIndex(removed);
        return Task.CompletedTask;
    }

    // The production stores make these a conditional write (version CAS on SQL/Dynamo, ETag on Azure)
    // so a captured TOTP code or recovery code cannot be redeemed by two concurrent requests. A lock is
    // the in-process equivalent; without one the fake would pass tests the real backends fail.
    private readonly object _claimGate = new();

    public Task<bool> TryClaimTotpStepAsync(string userId, string credentialId, long step, CancellationToken ct = default)
        => Task.FromResult(Claim(userId, credentialId, c => (c.LastTotpStep ?? long.MinValue) < step, c => c.LastTotpStep = step));

    public Task<bool> TryConsumeRecoveryCodeAsync(string userId, string credentialId, CancellationToken ct = default)
        => Task.FromResult(Claim(userId, credentialId, c => !c.IsConsumed, c => c.IsConsumed = true));

    public Task<bool> TryRecordWebAuthnUseAsync(
        string userId, string credentialId, uint signCount, CancellationToken ct = default)
        => Task.FromResult(Claim(userId, credentialId, c => c.SignCount <= signCount, c => c.SignCount = signCount));

    public Task<bool> TryActivateCredentialAsync(
        string userId, string credentialId, string name, CancellationToken ct = default)
        => Task.FromResult(Claim(userId, credentialId, _ => true, c => c.Name = name));

    public Task<bool> TryUpgradeRecoverySecretAsync(
        string userId, string credentialId, string secretProtected, CancellationToken ct = default)
        => Task.FromResult(Claim(userId, credentialId, c => !c.IsConsumed,
            c => c.SecretProtected = secretProtected, touchLastUsed: false));

    private bool Claim(
        string userId, string credentialId, Func<MfaCredential, bool> guard, Action<MfaCredential> apply,
        bool touchLastUsed = true)
    {
        lock (_claimGate)
        {
            if (!_credentials.TryGetValue($"{userId}|{credentialId}", out var credential)) return false;
            if (!guard(credential)) return false;
            apply(credential);
            // Skipped for the legacy-hash upgrade: it sweeps the user's whole recovery set, so stamping
            // would mark every code as used because one of them was.
            if (touchLastUsed) credential.LastUsedAt = DateTimeOffset.UtcNow;
            return true;
        }
    }

    public Task DeleteAllCredentialsAsync(string userId, CancellationToken ct = default)
    {
        foreach (var key in _credentials.Where(kvp => kvp.Value.UserId == userId).Select(kvp => kvp.Key))
            if (_credentials.TryRemove(key, out var removed))
                CleanWebAuthnIndex(removed);
        return Task.CompletedTask;
    }

    // Mirrors the production stores: a deleted WebAuthn credential leaves no stale index row.
    private void CleanWebAuthnIndex(MfaCredential credential)
    {
        if (credential.Type != MfaCredentialType.WebAuthn || string.IsNullOrEmpty(credential.PublicKeyJson))
            return;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(credential.PublicKeyJson);
            foreach (var prop in doc.RootElement.EnumerateObject())
                if (string.Equals(prop.Name, "credentialId", StringComparison.OrdinalIgnoreCase))
                {
                    var b64 = prop.Value.GetString();
                    if (!string.IsNullOrEmpty(b64))
                        _webAuthnIndex.TryRemove(HashWebAuthnCredentialId(Convert.FromBase64String(b64)), out _);
                    return;
                }
        }
        catch (Exception) { /* malformed — nothing to clean */ }
    }

    public Task<(string UserId, string CredentialId)?> FindByWebAuthnCredentialIdAsync(byte[] webAuthnCredentialId, CancellationToken ct = default)
    {
        var hash = HashWebAuthnCredentialId(webAuthnCredentialId);
        if (_webAuthnIndex.TryGetValue(hash, out var mapping))
            return Task.FromResult<(string, string)?>(mapping);
        return Task.FromResult<(string UserId, string CredentialId)?>(null);
    }

    // Mirrors the production stores: the claim IS the write (Azure Add/409, DynamoDB conditional put,
    // SQL ON CONFLICT DO NOTHING), so a second registration of the same credential id loses.
    public Task<bool> TryStoreWebAuthnCredentialIdMappingAsync(byte[] webAuthnCredentialId, string userId, string credentialId, CancellationToken ct = default)
    {
        var hash = HashWebAuthnCredentialId(webAuthnCredentialId);
        return Task.FromResult(_webAuthnIndex.TryAdd(hash, (userId, credentialId)));
    }

    public Task DeleteWebAuthnCredentialIdMappingAsync(byte[] webAuthnCredentialId, CancellationToken ct = default)
    {
        var hash = HashWebAuthnCredentialId(webAuthnCredentialId);
        _webAuthnIndex.TryRemove(hash, out _);
        return Task.CompletedTask;
    }

    public Task StoreChallengeAsync(MfaChallenge challenge, CancellationToken ct = default)
    {
        _challenges[challenge.ChallengeId] = challenge;
        return Task.CompletedTask;
    }

    public Task<MfaChallenge?> GetChallengeAsync(string challengeId, CancellationToken ct = default)
    {
        if (!_challenges.TryGetValue(challengeId, out var challenge))
            return Task.FromResult<MfaChallenge?>(null);

        if (challenge.IsConsumed || challenge.ExpiresAt <= DateTimeOffset.UtcNow)
            return Task.FromResult<MfaChallenge?>(null);

        return Task.FromResult<MfaChallenge?>(challenge);
    }

    public Task<MfaChallenge?> ConsumeChallengeAsync(string challengeId, CancellationToken ct = default)
    {
        if (!_challenges.TryRemove(challengeId, out var challenge))
            return Task.FromResult<MfaChallenge?>(null);

        if (challenge.IsConsumed || challenge.ExpiresAt <= DateTimeOffset.UtcNow)
            return Task.FromResult<MfaChallenge?>(null);

        return Task.FromResult<MfaChallenge?>(challenge);
    }

    private static string HashWebAuthnCredentialId(byte[] credentialId)
    {
        var hash = SHA256.HashData(credentialId);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

public sealed class InMemoryScimTokenStore : IScimTokenStore
{
    private readonly ConcurrentDictionary<string, ScimToken> _byHash = new(); // key: tokenHash
    private readonly ConcurrentDictionary<string, ScimToken> _byId = new();   // key: clientId|tokenId

    public Task<ScimToken?> FindByHashAsync(string tokenHash, CancellationToken ct = default)
        => Task.FromResult(_byHash.GetValueOrDefault(tokenHash));

    public Task<IReadOnlyList<ScimToken>> GetByClientAsync(string clientId, CancellationToken ct = default)
    {
        var tokens = _byId.Values.Where(t => t.ClientId == clientId).ToList();
        return Task.FromResult<IReadOnlyList<ScimToken>>(tokens);
    }

    public Task StoreAsync(ScimToken token, CancellationToken ct = default)
    {
        _byHash[token.TokenHash] = token;
        _byId[$"{token.ClientId}|{token.TokenId}"] = token;
        return Task.CompletedTask;
    }

    public Task RevokeAsync(string tokenId, string clientId, CancellationToken ct = default)
    {
        if (_byId.TryGetValue($"{clientId}|{tokenId}", out var token))
        {
            token.IsRevoked = true;
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string tokenId, string clientId, CancellationToken ct = default)
    {
        if (_byId.TryRemove($"{clientId}|{tokenId}", out var token))
        {
            _byHash.TryRemove(token.TokenHash, out _);
        }
        return Task.CompletedTask;
    }
}

public sealed class InMemoryScimGroupStore : IScimGroupStore
{
    private readonly ConcurrentDictionary<string, ScimGroup> _groups = new();

    /// <summary>
    /// Reads hand back a detached copy, as every real store does — they map a table entity or deserialize a
    /// document.
    /// </summary>
    /// <remarks>
    /// <see cref="InMemoryUserStore"/> was given this for the same reason and this store was left as the
    /// sibling that never got it, with a specific cost: sharing the stored instance makes any "the write was
    /// REFUSED, so nothing changed" assertion untestable. <c>PatchGroupAsync</c> runs
    /// <c>ScimPatchApplier.ApplyToGroup</c> on the object it read and only then validates the result — so
    /// against a sharing double the refused value was already in the store, and a test asserting the group was
    /// unchanged failed against correct code. Membership is copied too, since the applier mutates that list in
    /// place.
    /// </remarks>
    private static ScimGroup? Detach(ScimGroup? g) => g is null ? null : new()
    {
        Id = g.Id,
        DisplayName = g.DisplayName,
        ExternalId = g.ExternalId,
        OrganizationId = g.OrganizationId,
        MemberUserIds = [.. g.MemberUserIds],
        CreatedAt = g.CreatedAt,
        UpdatedAt = g.UpdatedAt,
        ConcurrencyToken = g.ConcurrencyToken,
        WriteId = g.WriteId,
        Unconfirmed = g.Unconfirmed is null ? null : JsonSerializer.Deserialize<ScimGroupUnconfirmed>(JsonSerializer.Serialize(g.Unconfirmed)),
    };

    /// <summary>What is stored: a copy at a version no reader has seen yet.</summary>
    private static ScimGroup Store(ScimGroup g)
    {
        var stored = Detach(g)!;
        stored.ConcurrencyToken = Guid.NewGuid().ToString("N");
        return stored;
    }

    public Task<ScimGroup?> GetAsync(string groupId, CancellationToken ct = default)
        => Task.FromResult(Detach(_groups.GetValueOrDefault(groupId)));

    public Task<ScimGroup?> FindByExternalIdAsync(string organizationId, string externalId, CancellationToken ct = default)
    {
        var group = _groups.Values.FirstOrDefault(g =>
            g.OrganizationId == organizationId && g.ExternalId == externalId);
        return Task.FromResult(Detach(group));
    }

    /// <summary>Every (startIndex, count) the listing endpoint asked for — the endpoint used to ask for
    /// (0, int.MaxValue) on every request, so the page it was given is worth asserting on.</summary>
    public List<(int StartIndex, int Count)> ListCalls { get; } = [];

    public Task<(IReadOnlyList<ScimGroup> Groups, int TotalCount)> ListAsync(string? organizationId, int startIndex, int count, CancellationToken ct = default)
    {
        ListCalls.Add((startIndex, count));
        var all = _groups.Values.AsEnumerable();
        if (organizationId is not null)
            all = all.Where(g => g.OrganizationId == organizationId);

        var list = all.OrderBy(g => g.CreatedAt).ToList();
        var paged = list.Skip(startIndex - 1).Take(count).Select(g => Detach(g)!).ToList();
        return Task.FromResult<(IReadOnlyList<ScimGroup>, int)>((paged, list.Count));
    }

    public Task<IReadOnlyList<ScimGroup>> GetGroupsByUserIdAsync(string userId, CancellationToken ct = default)
    {
        var groups = _groups.Values
            .Where(g => g.MemberUserIds.Contains(userId))
            .Select(g => Detach(g)!)
            .ToList();
        return Task.FromResult<IReadOnlyList<ScimGroup>>(groups);
    }

    public Task CreateAsync(ScimGroup group, CancellationToken ct = default)
    {
        group.WriteId = Guid.NewGuid().ToString("N");
        _groups[group.Id] = Store(group);
        return Task.CompletedTask;
    }

    public Task UpdateAsync(ScimGroup group, CancellationToken ct = default)
    {
        group.WriteId = Guid.NewGuid().ToString("N");
        _groups[group.Id] = Store(group);
        return Task.CompletedTask;
    }

    public Task<bool> TryReplaceAsync(ScimGroup group, CancellationToken ct = default)
    {
        group.WriteId = Guid.NewGuid().ToString("N");
        var next = Store(group);
        while (_groups.TryGetValue(group.Id, out var current))
        {
            if (_groups.TryUpdate(group.Id, next, current))
                return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }

    public Task<bool> TryUpdateAsync(ScimGroup group, CancellationToken ct = default)
    {
        group.WriteId = Guid.NewGuid().ToString("N");
        var next = Store(group);
        if (!_groups.TryGetValue(group.Id, out var current) || current.ConcurrencyToken != group.ConcurrencyToken
            || !_groups.TryUpdate(group.Id, next, current))
        {
            return Task.FromResult(false);
        }

        group.ConcurrencyToken = next.ConcurrencyToken;
        return Task.FromResult(true);
    }

    public Task DeleteAsync(string groupId, CancellationToken ct = default)
    {
        _groups.TryRemove(groupId, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryRoleStore : IRoleStore
{
    private readonly ConcurrentDictionary<string, Role> _roles = new();

    public Task<Role?> GetAsync(string roleId, CancellationToken ct = default)
        => Task.FromResult(_roles.GetValueOrDefault(roleId));

    public Task<Role?> GetByNameAsync(string name, CancellationToken ct = default)
    {
        var role = _roles.Values.FirstOrDefault(r =>
            string.Equals(r.Name, name, StringComparison.Ordinal));
        return Task.FromResult(role);
    }

    public Task<IReadOnlyList<Role>> ListAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Role>>(_roles.Values.OrderBy(r => r.CreatedAt).ToList());

    public Task CreateAsync(Role role, CancellationToken ct = default)
    {
        _roles[role.Id] = role;
        return Task.CompletedTask;
    }

    public Task UpdateAsync(Role role, CancellationToken ct = default)
    {
        _roles[role.Id] = role;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string roleId, CancellationToken ct = default)
    {
        _roles.TryRemove(roleId, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryBrandingSetStore : IBrandingSetStore
{
    // Ordinal, as every shipped store compares set names.
    private readonly ConcurrentDictionary<string, BrandingSet> _sets = new(StringComparer.Ordinal);

    /// <summary>How many of the next reads miss, as a read does that another writer's create overtakes.</summary>
    public int StaleReads { get; set; }

    public Task<BrandingSet?> GetAsync(string name, CancellationToken ct = default)
    {
        if (StaleReads > 0)
        {
            StaleReads--;
            return Task.FromResult<BrandingSet?>(null);
        }

        return Task.FromResult(_sets.GetValueOrDefault(name));
    }

    public Task<IReadOnlyList<BrandingSet>> ListAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<BrandingSet>>(_sets.Values.OrderBy(s => s.Name, StringComparer.Ordinal).ToList());

    public Task<bool> CreateAsync(BrandingSet set, CancellationToken ct = default)
        => Task.FromResult(_sets.TryAdd(set.Name, set));

    public Task UpdateAsync(BrandingSet set, CancellationToken ct = default)
    {
        _sets[set.Name] = set;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string name, CancellationToken ct = default)
    {
        _sets.TryRemove(name, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryScopeStore : IScopeStore
{
    private readonly ConcurrentDictionary<string, Scope> _scopes = new(StringComparer.OrdinalIgnoreCase);

    public Task<Scope?> GetAsync(string name, CancellationToken ct = default)
        => Task.FromResult(_scopes.GetValueOrDefault(name));

    public Task<IReadOnlyList<Scope>> ListAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Scope>>(_scopes.Values.OrderBy(s => s.Name).ToList());

    public Task CreateAsync(Scope scope, CancellationToken ct = default)
    {
        _scopes[scope.Name] = scope;
        return Task.CompletedTask;
    }

    public Task UpdateAsync(Scope scope, CancellationToken ct = default)
    {
        _scopes[scope.Name] = scope;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string name, CancellationToken ct = default)
    {
        _scopes.TryRemove(name, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryRevokedTokenStore : IRevokedTokenStore
{
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, bool Won)> _revoked = new();

    public Task AddAsync(string jti, DateTimeOffset expiresAt, string? clientId = null, CancellationToken ct = default)
    {
        _revoked[jti] = (expiresAt, Won: true);
        return Task.CompletedTask;
    }

    public Task<bool> IsRevokedAsync(string jti, CancellationToken ct = default)
    {
        if (_revoked.TryGetValue(jti, out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow)
            return Task.FromResult(true);
        return Task.FromResult(false);
    }

    /// <summary>
    /// Atomic here for the same reason it is atomic in every real backend: the interface default is a
    /// read then a write, and a test double that used it would let a replay through and call it a
    /// pass.
    /// </summary>
    public Task<bool> TryClaimOnceAsync(
        string key, DateTimeOffset expiresAt, string? clientId = null, CancellationToken ct = default)
    {
        var claimed = _revoked.AddOrUpdate(
            key,
            _ => (expiresAt, Won: true),
            (_, existing) => existing.ExpiresAt > DateTimeOffset.UtcNow
                ? (existing.ExpiresAt, Won: false)   // still live — a genuine replay
                : (expiresAt, Won: true));           // lapsed — reclaimable

        return Task.FromResult(claimed.Won);
    }
}

public sealed class InMemoryAgentProfileStore : IAgentProfileStore
{
    private readonly ConcurrentDictionary<string, AgentProfile> _profiles = new(StringComparer.Ordinal);

    public Task<AgentProfile?> GetAsync(string clientId, CancellationToken ct = default)
        => Task.FromResult(_profiles.GetValueOrDefault(clientId));

    public Task<IReadOnlyList<AgentProfile>> GetAllAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AgentProfile>>(_profiles.Values.OrderBy(p => p.ClientId).ToList());

    public Task UpsertAsync(AgentProfile profile, CancellationToken ct = default)
    {
        _profiles[profile.ClientId] = profile;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string clientId, CancellationToken ct = default)
    {
        _profiles.TryRemove(clientId, out _);
        return Task.CompletedTask;
    }
}

/// <summary>
/// A WRITABLE group→role mapping store, for tests that need mappings to exist.
/// </summary>
/// <remarks>
/// The production default (<c>InMemoryScimGroupRoleMappingStore</c>) refuses writes on purpose: it is
/// process-local with no cross-node invalidation, so a revoked mapping would keep granting its role
/// on every node that missed the removal, and it decides authorization on the token-issuance path.
/// Tests still need to populate mappings to exercise the resolver, so the writable version lives
/// here rather than being the shipped default.
/// </remarks>
public sealed class WritableScimGroupRoleMappingStore : IScimGroupRoleMappingStore
{
    private readonly ConcurrentDictionary<string, ScimGroupRoleMapping> _map = new(StringComparer.Ordinal);

    private static string Key(string groupId, string role) => $"{groupId} {role}";

    public Task<IReadOnlyList<ScimGroupRoleMapping>> GetAllAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ScimGroupRoleMapping>>(_map.Values.ToList());

    public Task SetAsync(ScimGroupRoleMapping mapping, CancellationToken ct = default)
    {
        _map[Key(mapping.GroupId, mapping.Role)] = mapping;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string groupId, string role, CancellationToken ct = default)
    {
        _map.TryRemove(Key(groupId, role), out _);
        return Task.CompletedTask;
    }
}

/// <summary>
/// In-memory <see cref="IRateLimitCounterStore"/>. Increments through
/// <see cref="ConcurrentDictionary{TKey,TValue}.AddOrUpdate(TKey,System.Func{TKey,TValue},System.Func{TKey,TValue,TValue})"/>,
/// which is atomic — a double that lost updates would let a test pass against a limiter that cannot count.
/// </summary>
public sealed class InMemoryRateLimitCounterStore : IRateLimitCounterStore
{
    private readonly ConcurrentDictionary<string, long> _counters = new(StringComparer.Ordinal);

    /// <summary>Every bucket key incremented, in order, so a test can assert on the window arithmetic.</summary>
    public ConcurrentBag<string> Keys { get; } = [];

    /// <summary>The expiry each increment recorded, keyed by bucket.</summary>
    public ConcurrentDictionary<string, DateTimeOffset> Expiries { get; } = new(StringComparer.Ordinal);

    /// <summary>Set to make every increment throw, for the store-fault path.</summary>
    public bool Fail { get; set; }

    public async Task<long> IncrementAsync(string bucketKey, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        if (Fail) throw new InvalidOperationException("counter store is unavailable");

        // Yields before touching the counter, so this double behaves like the round trip every real
        // backend makes. Completing synchronously would serialise concurrent callers onto one thread and
        // make any test of contention vacuous — a non-atomic increment would pass it.
        await Task.Yield();
        ct.ThrowIfCancellationRequested();

        Keys.Add(bucketKey);
        Expiries[bucketKey] = expiresAt;
        return _counters.AddOrUpdate(bucketKey, 1, (_, current) => current + 1);
    }
}
