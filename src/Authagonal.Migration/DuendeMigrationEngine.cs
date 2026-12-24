using System.Collections.Concurrent;
using System.Security.Cryptography;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Migration;

/// <summary>
/// Copies a Duende IdentityServer SQL database into Authagonal's stores, one pass per entity kind.
/// Every pass is wrapped so a failure is reported and skipped rather than aborting the copy, and
/// every store write is gated on <see cref="DuendeMigrationOptions.DryRun"/> — a dry run walks the
/// whole source and produces the full report without writing anything.
///
/// Product-agnostic by design: writes stores directly, so host provisioning callbacks never fire
/// for migrated users. Ids are preserved verbatim (a Duende <c>sub</c> is the Authagonal user id).
/// </summary>
public sealed class DuendeMigrationEngine(
    DuendeMigrationStores stores,
    ISecretProvider secretProvider,
    RecoveryCodeService recoveryCodes,
    ILogger<DuendeMigrationEngine>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<DuendeMigrationEngine>.Instance;

    // Entities this run created — so the ApiResources flatten only mutates migration-created
    // clients/scopes and leaves config-seeded ones (which win) untouched.
    private readonly HashSet<string> _createdClientIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _createdScopeNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _deletedUserIds = new(StringComparer.Ordinal);

    public async Task<DuendeMigrationReport> RunAsync(DuendeMigrationOptions options, CancellationToken ct = default)
    {
        _createdClientIds.Clear();
        _createdScopeNames.Clear();
        _deletedUserIds.Clear();

        var connectionString = options.Source.ConnectionString
            ?? throw new InvalidOperationException("Migration:Source:ConnectionString is required.");

        var report = new DuendeMigrationReport { DryRun = options.DryRun };
        var now = DateTimeOffset.UtcNow;

        await using var sql = new SqlConnection(connectionString);
        await sql.OpenAsync(ct);

        // 1. Validate — inventory + findings. The whole of a dry run's value.
        await RunPass(report, "Validate", () => ValidateAsync(sql, report, ct));

        // 2. Scopes (ApiScopes + IdentityResources).
        await RunPass(report, "Scopes", async () =>
        {
            await MigrateScopesAsync(sql, "ApiScopes", options, report, now, ct);
            await MigrateScopesAsync(sql, "IdentityResources", options, report, now, ct);
        });

        // 3. Clients.
        if (options.MigrateClients)
            await RunPass(report, "Clients", () => MigrateClientsAsync(sql, options, report, ct));

        // 4. ApiResources flatten (audiences → clients, claims → scopes).
        await RunPass(report, "ApiResources", () => FlattenApiResourcesAsync(sql, options, report, ct));

        // 5. Roles (+ id→name map for the users pass).
        var roleIdToName = new Dictionary<string, string>(StringComparer.Ordinal);
        await RunPass(report, "Roles", () => MigrateRolesAsync(sql, options, roleIdToName, report, now, ct));

        // 6. Users.
        var usersOk = await RunPass(report, "Users", () => MigrateUsersAsync(sql, options, roleIdToName, report, now, ct));

        // 7. External logins. Keyed on user id and never checks the user exists, so after a failed Users pass
        // it would write logins for users this run did not create. Same for MFA and refresh tokens below.
        if (usersOk)
            await RunPass(report, "ExternalLogins", () => MigrateExternalLoginsAsync(sql, options, report, ct));
        else
            SkipPassAfterUsersFailure(report, "ExternalLogins");

        // 8. MFA (TOTP + recovery codes).
        if (usersOk)
            await RunPass(report, "Mfa", () => MigrateMfaAsync(sql, options, report, now, ct));
        else
            SkipPassAfterUsersFailure(report, "Mfa");

        // 9. SAML/OIDC providers + SSO domains.
        await RunPass(report, "Providers", () => MigrateProvidersAsync(sql, options, report, ct));

        // 10. Refresh tokens (opt-in, default off).
        if (options.MigrateRefreshTokens)
        {
            if (usersOk)
                await RunPass(report, "RefreshTokens", () => MigrateRefreshTokensAsync(sql, options, report, ct));
            else
                SkipPassAfterUsersFailure(report, "RefreshTokens");
        }

        return report;
    }

    /// <returns>True when the pass ran to the end, false when it threw and the error was recorded.</returns>
    private async Task<bool> RunPass(DuendeMigrationReport report, string name, Func<Task> body)
    {
        try
        {
            _logger.LogInformation("Duende migration pass '{Pass}' starting", name);
            await body();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Duende migration pass '{Pass}' failed", name);
            report.Errors.Add($"{name}: {ex.Message}");
            return false;
        }
    }

    private void SkipPassAfterUsersFailure(DuendeMigrationReport report, string name)
    {
        _logger.LogWarning("Duende migration pass '{Pass}' skipped because the Users pass failed", name);
        report.Errors.Add($"{name}: skipped because the Users pass failed, so nothing was written for it; fix the Users error and rerun.");
    }

    /// <summary>
    /// Writes an independent set of entities with bounded concurrency. The high-volume passes read
    /// their rows sequentially (one forward-only SQL reader) then fan the writes out through here —
    /// entities have no referential integrity, so the only bound is Azure Table throughput.
    /// </summary>
    private Task ForEachAsync<T>(IReadOnlyList<T> items, DuendeMigrationOptions options, Func<T, Task> body, CancellationToken ct)
    {
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, options.MaxDegreeOfParallelism),
            CancellationToken = ct,
        };
        return Parallel.ForEachAsync(items, parallelOptions, async (item, _) => await body(item));
    }

    // ---------------------------------------------------------------------------
    // 1. Validate
    // ---------------------------------------------------------------------------
    private static async Task ValidateAsync(SqlConnection sql, DuendeMigrationReport report, CancellationToken ct)
    {
        await using (var cmd = sql.CreateCommand())
        {
            cmd.CommandText = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_NAME";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                report.TablesFound.Add(reader.GetString(0));
        }

        if (!report.TablesFound.Contains("AspNetUsers") && !report.TablesFound.Contains("Clients"))
        {
            report.Warnings.Add("Neither 'AspNetUsers' nor 'Clients' found — does not look like a Duende IdentityServer database.");
            return;
        }

        if (await sql.TableExistsAsync("AspNetUsers", ct))
        {
            // Duplicate / null emails (prod has neither; a drift would break the users pass).
            await using (var cmd = sql.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT LOWER(Email) AS e, COUNT(*) AS c
                    FROM AspNetUsers WHERE Email IS NOT NULL
                    GROUP BY LOWER(Email) HAVING COUNT(*) > 1
                    """;
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    report.Warnings.Add($"Duplicate email '{reader.GetString(0)}' × {reader.GetInt32(1)} — later rows may collide.");
            }

            await using (var cmd = sql.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM AspNetUsers WHERE Email IS NULL OR Email = ''";
                var nullEmails = (int)(await cmd.ExecuteScalarAsync(ct))!;
                if (nullEmails > 0)
                    report.Warnings.Add($"{nullEmails} user(s) with null/empty Email — will fall back to UserName.");
            }

            // 2FA-enabled users with no AuthenticatorKey token (correctness check; prod has zero MFA).
            if (await sql.TableExistsAsync("AspNetUserTokens", ct))
            {
                await using var cmd = sql.CreateCommand();
                cmd.CommandText = """
                    SELECT COUNT(*) FROM AspNetUsers u
                    WHERE u.TwoFactorEnabled = 1
                      AND NOT EXISTS (SELECT 1 FROM AspNetUserTokens t WHERE t.UserId = u.Id AND t.Name = 'AuthenticatorKey')
                    """;
                var count = (int)(await cmd.ExecuteScalarAsync(ct))!;
                if (count > 0)
                    report.Warnings.Add($"{count} user(s) have TwoFactorEnabled but no AuthenticatorKey — MFA cannot be migrated for them.");
            }
        }
    }

    // ---------------------------------------------------------------------------
    // 2. Scopes
    // ---------------------------------------------------------------------------
    private async Task MigrateScopesAsync(
        SqlConnection sql, string table, DuendeMigrationOptions options,
        DuendeMigrationReport report, DateTimeOffset now, CancellationToken ct)
    {
        if (!await sql.TableExistsAsync(table, ct))
            return;

        var existing = (await stores.Scopes.ListAsync(ct)).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var scopes = new List<(int Id, Scope Scope, bool Enabled)>();
        await using (var cmd = sql.CreateCommand())
        {
            cmd.CommandText = $"SELECT Id, Name, DisplayName, Description, Required, Emphasize, ShowInDiscoveryDocument, Enabled FROM {table}";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var name = reader.GetString(1);
                if (existing.Contains(name)) { report.ScopesSkipped++; continue; }

                scopes.Add((
                    reader.GetInt32(0),
                    new Scope
                    {
                        Name = name,
                        DisplayName = reader.IsDBNull(2) ? null : reader.GetString(2),
                        Description = reader.IsDBNull(3) ? null : reader.GetString(3),
                        Required = !reader.IsDBNull(4) && reader.GetBoolean(4),
                        Emphasize = !reader.IsDBNull(5) && reader.GetBoolean(5),
                        ShowInDiscoveryDocument = reader.IsDBNull(6) || reader.GetBoolean(6),
                        CreatedAt = now,
                    },
                    reader.IsDBNull(7) || reader.GetBoolean(7)));
            }
        }

        // Scope claims.
        var claimsTable = table == "ApiScopes" ? "ApiScopeClaims" : "IdentityResourceClaims";
        var claimsFk = table == "ApiScopes" ? "ScopeId" : "IdentityResourceId";
        if (await sql.TableExistsAsync(claimsTable, ct))
        {
            var claimsById = new Dictionary<int, List<string>>();
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = $"SELECT {claimsFk}, Type FROM {claimsTable}";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var sid = reader.GetInt32(0);
                if (!claimsById.TryGetValue(sid, out var list))
                    claimsById[sid] = list = [];
                if (!reader.IsDBNull(1)) list.Add(reader.GetString(1));
            }
            foreach (var entry in scopes)
                if (claimsById.TryGetValue(entry.Id, out var list))
                    entry.Scope.UserClaims = list;
        }

        foreach (var (_, scope, enabled) in scopes)
        {
            if (!enabled) { report.ScopesSkipped++; continue; }
            if (!options.DryRun) await stores.Scopes.CreateAsync(scope, ct);
            _createdScopeNames.Add(scope.Name);
            report.ScopesCreated++;
        }
    }

    // ---------------------------------------------------------------------------
    // 3. Clients
    // ---------------------------------------------------------------------------
    private async Task MigrateClientsAsync(
        SqlConnection sql, DuendeMigrationOptions options, DuendeMigrationReport report, CancellationToken ct)
    {
        if (!await sql.TableExistsAsync("Clients", ct))
            return;

        var clients = new Dictionary<int, OAuthClient>();
        await using (var cmd = sql.CreateCommand())
        {
            cmd.CommandText = """
                SELECT Id, ClientId, ClientName, Description, ClientUri, LogoUri, Enabled,
                       RequirePkce, RequireClientSecret,
                       AllowOfflineAccess, AlwaysIncludeUserClaimsInIdToken, RequireConsent,
                       AccessTokenLifetime, IdentityTokenLifetime, AuthorizationCodeLifetime,
                       AbsoluteRefreshTokenLifetime, SlidingRefreshTokenLifetime,
                       RefreshTokenUsage, RefreshTokenExpiration,
                       FrontChannelLogoutUri, FrontChannelLogoutSessionRequired,
                       BackChannelLogoutUri, BackChannelLogoutSessionRequired,
                       DeviceCodeLifetime
                FROM Clients
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var pkId = reader.GetInt32(0);
                // Duende RefreshTokenExpiration: 0 = Sliding, 1 = Absolute (inverted from our enum).
                var duendeRte = reader.IsDBNull(18) ? 1 : reader.GetInt32(18);
                clients[pkId] = new OAuthClient
                {
                    ClientId = reader.GetString(1),
                    ClientName = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    Description = reader.IsDBNull(3) ? null : reader.GetString(3),
                    ClientUri = reader.IsDBNull(4) ? null : reader.GetString(4),
                    LogoUri = reader.IsDBNull(5) ? null : reader.GetString(5),
                    Enabled = reader.IsDBNull(6) || reader.GetBoolean(6),
                    RequirePkce = !reader.IsDBNull(7) && reader.GetBoolean(7),
                    RequireClientSecret = reader.IsDBNull(8) || reader.GetBoolean(8),
                    AllowOfflineAccess = !reader.IsDBNull(9) && reader.GetBoolean(9),
                    AlwaysIncludeUserClaimsInIdToken = !reader.IsDBNull(10) && reader.GetBoolean(10),
                    RequireConsent = !reader.IsDBNull(11) && reader.GetBoolean(11),
                    AccessTokenLifetimeSeconds = reader.IsDBNull(12) ? 1800 : reader.GetInt32(12),
                    IdentityTokenLifetimeSeconds = reader.IsDBNull(13) ? 300 : reader.GetInt32(13),
                    AuthorizationCodeLifetimeSeconds = reader.IsDBNull(14) ? 300 : reader.GetInt32(14),
                    AbsoluteRefreshTokenLifetimeSeconds = reader.IsDBNull(15) ? 2592000 : reader.GetInt32(15),
                    SlidingRefreshTokenLifetimeSeconds = reader.IsDBNull(16) ? 1296000 : reader.GetInt32(16),
                    RefreshTokenUsage = (!reader.IsDBNull(17) && reader.GetInt32(17) == 1) ? RefreshTokenUsage.OneTime : RefreshTokenUsage.ReUse,
                    RefreshTokenExpiration = duendeRte == 0 ? RefreshTokenExpiration.Sliding : RefreshTokenExpiration.Absolute,
                    FrontChannelLogoutUri = reader.IsDBNull(19) ? null : reader.GetString(19),
                    FrontChannelLogoutSessionRequired = reader.IsDBNull(20) || reader.GetBoolean(20),
                    BackChannelLogoutUri = reader.IsDBNull(21) ? null : reader.GetString(21),
                    BackChannelLogoutSessionRequired = reader.IsDBNull(22) || reader.GetBoolean(22),
                    DeviceCodeLifetimeSeconds = reader.IsDBNull(23) ? 300 : reader.GetInt32(23),
                };
            }
        }

        await FillClientSecretsAsync(sql, clients, report, ct);
        await FillClientChildAsync(sql, "ClientGrantTypes", "GrantType", clients, (c, v) => c.AllowedGrantTypes.Add(v), ct);
        await FillClientChildAsync(sql, "ClientScopes", "Scope", clients, (c, v) => c.AllowedScopes.Add(v), ct);
        await FillClientChildAsync(sql, "ClientRedirectUris", "RedirectUri", clients, (c, v) => c.RedirectUris.Add(v), ct);
        await FillClientChildAsync(sql, "ClientPostLogoutRedirectUris", "PostLogoutRedirectUri", clients, (c, v) => c.PostLogoutRedirectUris.Add(v), ct);
        await FillClientChildAsync(sql, "ClientCorsOrigins", "Origin", clients, (c, v) => c.AllowedCorsOrigins.Add(v), ct);

        foreach (var client in clients.Values)
        {
            // Seed wins: a config-seeded client of the same id is left untouched.
            if (await stores.Clients.GetAsync(client.ClientId, ct) is not null)
            {
                report.ClientsSkipped++;
                continue;
            }

            if (!options.DryRun) await stores.Clients.UpsertAsync(client, ct);
            _createdClientIds.Add(client.ClientId);
            report.ClientsCreated++;
        }
    }

    private static async Task FillClientSecretsAsync(
        SqlConnection sql, Dictionary<int, OAuthClient> clients, DuendeMigrationReport report, CancellationToken ct)
    {
        if (!await sql.TableExistsAsync("ClientSecrets", ct))
            return;

        var now = DateTime.UtcNow;
        var expiredSkipped = 0;
        var untaggedSkipped = 0;

        await using var cmd = sql.CreateCommand();
        cmd.CommandText = "SELECT ClientId, Value, Expiration FROM ClientSecrets";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var cid = reader.GetInt32(0);
            if (reader.IsDBNull(1) || !clients.TryGetValue(cid, out var client)) continue;
            if (!reader.IsDBNull(2) && reader.GetDateTime(2) <= now) { expiredSkipped++; continue; }

            var tagged = DuendeMappings.TagClientSecret(reader.GetString(1));
            if (tagged is null) { untaggedSkipped++; continue; }
            client.ClientSecretHashes.Add(tagged);
        }

        if (expiredSkipped > 0)
            report.Warnings.Add($"{expiredSkipped} client secret(s) skipped — expired at source. Rotate post-migration.");
        if (untaggedSkipped > 0)
            report.Warnings.Add($"{untaggedSkipped} client secret(s) skipped — not a recognized SHA-256/512 digest length. Re-seed those secrets.");
    }

    private static async Task FillClientChildAsync(
        SqlConnection sql, string table, string column,
        Dictionary<int, OAuthClient> clients, Action<OAuthClient, string> add, CancellationToken ct)
    {
        if (!await sql.TableExistsAsync(table, ct))
            return;

        await using var cmd = sql.CreateCommand();
        cmd.CommandText = $"SELECT ClientId, {column} FROM {table}";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var cid = reader.GetInt32(0);
            if (reader.IsDBNull(1) || !clients.TryGetValue(cid, out var client)) continue;
            add(client, reader.GetString(1));
        }
    }

    // ---------------------------------------------------------------------------
    // 4. ApiResources flatten
    // ---------------------------------------------------------------------------
    private async Task FlattenApiResourcesAsync(
        SqlConnection sql, DuendeMigrationOptions options, DuendeMigrationReport report, CancellationToken ct)
    {
        if (!await sql.TableExistsAsync("ApiResources", ct))
            return;

        var resources = new Dictionary<int, (string Name, bool Enabled)>();
        await using (var cmd = sql.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Name, Enabled FROM ApiResources";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var name = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (string.IsNullOrEmpty(name)) continue;
                resources[reader.GetInt32(0)] = (name, reader.IsDBNull(2) || reader.GetBoolean(2));
            }
        }
        if (resources.Count == 0) return;

        var claimsByResource = await LoadIntStringMapAsync(sql, "ApiResourceClaims", "ApiResourceId", "Type", ct);
        var scopesByResource = await LoadIntStringMapAsync(sql, "ApiResourceScopes", "ApiResourceId", "Scope", ct);

        var liveClients = await stores.Clients.GetAllAsync(ct);
        var liveScopes = await stores.Scopes.ListAsync(ct);
        var scopesByName = liveScopes.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);

        var dirtyClients = new HashSet<OAuthClient>();
        var dirtyScopes = new HashSet<Scope>();

        foreach (var (rid, (name, enabled)) in resources)
        {
            if (!enabled)
            {
                report.Warnings.Add($"ApiResource '{name}' skipped — disabled at source.");
                report.ApiResourcesSkipped++;
                continue;
            }

            var memberScopes = scopesByResource.TryGetValue(rid, out var names) ? names : [];

            // Claims → member scopes (only migration-created scopes; seeded scopes win).
            if (claimsByResource.TryGetValue(rid, out var claimTypes) && claimTypes.Count > 0)
            {
                foreach (var scopeName in memberScopes)
                {
                    if (!_createdScopeNames.Contains(scopeName)) continue;
                    if (!scopesByName.TryGetValue(scopeName, out var scope)) continue;
                    var before = scope.UserClaims.Count;
                    foreach (var t in claimTypes)
                        if (!scope.UserClaims.Contains(t, StringComparer.Ordinal))
                            scope.UserClaims.Add(t);
                    if (scope.UserClaims.Count != before) dirtyScopes.Add(scope);
                }
            }

            // Audience → migration-created clients requesting a member scope.
            foreach (var client in liveClients)
            {
                if (!_createdClientIds.Contains(client.ClientId)) continue;
                if (!client.AllowedScopes.Any(s => memberScopes.Contains(s, StringComparer.OrdinalIgnoreCase))) continue;
                if (client.Audiences.Contains(name, StringComparer.Ordinal)) continue;
                client.Audiences.Add(name);
                dirtyClients.Add(client);
            }

            report.ApiResourcesFlattened++;
        }

        // Every migrated client is held to its declaration, now that the flattening above has determined what
        // that declaration is.
        //
        // AudiencesDeclared exists so a client is bound by the audiences it names, with the permissive reading
        // kept only "for rows that predate this flag" — and OAuthClient's own remarks say "Every surface that
        // creates a client does accept audiences, so… New clients carry it". This surface creates clients and
        // did not set it, so every client a migration produced sat permanently on the permissive reading: on a
        // freshly migrated deployment, anyone able to drive an authorization request for a client could append
        // `&resource=https://anything` and receive a tenant-signed token whose `aud` was that string.
        //
        // Set HERE rather than at construction, because at construction the audiences are not known yet — the
        // ApiResource flattening above is what fills them, so declaring earlier would declare an empty set for
        // every client and refuse `resource` outright. A client that legitimately ends with no audiences is
        // still held to that, which is the intended meaning, and the count is reported so an operator can see
        // how many clients will now refuse a `resource` parameter rather than discovering it from a ticket.
        foreach (var client in liveClients)
        {
            if (!_createdClientIds.Contains(client.ClientId)) continue;
            if (client.AudiencesDeclared) continue;

            client.AudiencesDeclared = true;
            dirtyClients.Add(client);

            if (client.Audiences.Count == 0)
                report.ClientsWithNoDeclaredAudience++;
        }

        if (report.ClientsWithNoDeclaredAudience > 0)
        {
            report.Warnings.Add(
                $"{report.ClientsWithNoDeclaredAudience} migrated client(s) reference no ApiResource, so they "
                + "declare no audience and will refuse a `resource` parameter. If one of them legitimately "
                + "names a resource, add it to that client's Audiences.");
        }

        if (!options.DryRun)
        {
            foreach (var scope in dirtyScopes) await stores.Scopes.UpdateAsync(scope, ct);
            foreach (var client in dirtyClients) await stores.Clients.UpsertAsync(client, ct);
        }
    }

    private static async Task<Dictionary<int, List<string>>> LoadIntStringMapAsync(
        SqlConnection sql, string table, string keyCol, string valueCol, CancellationToken ct)
    {
        var map = new Dictionary<int, List<string>>();
        if (!await sql.TableExistsAsync(table, ct))
            return map;

        await using var cmd = sql.CreateCommand();
        cmd.CommandText = $"SELECT {keyCol}, {valueCol} FROM {table}";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(1)) continue;
            var key = reader.GetInt32(0);
            if (!map.TryGetValue(key, out var list))
                map[key] = list = [];
            list.Add(reader.GetString(1));
        }
        return map;
    }

    // ---------------------------------------------------------------------------
    // 5. Roles
    // ---------------------------------------------------------------------------
    private async Task MigrateRolesAsync(
        SqlConnection sql, DuendeMigrationOptions options, Dictionary<string, string> idToName,
        DuendeMigrationReport report, DateTimeOffset now, CancellationToken ct)
    {
        if (!await sql.TableExistsAsync("AspNetRoles", ct))
            return;

        var existing = (await stores.Roles.ListAsync(ct)).Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var toCreate = new List<Role>();
        await using (var cmd = sql.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Name FROM AspNetRoles WHERE Name IS NOT NULL";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetString(0);
                var name = reader.GetString(1);
                idToName[id] = name;
                if (existing.Contains(name)) { report.RolesSkipped++; continue; }
                toCreate.Add(new Role { Id = Guid.NewGuid().ToString("N"), Name = name, CreatedAt = now });
            }
        }

        foreach (var role in toCreate)
        {
            if (!options.DryRun) await stores.Roles.CreateAsync(role, ct);
            report.RolesCreated++;
        }
    }

    // ---------------------------------------------------------------------------
    // 6. Users
    // ---------------------------------------------------------------------------
    private async Task MigrateUsersAsync(
        SqlConnection sql, DuendeMigrationOptions options, Dictionary<string, string> roleIdToName,
        DuendeMigrationReport report, DateTimeOffset now, CancellationToken ct)
    {
        if (!await sql.TableExistsAsync("AspNetUsers", ct))
            return;

        // user → role names
        var userRoles = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (await sql.TableExistsAsync("AspNetUserRoles", ct))
        {
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = "SELECT UserId, RoleId FROM AspNetUserRoles";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var uid = reader.GetString(0);
                if (!roleIdToName.TryGetValue(reader.GetString(1), out var rname)) continue;
                if (!userRoles.TryGetValue(uid, out var list))
                    userRoles[uid] = list = [];
                list.Add(rname);
            }
        }

        // user → claims
        var userClaims = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (await sql.TableExistsAsync("AspNetUserClaims", ct))
        {
            await using var cmd = sql.CreateCommand();
            // Claim-Id order, so when two rows name the same claim type the later row is the one read last.
            cmd.CommandText = "SELECT UserId, ClaimType, ClaimValue FROM AspNetUserClaims ORDER BY Id";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
                var uid = reader.GetString(0);
                if (!userClaims.TryGetValue(uid, out var map))
                    userClaims[uid] = map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                // Claim types equal but for case are one claim: the last row, spelling and value both, wins.
                var claimType = reader.GetString(1);
                map.Remove(claimType);
                map[claimType] = reader.IsDBNull(2) ? "" : reader.GetString(2);
            }
        }

        // Read + fold every user sequentially (single forward-only reader) into a work list; validation
        // and empty-email skips happen here on the reader thread. The writes then fan out below.
        var toWrite = new List<AuthUser>();

        // Optional AspNetUsers columns (IdentityExpress-style user state). Appended to the SELECT only
        // when the source has them; a vanilla Duende schema reads exactly the 12 columns it always did.
        var userColumns = await sql.GetColumnNamesAsync("AspNetUsers", ct);
        var optionalColumns = OptionalUserColumns.Where(userColumns.ContainsKey).ToList();
        report.UserStateColumns.AddRange(optionalColumns.Where(UserStateColumnNames.Contains).Select(c => userColumns[c]));

        await using (var cmd = sql.CreateCommand())
        {
            cmd.CommandText = """
                SELECT Id, UserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash,
                       SecurityStamp, PhoneNumber, TwoFactorEnabled, LockoutEnd, LockoutEnabled, AccessFailedCount
                """
                + string.Concat(optionalColumns.Select(c => $", [{userColumns[c]}]"))
                + "\nFROM AspNetUsers";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            // Optional columns are looked up by name, never by a guessed ordinal.
            var optionalOrdinals = optionalColumns.ToDictionary(c => c, c => reader.GetOrdinal(userColumns[c]), StringComparer.OrdinalIgnoreCase);
            // Check the column types once, before the first row, rather than failing on whichever row is read first.
            ValidateOptionalColumnTypes(reader, optionalOrdinals, report);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetString(0);
                if (!DuendeMappings.IsValidUserId(id))
                {
                    report.InvalidUserIds.Add(id);
                    report.UsersSkipped++;
                    continue;
                }

                var email = reader.GetStringOrNull(2) ?? reader.GetStringOrNull(1) ?? "";
                if (string.IsNullOrWhiteSpace(email)) { report.UsersSkipped++; continue; }

                var user = new AuthUser
                {
                    Id = id,
                    Email = email,
                    NormalizedEmail = reader.GetStringOrNull(3) ?? email.ToUpperInvariant(),
                    EmailConfirmed = !reader.IsDBNull(4) && reader.GetBoolean(4),
                    PasswordHash = reader.GetStringOrNull(5),        // null is fine: external-SSO-only users
                    SecurityStamp = reader.GetStringOrNull(6) ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                    Phone = reader.GetStringOrNull(7),
                    MfaEnabled = !reader.IsDBNull(8) && reader.GetBoolean(8),
                    // AspNetUsers.LockoutEnd is datetimeoffset(7); read as such and keep the source offset.
                    LockoutEnd = reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
                    LockoutEnabled = !reader.IsDBNull(10) && reader.GetBoolean(10),
                    AccessFailedCount = reader.IsDBNull(11) ? 0 : reader.GetInt32(11),
                    CreatedAt = now,
                    IsActive = true,
                };

                if (userRoles.TryGetValue(id, out var roles)) user.Roles = roles;
                if (userClaims.TryGetValue(id, out var claims)) DuendeMappings.ApplyClaims(user, claims, overwrite: true);

                ApplyOptionalUserColumns(user, reader, optionalOrdinals, report);
                toWrite.Add(user);
            }
        }

        if (options.DryRun)
        {
            report.UsersCreated += toWrite.Count;
            return;
        }

        var created = 0;
        var updated = 0;
        var skipped = 0;
        await ForEachAsync(toWrite, options, async user =>
        {
            try
            {
                await stores.Users.CreateAsync(user, ct);
                Interlocked.Increment(ref created);
            }
            catch (Azure.RequestFailedException ex) when (ex.Status == 409)
            {
                if (options.UsersMode == UsersMode.Upsert)
                {
                    try
                    {
                        await stores.Users.UpdateAsync(user, ct);
                        Interlocked.Increment(ref updated);
                    }
                    catch (UserNotFoundException)
                    {
                        _deletedUserIds[user.Id] = 0;
                        Interlocked.Increment(ref skipped);
                    }
                }
                else
                {
                    Interlocked.Increment(ref skipped);
                }
            }
        }, ct);

        report.UsersCreated += created;
        report.UsersUpdated += updated;
        report.UsersSkipped += skipped;
        foreach (var id in _deletedUserIds.Keys)
            report.Warnings.Add($"User '{id}': deleted while the migration was updating it — skipped, with its logins, MFA and refresh tokens.");
    }

    private static readonly DateTime TableStorageMinDate = new(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Optional AspNetUsers columns carried when present (the Drawboard / IdentityExpress-style schema).
    private static readonly string[] UserStateColumnNames = ["FirstName", "LastName", "IsBlocked", "IsDeleted", "DateCreated"];
    private static readonly string[] OptionalUserColumns = [.. UserStateColumnNames, "ChangePassword", "PhoneNumberConfirmed"];

    /// <summary>
    /// Checks the optional columns' types once, before any row is read. A flag column (IsBlocked/IsDeleted)
    /// must be bit or an integral/decimal number; anything else throws, naming the column and its CLR type,
    /// because a blocked/deleted flag that cannot be read must fail the pass rather than let the user come
    /// across active. A DateCreated that is not a date type is dropped from <paramref name="ordinals"/> with
    /// one warning for the run, leaving every CreatedAt at the migration time.
    /// </summary>
    private static void ValidateOptionalColumnTypes(
        SqlDataReader reader, Dictionary<string, int> ordinals, DuendeMigrationReport report)
    {
        foreach (var flag in new[] { "IsBlocked", "IsDeleted", "ChangePassword", "PhoneNumberConfirmed" })
        {
            if (!ordinals.TryGetValue(flag, out var o)) continue;
            var type = reader.GetFieldType(o);
            if (!IsFlagType(type))
                throw new InvalidOperationException(
                    $"AspNetUsers.{flag} has type {type.Name}, which cannot be read as a user-state flag " +
                    "(expected bit or an integer type). Refusing to migrate users with an unreadable flag as if it were clear.");
        }

        if (ordinals.TryGetValue("DateCreated", out var created))
        {
            var type = reader.GetFieldType(created);
            if (type != typeof(DateTimeOffset) && type != typeof(DateTime))
            {
                report.Warnings.Add(
                    $"AspNetUsers.DateCreated has type {type.Name}, not a date — ignored; CreatedAt left at the migration time for every user.");
                ordinals.Remove("DateCreated");
            }
        }
    }

    private static bool IsFlagType(Type type) =>
        type == typeof(bool) || type == typeof(byte) || type == typeof(sbyte) || type == typeof(short)
        || type == typeof(int) || type == typeof(long) || type == typeof(decimal);

    /// <summary>
    /// Folds the optional user-state columns into <paramref name="user"/>, after the claims have been
    /// applied: a non-blank FirstName/LastName column overrides the claim-derived value (the source
    /// identity server emits given_name/family_name from these columns), a blocked or deleted user is
    /// inactive, and DateCreated becomes CreatedAt. A missing column or a NULL value changes nothing.
    /// </summary>
    private static void ApplyOptionalUserColumns(
        AuthUser user, SqlDataReader reader, IReadOnlyDictionary<string, int> ordinals, DuendeMigrationReport report)
    {
        string? ReadString(string column) =>
            ordinals.TryGetValue(column, out var o) && !reader.IsDBNull(o)
                ? Convert.ToString(reader.GetValue(o), System.Globalization.CultureInfo.InvariantCulture)
                : null;

        // Types were checked by ValidateOptionalColumnTypes; bit is a bool, the numeric types are set when non-zero.
        bool ReadFlag(string column)
        {
            if (!ordinals.TryGetValue(column, out var o) || reader.IsDBNull(o)) return false;
            return reader.GetValue(o) switch
            {
                bool b => b,
                byte v => v != 0,
                sbyte v => v != 0,
                short v => v != 0,
                int v => v != 0,
                long v => v != 0,
                decimal v => v != 0,
                var other => throw new InvalidOperationException(
                    $"AspNetUsers.{column} has type {other.GetType().Name}, which cannot be read as a flag."),
            };
        }

        var firstName = ReadString("FirstName");
        if (!string.IsNullOrWhiteSpace(firstName)) user.FirstName = firstName;

        var lastName = ReadString("LastName");
        if (!string.IsNullOrWhiteSpace(lastName)) user.LastName = lastName;

        user.IsActive = !(ReadFlag("IsBlocked") || ReadFlag("IsDeleted"));
        user.PasswordChangeRequired = ReadFlag("ChangePassword");
        user.PhoneNumberConfirmed = ReadFlag("PhoneNumberConfirmed");

        if (ordinals.TryGetValue("DateCreated", out var created) && !reader.IsDBNull(created))
        {
            // The source column is datetimeoffset; tolerate a datetime/datetime2 column as UTC.
            var dateCreated = reader.GetFieldType(created) == typeof(DateTimeOffset)
                ? reader.GetFieldValue<DateTimeOffset>(created)
                : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(created), DateTimeKind.Utc));

            // Azure Table Storage's Edm.DateTime range begins 1601-01-01 UTC ("Understanding the Table
            // service data model", learn.microsoft.com/rest/api/storageservices/understanding-the-table-service-data-model),
            // so an earlier value could not be stored. Keep the run time and say so.
            if (dateCreated.UtcDateTime < TableStorageMinDate)
                report.Warnings.Add($"User '{user.Id}': DateCreated {dateCreated:O} is before 1601-01-01 UTC, which Table Storage cannot store — CreatedAt left at the migration time.");
            else
                user.CreatedAt = dateCreated;
        }
    }

    // ---------------------------------------------------------------------------
    // 7. External logins
    // ---------------------------------------------------------------------------
    private async Task MigrateExternalLoginsAsync(
        SqlConnection sql, DuendeMigrationOptions options, DuendeMigrationReport report, CancellationToken ct)
    {
        if (!await sql.TableExistsAsync("AspNetUserLogins", ct))
            return;

        var logins = new List<ExternalLoginInfo>();
        await using (var cmd = sql.CreateCommand())
        {
            cmd.CommandText = "SELECT LoginProvider, ProviderKey, ProviderDisplayName, UserId FROM AspNetUserLogins";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                logins.Add(new ExternalLoginInfo
                {
                    Provider = reader.GetString(0),
                    ProviderKey = reader.GetString(1),
                    DisplayName = reader.GetStringOrNull(2),
                    UserId = reader.GetString(3),
                });
            }
        }

        logins.RemoveAll(l => _deletedUserIds.ContainsKey(l.UserId));
        if (options.DryRun) { report.LoginsCreated += logins.Count; return; }

        var created = 0;
        var skipped = 0;
        await ForEachAsync(logins, options, async login =>
        {
            try
            {
                await stores.Users.AddLoginAsync(login, ct);
                Interlocked.Increment(ref created);
            }
            catch (Azure.RequestFailedException ex) when (ex.Status == 409)
            {
                Interlocked.Increment(ref skipped);
            }
        }, ct);

        report.LoginsCreated += created;
        report.LoginsSkipped += skipped;
    }

    // ---------------------------------------------------------------------------
    // 8. MFA — no-op on prod (zero rows), correct for dev/test/future.
    // ---------------------------------------------------------------------------
    private async Task MigrateMfaAsync(
        SqlConnection sql, DuendeMigrationOptions options, DuendeMigrationReport report, DateTimeOffset now, CancellationToken ct)
    {
        if (!await sql.TableExistsAsync("AspNetUserTokens", ct))
            return;

        // user → { AuthenticatorKey, RecoveryCodes }; LoginProvider ignored.
        var byUser = new Dictionary<string, (string? Key, string? Recovery)>(StringComparer.Ordinal);
        await using (var cmd = sql.CreateCommand())
        {
            cmd.CommandText = "SELECT UserId, Name, Value FROM AspNetUserTokens WHERE Name IN ('AuthenticatorKey', 'RecoveryCodes')";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
                var uid = reader.GetString(0);
                var name = reader.GetString(1);
                var value = reader.GetStringOrNull(2);
                byUser.TryGetValue(uid, out var entry);
                if (name == "AuthenticatorKey") entry.Key = value;
                else if (name == "RecoveryCodes") entry.Recovery = value;
                byUser[uid] = entry;
            }
        }

        foreach (var id in _deletedUserIds.Keys) byUser.Remove(id);

        var usersSkipped = 0;
        var credentialsCreated = 0;
        var warnings = new ConcurrentBag<string>();

        await ForEachAsync(byUser.ToList(), options, async entry =>
        {
            var userId = entry.Key;
            var tokens = entry.Value;

            // Skip if this user already has MFA credentials (idempotent re-run).
            if ((await stores.Mfa.GetCredentialsAsync(userId, ct)).Count > 0)
            {
                Interlocked.Increment(ref usersSkipped);
                return;
            }

            var credentials = new List<MfaCredential>();

            if (!string.IsNullOrWhiteSpace(tokens.Key))
            {
                byte[] secret;
                try
                {
                    secret = TotpService.Base32Decode(tokens.Key);
                }
                catch (FormatException)
                {
                    warnings.Add($"User {userId}: AuthenticatorKey is not valid base32 — TOTP not migrated.");
                    secret = [];
                }

                if (secret.Length > 0)
                {
                    var protectedSecret = options.DryRun
                        ? "(dry-run)"
                        : await secretProvider.ProtectAsync($"mfa-totp-{userId}", Convert.ToBase64String(secret), ct);

                    credentials.Add(new MfaCredential
                    {
                        Id = "duende-totp",
                        UserId = userId,
                        Type = MfaCredentialType.Totp,
                        Name = "Authenticator app",
                        SecretProtected = protectedSecret,
                        CreatedAt = now,
                    });
                }
            }

            if (!string.IsNullOrWhiteSpace(tokens.Recovery))
            {
                var codes = tokens.Recovery.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (var i = 0; i < codes.Length; i++)
                {
                    credentials.Add(new MfaCredential
                    {
                        Id = $"duende-rc-{i}",
                        UserId = userId,
                        Type = MfaCredentialType.RecoveryCode,
                        Name = $"Recovery code {i + 1}",
                        SecretProtected = recoveryCodes.HashForStorage(codes[i]),
                        CreatedAt = now,
                    });
                }
            }

            foreach (var credential in credentials)
            {
                if (!options.DryRun) await stores.Mfa.CreateCredentialAsync(credential, ct);
                Interlocked.Increment(ref credentialsCreated);
            }
        }, ct);

        report.MfaUsersSkipped += usersSkipped;
        report.MfaCredentialsCreated += credentialsCreated;
        foreach (var warning in warnings) report.Warnings.Add(warning);
    }

    // ---------------------------------------------------------------------------
    // 9. SAML / OIDC providers + SSO domains
    // ---------------------------------------------------------------------------
    private async Task MigrateProvidersAsync(
        SqlConnection sql, DuendeMigrationOptions options, DuendeMigrationReport report, CancellationToken ct)
    {
        if (await sql.TableExistsAsync("SamlProviderConfigurations", ct))
        {
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = "SELECT Id, EntityId, MetadataLocation, AllowedDomains, ConnectionName FROM SamlProviderConfigurations";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var connectionId = $"saml-{reader.GetInt32(0)}";
                var config = new SamlProviderConfig
                {
                    ConnectionId = connectionId,
                    ConnectionName = reader.GetStringOrNull(4) ?? connectionId,
                    EntityId = reader.GetString(1),
                    MetadataLocation = reader.GetStringOrNull(2) ?? "",
                    AllowedDomains = SplitDomains(reader.GetStringOrNull(3)),
                };

                if (!options.DryRun) await stores.SamlProviders.UpsertAsync(config, ct);
                report.SamlProvidersCreated++;
                await UpsertSsoDomainsAsync(options, config.AllowedDomains, "saml", connectionId, report, ct);
            }
        }

        if (await sql.TableExistsAsync("OidcProviderConfigurations", ct))
        {
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = "SELECT Id, MetadataLocation, ConnectionName, RedirectUrl, AllowedDomains, ClientId, ClientSecret FROM OidcProviderConfigurations";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var connectionId = $"oidc-{reader.GetInt32(0)}";

                // Through the secret provider, like every other write path for an upstream provider
                // (SsoEndpoints does exactly this). Assigning the column straight through wrote the
                // upstream IdP's client secret into the store as cleartext even where the deployment
                // is configured with Key Vault — and the downgrade was invisible, because
                // KeyVaultSecretProvider passes an unprefixed value through as "legacy plaintext", so
                // federation kept working and nothing said this one provider's secret was not in the
                // vault. It also defeats the mitigation the backup documentation offers: backups carry
                // upstream client secrets in cleartext "with the default plaintext secret provider",
                // which implies configuring Key Vault fixes it. For a migrated provider it did not.
                var rawClientSecret = reader.GetStringOrNull(6) ?? "";
                var clientSecret = rawClientSecret;
                if (!options.DryRun && rawClientSecret.Length > 0)
                {
                    try
                    {
                        clientSecret = await secretProvider.ProtectAsync(
                            $"oidc-{connectionId}-client-secret", rawClientSecret, ct);
                    }
                    catch (Exception ex)
                    {
                        report.Warnings.Add(
                            $"Could not protect the client secret for OIDC provider '{connectionId}' " +
                            $"({ex.GetType().Name}); it has been stored as cleartext and should be rotated.");
                    }
                }

                var config = new OidcProviderConfig
                {
                    ConnectionId = connectionId,
                    ConnectionName = reader.GetStringOrNull(2) ?? connectionId,
                    MetadataLocation = reader.GetString(1),
                    RedirectUrl = reader.GetStringOrNull(3) ?? "",
                    ClientId = reader.GetString(5),
                    ClientSecret = clientSecret,
                    AllowedDomains = SplitDomains(reader.GetStringOrNull(4)),
                };

                if (!options.DryRun) await stores.OidcProviders.UpsertAsync(config, ct);
                report.OidcProvidersCreated++;
                await UpsertSsoDomainsAsync(options, config.AllowedDomains, "oidc", connectionId, report, ct);
            }
        }
    }

    private async Task UpsertSsoDomainsAsync(
        DuendeMigrationOptions options, List<string> domains, string providerType, string connectionId,
        DuendeMigrationReport report, CancellationToken ct)
    {
        foreach (var domain in domains)
        {
            var ssoDomain = new SsoDomain
            {
                Domain = domain.ToLowerInvariant(),
                ProviderType = providerType,
                ConnectionId = connectionId,
                Scheme = $"{providerType}:{connectionId}",
            };
            if (!options.DryRun) await stores.SsoDomains.UpsertAsync(ssoDomain, ct);
            report.SsoDomainsCreated++;
        }
    }

    private static List<string> SplitDomains(string? raw)
        => (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    // ---------------------------------------------------------------------------
    // 10. Refresh tokens (opt-in)
    // ---------------------------------------------------------------------------
    /// <summary>
    /// Refuses to run unless the operator asserts the source store holds unhashed handles.
    /// </summary>
    /// <remarks>
    /// Duende's DefaultGrantStore never persists a refresh-token handle: PersistedGrants.Key holds
    /// base64(SHA-256(handle + ":" + grantType)), and the presented handle is hashed again on lookup.
    /// This pass read that column and treated it as the handle, so TableGrantStore hashed it a SECOND
    /// time and the row landed under a key nothing could ever produce. At redemption the store is
    /// asked for the handle the client actually holds, which hashes to something entirely different —
    /// a guaranteed miss. Every "migrated" refresh token was unredeemable, and the handle is not
    /// recoverable from the hash, so the pass could not have worked as written.
    ///
    /// It is worse than a no-op. The rows are real: they consume storage, they carry Duende's
    /// RefreshToken JSON rather than RefreshTokenData (a second, independent breakage — the
    /// deserialize would yield null Subject and Scopes), and the migration reports them as created.
    /// An operator plans a cutover on the promise that sessions survive it, and discovers at the
    /// first token refresh that every user is logged out.
    /// </remarks>
    private async Task MigrateRefreshTokensAsync(
        SqlConnection sql, DuendeMigrationOptions options, DuendeMigrationReport report, CancellationToken ct)
    {
        if (!await sql.TableExistsAsync("PersistedGrants", ct))
            return;

        if (!options.SourceGrantKeysAreUnhashed)
        {
            report.Warnings.Add(
                "Refresh-token migration was requested but skipped: Duende stores only a hash of each " +
                "refresh-token handle, so live handles cannot be migrated by construction. Plan the " +
                "cutover around one re-login, or run a dual-read shim during the transition window. " +
                "Set SourceGrantKeysAreUnhashed only for a fork whose grant store persists handles " +
                "verbatim.");
            return;
        }

        var grants = new List<PersistedGrant>();
        await using (var cmd = sql.CreateCommand())
        {
            cmd.CommandText = """
                SELECT [Key], [Type], SubjectId, ClientId, [Data], CreationTime, Expiration, ConsumedTime
                FROM PersistedGrants
                WHERE [Type] = 'refresh_token' AND (Expiration IS NULL OR Expiration > GETUTCDATE())
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                grants.Add(new PersistedGrant
                {
                    Key = reader.GetStringOrNull(0) ?? Guid.NewGuid().ToString("N"),
                    Type = reader.GetString(1),
                    SubjectId = reader.GetStringOrNull(2),
                    ClientId = reader.GetString(3),
                    // Duende's RefreshToken JSON, not RefreshTokenData. Copied verbatim because a
                    // faithful translation would have to invent the fields our shape requires; a fork
                    // that sets SourceGrantKeysAreUnhashed owns making these agree.
                    Data = reader.GetString(4),
                    CreatedAt = reader.GetDateTime(5),
                    ExpiresAt = reader.IsDBNull(6) ? DateTimeOffset.UtcNow.AddDays(30) : reader.GetDateTime(6),
                    ConsumedAt = reader.IsDBNull(7) ? null : reader.GetDateTime(7),
                });
            }
        }

        grants.RemoveAll(g => g.SubjectId is { } subject && _deletedUserIds.ContainsKey(subject));
        if (options.DryRun) { report.RefreshTokensCreated += grants.Count; return; }

        var created = 0;
        var skipped = 0;
        await ForEachAsync(grants, options, async grant =>
        {
            try
            {
                await stores.Grants.StoreAsync(grant, ct);
                Interlocked.Increment(ref created);
            }
            catch (Azure.RequestFailedException ex) when (ex.Status == 409)
            {
                Interlocked.Increment(ref skipped);
            }
        }, ct);

        report.RefreshTokensCreated += created;
        report.RefreshTokensSkipped += skipped;
    }
}
