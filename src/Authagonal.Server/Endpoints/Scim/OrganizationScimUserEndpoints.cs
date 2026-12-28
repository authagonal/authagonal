using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Scim;

namespace Authagonal.Server.Endpoints.Scim;

/// <summary>
/// <c>/scim/Users</c> for an organisation-scoped credential: the organisation's members, however each became one.
/// </summary>
/// <remarks>
/// Every read starts from the organisation's own memberships and every route by id reads the membership first, so
/// a person who is not a member is answered as one who does not exist, whatever the request says.
/// <see cref="OrganizationScimWriter"/> decides what of a write reaches the account.
/// </remarks>
internal static class OrganizationScimUserEndpoints
{
    private const int DefaultPageSize = 100;

    internal static Task<IResult> ListAsync(HttpContext http, Organization organization, CancellationToken ct) =>
        AnswerAsync(async () =>
        {
            var projection = Projection(http);
            var startIndex = Math.Max(1, Number(http, "startIndex") ?? 1);
            var count = Number(http, "count");
            if (count is < 0)
                throw ScimRefusal.Invalid("count must not be negative.");
            if (!ScimFilterParser.TryParse(Query(http, "filter"), out var filter, out var filterError))
                throw new ScimRefusal(400, "invalidFilter", filterError!);

            var directory = Directory.For(http, organization);
            var rows = await directory.RowsAsync(ct);

            // The one question a directory asks before every write is answered from the memberships and one lookup
            // by address, without reading every member's account.
            var indexed = ScimUserEndpoints.TryIndexedEquality(filter, out var attribute, out var value);
            if (indexed)
                rows = await directory.NamedAsync(rows, attribute, value, ct);

            // A membership can outlive its account. Those are dropped before the list is paged and counted, so that
            // every page, and a count of zero, answers for the same people.
            var members = await directory.ReadAsync(rows, ct);
            if (!indexed && filter is not null)
                members = [.. members.Where(m => ScimFilterEvaluator.Matches(filter, directory.Resource(m.Row, m.Account)))];
            var accounts = members.ToDictionary(m => m.Row.UserId, m => m.Account, StringComparer.Ordinal);
            rows = [.. members.Select(m => m.Row)];

            var page = Page(rows);
            var people = page.Select(row => (Row: row, Account: accounts[row.UserId])).ToList();

            return ScimResults.Success(new ScimListResponse<object>
            {
                TotalResults = rows.Count,
                StartIndex = startIndex,
                ItemsPerPage = people.Count,
                Resources = ScimProjection.ApplyAll(people.Select(p => directory.Resource(p.Row, p.Account)), projection),
                NextCursor = page.Count > 0 && page[^1].UserId != rows[^1].UserId
                    ? KeysetCursor.Encode(page[^1].UserId)
                    : null,
            });

            // By position, or after the cursor this answered last: the service's own configuration advertises
            // cursors, and Entra counts.
            List<OrganizationMembership> Page(IReadOnlyList<OrganizationMembership> all)
            {
                IEnumerable<OrganizationMembership> from;
                try
                {
                    from = KeysetCursor.Decode(Query(http, "cursor")) is { } after
                        ? all.Where(row => string.CompareOrdinal(row.UserId, after) > 0)
                        : all.Skip(startIndex - 1);
                }
                catch (ArgumentException)
                {
                    throw new ScimRefusal(400, "invalidCursor", "The cursor is not one this service issued.");
                }

                // A count of zero asks for the total alone.
                return count == 0 ? [] : [.. from.Take(KeysetCursor.ClampLimit(count ?? DefaultPageSize))];
            }
        });

    internal static Task<IResult> GetAsync(HttpContext http, Organization organization, CancellationToken ct) =>
        AnswerAsync(async () =>
        {
            var projection = Projection(http);
            var directory = Directory.For(http, organization);
            var (row, account) = await directory.FindAsync(Id(http), ct);
            return ScimResults.Success(ScimProjection.Apply(directory.Resource(row, account), projection));
        });

    internal static Task<IResult> CreateAsync(HttpContext http, Organization organization, CancellationToken ct) =>
        AnswerAsync(async () =>
        {
            var request = await ReadAsync(http, OrganizationScimUserRequest.FromResource, ct);
            var userName = request.UserName ?? throw ScimRefusal.Invalid("userName is required");
            RefuseUnusable(request);

            var writer = http.RequestServices.GetRequiredService<OrganizationScimWriter>();
            var domain = await OwnDomainAsync(writer, organization, userName, ct);

            var email = (request.Email ?? userName).ToLowerInvariant();
            if (!StorageKeySafety.IsPlausibleEmail(email))
                throw ScimRefusal.Invalid("The email address, or the userName when there is none, must be a valid email address");
            if (OutsideTokenDomains(http, userName) is { } userNameRefused)
                return userNameRefused;
            if (OutsideTokenDomains(http, email) is { } emailRefused)
                return emailRefused;

            var directory = Directory.For(http, organization);
            var account = await directory.Users.FindByEmailAsync(email, ct);
            var stored = account is null ? null : await directory.Memberships.GetAsync(organization.Id, account.Id, ct);
            // Somebody deleted before is added as anybody new to the organisation is; the write replaces the row.
            var row = stored?.Status == MembershipStatus.Removed ? null : stored;
            var holdsEmail = await writer.AdmitsAddressAsync(organization, email, ct);
            var link = row?.Scim is { Unlinked: false } linked ? linked : null;

            // Linked, but by a request like this one that failed and could not take back what it had written.
            var unfinished = account is not null
                && OrganizationScimWriter.IsUnfinishedAdmission(organization, account, row)
                && string.Equals(row!.Scim!.UserName, userName, StringComparison.OrdinalIgnoreCase)
                && row.Scim.ExternalId == request.ExternalId.Value;
            var resumes = account is not null && (unfinished
                ? account.CustomAttributes.GetValueOrDefault(OrganizationScimWriter.PendingCreateAttribute) == organization.Id
                : link is null && await writer.IsUnfinishedCreateAsync(organization.Id, account, ct));

            // A lapse stops somebody being admitted, not the directory naming a member the organisation already has.
            var lapsed = !OrganizationScimWriter.IsAdmittedMember(organization, account, row)
                && !await writer.AdmitsAddressAsync(organization, userName, ct);

            // Somebody known here already, or somebody this organisation may not take in: an account elsewhere that
            // it neither holds the address of nor was made for, and did not have on file when an administrator
            // removed them. Where the domain has lapsed, somebody with no link is told that instead.
            if ((link is not null && !unfinished)
                || (!lapsed && account is not null && row is null && !resumes && !holdsEmail && account.OrganizationId != organization.Id
                    && !account.CustomAttributes.ContainsKey(OrganizationOperations.DirectoryHadAttribute + organization.Id)))
            {
                // The request before this one may have linked them and got no further than the row listed by user, or
                // than their group roles.
                if (link is not null)
                {
                    await writer.RepairListedRowAsync(organization.Id, row!.UserId);
                    await writer.RefreshGroupRolesAsync(organization.Id, row.UserId);
                }
                throw ScimRefusal.Taken($"User with userName '{userName}' already exists");
            }
            await directory.RefuseTakenAsync(userName, request.ExternalId.Value, account?.Id, ct);
            // Only here, so that somebody already linked is still answered as taken.
            if (lapsed)
                throw Lapsed(domain);

            var makes = account is null;
            // An account on another organisation's address is not signed in as this one's by default.
            var anothers = await writer.IsAnothersAddressAsync(organization, email, ct);
            var write = new OrganizationScimWrite
            {
                Organization = organization,
                Verb = OrganizationScimVerb.Create,
                Request = request,
                Account = account ?? NewAccount(organization.Id, anothers ? null : organization.Id, request, email, holdsEmail),
                Membership = row,
                Makes = makes,
                Resumes = resumes,
            };
            await TellingOfTheAccountAsync(http, write, () => writer.SaveAsync(write, ct));
            // It is done whether or not the one who asked is still there, so it is told and recorded all the same.
            ct = CancellationToken.None;

            if (account is not null)
                await OrganizationOperations.RestoreTagAsync(
                    http.RequestServices.GetRequiredService<IOrganizationStore>(),
                    directory.Users, directory.Memberships, organization.Id, account.Id, Logger(http), ct);

            var hooks = http.RequestServices.GetServices<IAuthHook>();
            var audit = http.RequestServices.GetRequiredService<IAuditLogger>();
            await audit.LogAsync(new AuditEntry(
                ScimActor.Of(http), row is null ? "scim.organization_member_added" : "scim.organization_member_linked",
                "organization", organization.Id, write.Account.Id, OrganizationId: organization.Id), ct);
            if (write.Created)
                await TellOfTheNewAccountAsync(http, write, ct);
            else if (write.AccountChanged)
                await hooks.RunOnUserUpdatedAsync(write.Account.Id, write.Account.Email, "scim", ct);

            Logger(http).LogInformation(
                "SCIM {Outcome} user {UserId} in organization {OrganizationId}",
                makes || resumes ? "created" : row is null ? "added" : "linked", write.Account.Id, organization.Id);
            await writer.RefreshGroupRolesAsync(write);

            var resource = directory.Resource(write.Membership!, write.Account);
            return ScimResults.Created(resource, resource.Meta.Location);
        });

    // The domain of a name or an address somebody is to be taken in by, which has to be a verified one of this
    // organisation's: the most specific domain anybody has verified decides.
    private static async Task<string> OwnDomainAsync(
        OrganizationScimWriter writer, Organization organization, string name, CancellationToken ct)
    {
        if (SignInRuleService.DomainOf(name) is not { } domain)
            throw ScimRefusal.Invalid("userName must end in a domain, as an email address does");
        if (!await writer.HoldsDomainAsync(organization, name, ct))
            throw ScimRefusal.Invalid($"The domain '{domain}' is not a verified domain of this organization");
        return domain;
    }

    // What the POST asks of a name before it takes somebody new in by it, asked of one that an update would take
    // them in by. Null where it passes; a refusal of the organisation's domains is thrown, as the POST throws it.
    private static async Task<IResult?> RefuseToTakeInAsync(
        HttpContext http, OrganizationScimWriter writer, Organization organization, string name, CancellationToken ct)
    {
        var domain = await OwnDomainAsync(writer, organization, name, ct);
        if (OutsideTokenDomains(http, name) is { } refused)
            return refused;
        if (!await writer.AdmitsAddressAsync(organization, name, ct))
            throw Lapsed(domain);
        return null;
    }

    private static ScimRefusal Lapsed(string domain) =>
        ScimRefusal.Invalid($"The domain '{domain}' has lapsed: it admits nobody until its DNS record is found again");

    internal static Task<IResult> ReplaceAsync(HttpContext http, Organization organization, CancellationToken ct) =>
        ChangeAsync(http, organization, OrganizationScimVerb.Replace, "scim.user_replaced", OrganizationScimUserRequest.FromResource, ct);

    internal static Task<IResult> PatchAsync(HttpContext http, Organization organization, CancellationToken ct) =>
        ChangeAsync(http, organization, OrganizationScimVerb.Patch, "scim.user_patched", OrganizationScimUserRequest.FromPatch, ct);

    private static Task<IResult> ChangeAsync(
        HttpContext http, Organization organization, OrganizationScimVerb verb, string action,
        Func<JsonElement, OrganizationScimUserRequest> read, CancellationToken ct) =>
        AnswerAsync(async () =>
        {
            var directory = Directory.For(http, organization);
            var (row, account) = await directory.FindAsync(Id(http), ct);

            var request = await ReadAsync(http, read, ct);
            RefuseUnusable(request);
            var userName = string.Equals(request.UserName, row.Scim?.UserName, StringComparison.OrdinalIgnoreCase) ? null : request.UserName;
            var externalId = request.ExternalId.Value == row.Scim?.ExternalId ? null : request.ExternalId.Value;
            if (request.Active is false)
            {
                // Turning somebody off is not refused for a name somebody else has: that name stays as it was.
                if (await directory.IsTakenAsync(userName, null, account.Id, ct))
                    request.LeaveUserName();
                if (await directory.IsTakenAsync(null, externalId, account.Id, ct))
                    request.LeaveExternalId(row.Scim?.ExternalId);
            }
            else
            {
                await directory.RefuseTakenAsync(userName, externalId, account.Id, ct);
            }

            var writer = http.RequestServices.GetRequiredService<OrganizationScimWriter>();
            // A directory that looked first turns on somebody a create left behind, and never sends the POST again.
            // Where not even the suspending write after it landed, the row says they are in and the marks that they
            // are not, which the POST takes up too.
            var resumes = request.Active is true && (row.NeverAdmitted
                ? await writer.IsUnfinishedCreateAsync(organization.Id, account, ct)
                : OrganizationScimWriter.IsUnfinishedAdmission(organization, account, row)
                    && account.CustomAttributes.GetValueOrDefault(OrganizationScimWriter.PendingCreateAttribute) == organization.Id);
            // Turning on somebody who is no member yet takes them in, so it asks what the POST asks: of the address
            // their account has, of the names the row keeps for them, and of the one this request gives.
            var admissible = true;
            if (!OrganizationScimWriter.IsAdmittedMember(organization, account, row))
                foreach (var name in new[] { account.Email, row.Scim?.UserName, row.Scim?.RefusedUserName, request.UserName }
                             .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (await RefuseToTakeInAsync(http, writer, organization, name, ct) is not { } refused)
                            continue;
                        if (request.Active is true)
                            return refused;
                    }
                    catch (ScimRefusal) when (request.Active is not true)
                    {
                    }
                    admissible = false;
                    break;
                }
            var write = new OrganizationScimWrite
            {
                Organization = organization,
                Verb = verb,
                Request = request,
                Resumes = resumes,
                NotAdmissible = !admissible,
                MayUseAddress = address => OutsideTokenDomains(http, address) is null,
                Account = account,
                Membership = row,
            };
            await TellingOfTheAccountAsync(http, write, () => writer.SaveAsync(write, ct));
            // It is done whether or not the one who asked is still there, so it is told and recorded all the same.
            ct = CancellationToken.None;

            // Made active by this write, an invitation or a suspension ended.
            if (write.Membership?.Status == MembershipStatus.Active && OrganizationOperations.HasClearedTag(write.Account))
                await OrganizationOperations.RestoreTagAsync(
                    http.RequestServices.GetRequiredService<IOrganizationStore>(),
                    directory.Users, directory.Memberships, organization.Id, write.Account.Id, Logger(http), ct);

            if (write.Created)
                await TellOfTheNewAccountAsync(http, write, ct);
            else if (write.AccountChanged)
                await http.RequestServices.GetServices<IAuthHook>()
                    .RunOnUserUpdatedAsync(write.Account.Id, write.Account.Email, "scim", ct);

            var resource = directory.Resource(write.Membership!, write.Account);
            await http.RequestServices.GetRequiredService<IAuditLogger>().LogAsync(new AuditEntry(
                ScimActor.Of(http), action, "user", write.Account.Id, resource.Active ? "active" : "deactivated",
                OrganizationId: organization.Id), ct);
            await writer.RefreshGroupRolesAsync(write);
            return ScimResults.Success(resource);
        });

    internal static Task<IResult> DeleteAsync(HttpContext http, Organization organization, CancellationToken ct) =>
        AnswerAsync(async () =>
        {
            var (row, account) = await Directory.For(http, organization).FindForRemovalAsync(Id(http), ct);
            var write = new OrganizationScimWrite
            {
                Organization = organization,
                Verb = OrganizationScimVerb.Delete,
                Request = OrganizationScimUserRequest.TurnOff(),
                Account = account,
                Membership = row,
            };
            var writer = http.RequestServices.GetRequiredService<OrganizationScimWriter>();
            await TellingOfTheAccountAsync(http, write, () => writer.RemoveAsync(write, ct));
            // As for the other verbs: a caller who has hung up cannot ask again, the person being gone.
            ct = CancellationToken.None;

            // The account stays, so a host mirroring accounts hears of a change to it and never of a deletion.
            if (write.AccountChanged)
                await http.RequestServices.GetServices<IAuthHook>()
                    .RunOnUserUpdatedAsync(write.Account.Id, write.Account.Email, "scim", ct);
            await http.RequestServices.GetRequiredService<IAuditLogger>().LogAsync(new AuditEntry(
                ScimActor.Of(http), "scim.user_deleted", "user", account.Id, account.Email,
                OrganizationId: organization.Id), ct);

            Logger(http).LogInformation(
                "SCIM removed user {UserId} from organization {OrganizationId}", account.Id, organization.Id);
            return ScimResults.NoContent();
        });

    private static async Task TellOfTheNewAccountAsync(HttpContext http, OrganizationScimWrite write, CancellationToken ct)
    {
        await http.RequestServices.GetServices<IAuthHook>()
            .RunOnUserCreatedAsync(write.Account.Id, write.Account.Email, "scim", ct);
        await http.RequestServices.GetRequiredService<IAuditLogger>().LogAsync(new AuditEntry(
            ScimActor.Of(http), "scim.user_created", "user", write.Account.Id, write.Account.Email,
            OrganizationId: write.Organization.Id), ct);
    }

    /// <summary>
    /// Carries out a write and, where it fails after the account was written, tells the host of that change at once:
    /// the request sent again finds the account as asked for, changes nothing on it and would never say.
    /// </summary>
    private static async Task TellingOfTheAccountAsync(HttpContext http, OrganizationScimWrite write, Func<Task> carryOut)
    {
        try
        {
            await carryOut();
        }
        catch when (write.AccountChanged)
        {
            try
            {
                await http.RequestServices.GetServices<IAuthHook>()
                    .RunOnUserUpdatedAsync(write.Account.Id, write.Account.Email, "scim", CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The first failure is the one reported.
                Logger(http).LogError(ex, "Could not tell the host that account {UserId} changed", write.Account.Id);
            }
            throw;
        }
    }

    /// <summary>
    /// The account made for somebody the directory names and nobody knows. It carries no
    /// <see cref="AuthUser.ScimProvisionedByClientId"/>: what the organisation may do to it follows from the
    /// membership and the address, and a client's scope must not reach it.
    /// </summary>
    private static AuthUser NewAccount(
        string owner, string? organizationId, OrganizationScimUserRequest request, string email, bool holdsEmail) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        // The organisation has proved it owns its domain, and so vouches for addresses in it and no others.
        EmailConfirmed = holdsEmail,
        FirstName = request.GivenName.Value ?? request.WholeGivenName,
        LastName = request.FamilyName.Value ?? request.WholeFamilyName,
        Locale = Locales.Normalize(request.Language.Value),
        OrganizationId = organizationId,
        CustomAttributes = new() { [OrganizationScimWriter.PendingCreateAttribute] = owner },
        IsActive = true,
        LockoutEnabled = true,
        SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        CreatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>One request's view of the organisation's members.</summary>
    private sealed record Directory(
        Organization Organization,
        IUserStore Users,
        IOrganizationMembershipStore Memberships,
        OrganizationScimRoles Roles,
        string BaseUrl)
    {
        internal static Directory For(HttpContext http, Organization organization)
        {
            var services = http.RequestServices;
            return new Directory(
                organization,
                services.GetRequiredService<IUserStore>(),
                services.GetRequiredService<IOrganizationMembershipStore>(),
                OrganizationScimRoles.For(organization, services.GetRequiredService<IConfiguration>()),
                services.GetRequiredService<ITenantContext>().Issuer);
        }

        /// <summary>Every membership, in an order that does not change between two pages.</summary>
        internal async Task<IReadOnlyList<OrganizationMembership>> RowsAsync(CancellationToken ct) =>
            [.. (await Memberships.ListByOrganizationAsync(Organization.Id, ct))
                .Where(row => row.Status != MembershipStatus.Removed)
                .OrderBy(row => row.UserId, StringComparer.Ordinal)];

        /// <summary>The members of <paramref name="rows"/> whose accounts still exist.</summary>
        internal async Task<List<(OrganizationMembership Row, AuthUser Account)>> ReadAsync(
            IReadOnlyList<OrganizationMembership> rows, CancellationToken ct)
        {
            var people = new List<(OrganizationMembership, AuthUser)>(rows.Count);
            foreach (var row in rows)
                if (await Users.GetAsync(row.UserId, ct) is { } account)
                    people.Add((row, account));
            return people;
        }

        internal async Task<(OrganizationMembership Row, AuthUser Account)> FindAsync(string id, CancellationToken ct)
        {
            var row = await Memberships.GetAsync(Organization.Id, id, ct);
            if (row is null || row.Status == MembershipStatus.Removed)
                throw ScimRefusal.NotFound(id);
            return (row, await Users.GetAsync(id, ct) ?? throw ScimRefusal.NotFound(id));
        }

        /// <summary>
        /// As <see cref="FindAsync"/>, and also a member of whom only the row listed by user is left: a removal
        /// takes the membership's own row first, and one that failed between the two is finished by sending it again.
        /// </summary>
        internal async Task<(OrganizationMembership Row, AuthUser Account)> FindForRemovalAsync(string id, CancellationToken ct)
        {
            var row = await Memberships.GetAsync(Organization.Id, id, ct);
            // A removal that wrote its removed row and got no further is finished the same way.
            if (row is null || row.Status == MembershipStatus.Removed)
                row = (await Memberships.ListByUserAsync(id, ct)).FirstOrDefault(
                        m => m.OrganizationId == Organization.Id && m.Status != MembershipStatus.Removed)
                    ?? throw ScimRefusal.NotFound(id);
            return (row, await Users.GetAsync(id, ct) ?? throw ScimRefusal.NotFound(id));
        }

        internal OrganizationScimUserResource Resource(OrganizationMembership row, AuthUser account) =>
            OrganizationScimUserResource.From(row, account, Roles.Shown(row.Roles), BaseUrl);

        /// <summary>
        /// The member a <c>userName eq</c> or <c>externalId eq</c> filter names: by the link, for a userName no link
        /// has, by the account's address, and failing that by a userName the link remembers as refused. A refused one
        /// that is some account's address by now names nobody: it is that person's.
        /// </summary>
        internal async Task<IReadOnlyList<OrganizationMembership>> NamedAsync(
            IReadOnlyList<OrganizationMembership> rows, string attribute, string value, CancellationToken ct)
        {
            if (attribute == "externalid")
                return [.. rows.Where(row => row.Scim?.ExternalId == value)];

            var linked = rows.Where(row => string.Equals(row.Scim?.UserName, value, StringComparison.OrdinalIgnoreCase)).ToList();
            if (linked.Count > 0)
                return linked;
            var account = await AtAddressAsync(value, ct);
            var holding = rows.Where(row => row.UserId == account?.Id).ToList();
            return account is not null ? holding : [.. rows.Where(row => Refused(row, value))];
        }

        private async Task<AuthUser?> AtAddressAsync(string value, CancellationToken ct) =>
            StorageKeySafety.IsPlausibleEmail(value) ? await Users.FindByEmailAsync(value, ct) : null;

        private static bool Refused(OrganizationMembership row, string userName) =>
            string.Equals(row.Scim?.RefusedUserName, userName, StringComparison.OrdinalIgnoreCase);

        internal async Task<bool> IsTakenAsync(string? userName, string? externalId, string? exceptUserId, CancellationToken ct)
        {
            try
            {
                await RefuseTakenAsync(userName, externalId, exceptUserId, ct);
                return false;
            }
            catch (ScimRefusal refusal) when (refusal.Status == 409)
            {
                return true;
            }
        }

        /// <summary>
        /// Refuses a userName or an externalId another member of this organisation is known by. Null asks
        /// nothing. Within the organisation only: another one may well use the same names. A membership whose
        /// account is gone holds none: nobody could be shown under them or changed by id.
        /// </summary>
        internal async Task RefuseTakenAsync(string? userName, string? externalId, string? exceptUserId, CancellationToken ct)
        {
            if (userName is null && externalId is null)
                return;

            var others = (await RowsAsync(ct)).Where(row => row.UserId != exceptUserId).ToList();
            if (externalId is not null
                && (await ReadAsync([.. others.Where(row => row.Scim?.ExternalId == externalId)], ct)).Count > 0)
                throw ScimRefusal.Taken($"User with externalId '{externalId}' already exists");
            if (userName is null)
                return;

            // A member without a link is shown under their address, so that is their userName too.
            var named = await NamedAsync(others, "username", userName, ct);
            // One who was refused it holds it too: the directory was told of no failure and goes on using it.
            var holding = named
                .Where(row => row.Scim?.UserName is not { } other || other.Equals(userName, StringComparison.OrdinalIgnoreCase));
            if (await AtAddressAsync(userName, ct) is null)
                holding = holding.Union(others.Where(row => Refused(row, userName)));
            if ((await ReadAsync([.. holding], ct)).Count > 0)
                throw ScimRefusal.Taken($"User with userName '{userName}' already exists");
        }
    }

    internal static async Task<IResult> AnswerAsync(Func<Task<IResult>> answer)
    {
        try
        {
            return await answer();
        }
        catch (ScimRefusal refusal)
        {
            var error = ScimResults.Error(refusal.Status, refusal.ScimType, refusal.Message);
            return refusal.RetryAfterSeconds is { } seconds ? ScimResults.WithRetryAfter(error, seconds) : error;
        }
    }

    internal static async Task<T> ReadAsync<T>(HttpContext http, Func<JsonElement, T> read, CancellationToken ct)
    {
        if (!http.Request.HasJsonContentType())
            throw new ScimRefusal(415, null, "The body must be JSON.");
        try
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            return read(body.RootElement);
        }
        catch (ScimPatchException ex)
        {
            throw new ScimRefusal(400, ex.ScimType, ex.Message);
        }
        // The second is how the reader reports a string that is not valid text.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new ScimRefusal(400, "invalidSyntax", "The body is not valid JSON.");
        }
    }

    private static void RefuseUnusable(OrganizationScimUserRequest request)
    {
        // Both are shown back and compared, never a key, so a guest's with a '#' in it is usable.
        if (request.UserName is { } userName && (userName.Length > 320 || userName.Any(char.IsControl)))
            throw ScimRefusal.Invalid("userName contains characters that cannot be stored, or is too long");
        if (request.ExternalId.Value is { } externalId
            && (externalId.Length > StorageKeySafety.MaxExternalIdLength || externalId.Any(char.IsControl)))
            throw ScimRefusal.Invalid(StorageKeySafety.ExternalIdRefusal);
    }

    private static IResult? OutsideTokenDomains(HttpContext http, string address) =>
        ScimUserEndpoints.EmailDomainRefusal(
            http, address, ScimActor.Of(http), http.RequestServices.GetRequiredService<IConfiguration>(), Logger(http));

    private static ScimProjection? Projection(HttpContext http) =>
        ScimProjection.TryCreate(Query(http, "attributes"), Query(http, "excludedAttributes"), out var projection, out var error)
            ? projection
            : throw ScimRefusal.Invalid(error);

    internal static string Id(HttpContext http) => http.Request.RouteValues["id"] as string ?? "";

    private static string? Query(HttpContext http, string name) => http.Request.Query[name].FirstOrDefault();

    private static int? Number(HttpContext http, string name) =>
        Query(http, name) is not { Length: > 0 } text ? null
        : int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number
        : throw ScimRefusal.Invalid($"{name} must be a whole number.");

    private static ILogger Logger(HttpContext http) =>
        http.RequestServices.GetRequiredService<ILogger<OrganizationScimWriter>>();
}
