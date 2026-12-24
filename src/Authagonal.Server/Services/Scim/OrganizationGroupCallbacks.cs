using System.Text.Json;
using System.Text.Json.Serialization;
using Authagonal.Core.Services;

namespace Authagonal.Server.Services.Scim;

/// <summary>
/// Puts a change to one of an organisation's groups to the provisioning apps that asked to be told of them
/// (<see cref="ProvisioningApp.ReceiveGroups"/>), with try/confirm/cancel, so that a group is changed with every
/// such app's agreement or not at all.
/// </summary>
/// <remarks>
/// <see cref="AskAsync"/> is every app's <c>/groups/try</c>. The caller then writes the group and either confirms
/// what it wrote or cancels. A cancel undoes that transaction's try or confirm alike, so it is also what an app
/// hears whose confirm went through before another's failed.
/// </remarks>
internal sealed class OrganizationGroupCallbacks(
    IProvisioningAppProvider appProvider,
    IHttpClientFactory httpClientFactory,
    ILogger<OrganizationGroupCallbacks> logger,
    OutboundAllowlist? allowlist = null)
{
    /// <summary>Asks every app, in turn. With no app to ask, everything is agreed to.</summary>
    /// <returns>The transaction, agreed to except for its <see cref="Transaction.Refused"/> members.</returns>
    /// <exception cref="ScimRefusal">
    /// An app refused, in its own words; or one could not be asked. Whoever had agreed has been told.
    /// </exception>
    internal async Task<Transaction> AskAsync(string organizationId, OrganizationGroupChange change, CancellationToken ct)
    {
        List<ProvisioningApp> apps;
        try
        {
            apps = [.. (await appProvider.GetAppsAsync(ct)).Where(app => app.ReceiveGroups)];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not read the provisioning apps to ask about SCIM group {GroupId}", change.Group.Id);
            throw ScimRefusal.Unavailable();
        }

        var transaction = new Transaction(this, organizationId, change);
        foreach (var app in apps)
        {
            GroupTryResponse? answer;
            transaction.Asked.Add(app);
            try
            {
                answer = await TryAsync(app, transaction.Describe(change), ct);
            }
            catch (Exception ex)
            {
                // The app may have made room before the answer was lost, so it is told as well.
                await transaction.CancelAsync();
                if (ct.IsCancellationRequested)
                    throw;
                logger.LogError(ex, "Provisioning app {AppId} could not be asked about SCIM group {GroupId} in organization {OrganizationId}",
                    app.AppId, change.Group.Id, organizationId);
                throw ScimRefusal.Unavailable();
            }

            if (answer is { Approved: false })
            {
                transaction.Asked.Remove(app);
                await transaction.CancelAsync();
                logger.LogWarning("Provisioning app {AppId} refused a change to SCIM group {GroupId} in organization {OrganizationId}",
                    app.AppId, change.Group.Id, organizationId);
                throw ScimRefusal.Invalid(string.IsNullOrWhiteSpace(answer.Reason) ? "The group was refused." : answer.Reason);
            }

            transaction.Refuse(answer?.RefusedMembers);
        }

        return transaction;
    }

    private async Task<GroupTryResponse?> TryAsync(ProvisioningApp app, GroupChangeRequest asked, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(app.TryTimeoutSeconds ?? ProvisioningCallbacks.DefaultTryTimeoutSeconds);
        var body = await PostAsync(app, "try", JsonSerializer.Serialize(asked, AuthagonalJsonContext.Default.GroupChangeRequest), timeout, ct);
        // An empty answer agrees. One that is there and cannot be read, a proxy's error page for one, does not: it
        // throws, and the change is asked about again when the directory next sends it.
        return string.IsNullOrWhiteSpace(body) ? null : JsonSerializer.Deserialize(body, AuthagonalJsonContext.Default.GroupTryResponse);
    }

    private async Task<string> PostAsync(ProvisioningApp app, string phase, string json, TimeSpan timeout, CancellationToken ct)
    {
        // Only a Try's answer says anything beyond its status.
        using var response = await ProvisioningCallbacks.PostAsync(
            httpClientFactory.CreateClient(ProvisioningCallbacks.ClientName),
            $"{app.CallbackUrl.TrimEnd('/')}/groups/{phase}", app.ApiKey, json, timeout, statusOnly: phase != "try",
            logger, allowlist, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        return response.IsSuccessStatusCode
            ? body
            : throw new HttpRequestException($"Provisioning callback failed: HTTP {(int)response.StatusCode} — {body}");
    }

    // Twice, and then the app's own expiry of unconfirmed work has to do.
    private async Task CancelAsync(ProvisioningApp app, string json, string transactionId)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await PostAsync(app, "cancel", json, ShortPhase, CancellationToken.None);
                return;
            }
            catch (Exception ex)
            {
                logger.Log(attempt == 1 ? LogLevel.Warning : LogLevel.Error, ex,
                    "Cancel {Attempt} of 2 failed for app {AppId}, transaction {TransactionId}",
                    attempt, app.AppId, transactionId);
            }
        }
    }

    private static readonly TimeSpan ShortPhase = TimeSpan.FromSeconds(ProvisioningCallbacks.ShortPhaseTimeoutSeconds);

    /// <summary>One change as the apps know it, from their try to their confirm or cancel.</summary>
    internal sealed class Transaction(OrganizationGroupCallbacks callbacks, string organizationId, OrganizationGroupChange change)
    {
        private readonly string _id = Guid.NewGuid().ToString("N");
        private readonly List<RefusedMember> _refused = [];

        // Who may still be refused: only somebody the apps were asked about, and each of them once.
        private readonly HashSet<string> _open = new([.. change.Added, .. change.Removed], StringComparer.Ordinal);

        /// <summary>What the apps know the change by.</summary>
        internal string Id => _id;

        /// <summary>The apps a cancel has to reach: every one that was asked and did not refuse.</summary>
        internal List<ProvisioningApp> Asked { get; } = [];

        /// <summary>The members one app or another refused, each once, with the first reason given.</summary>
        internal IReadOnlyList<RefusedMember> Refused => _refused;

        /// <summary>Tells every app what was done. Throws at the first that does not take it.</summary>
        internal async Task ConfirmAsync(OrganizationGroupChange applied)
        {
            var json = JsonSerializer.Serialize(Describe(applied), AuthagonalJsonContext.Default.GroupChangeRequest);
            foreach (var app in Asked)
                await callbacks.PostAsync(app, "confirm", json, ShortPhase, CancellationToken.None);
        }

        /// <summary>Tells every app that nothing came of it. Never throws.</summary>
        internal async Task CancelAsync()
        {
            var json = JsonSerializer.Serialize(
                new GroupCancelRequest { TransactionId = _id, OrganizationId = organizationId },
                AuthagonalJsonContext.Default.GroupCancelRequest);
            foreach (var app in Asked)
                await callbacks.CancelAsync(app, json, _id);
        }

        internal void Refuse(IEnumerable<GroupRefusedMember?>? members)
        {
            foreach (var member in members ?? [])
            {
                if (member?.UserId is { } id && _open.Remove(id))
                    _refused.Add(new RefusedMember(id, string.IsNullOrWhiteSpace(member.Reason) ? "refused" : member.Reason));
            }
        }

        internal GroupChangeRequest Describe(OrganizationGroupChange described) => new()
        {
            TransactionId = _id,
            OrganizationId = organizationId,
            Change = described.After is null ? "delete" : "upsert",
            Group = new GroupReference
            {
                Id = described.Group.Id,
                ExternalId = described.Group.ExternalId,
                DisplayName = described.Group.DisplayName,
            },
            AddMembers = described.Added,
            RemoveMembers = described.Removed,
        };
    }
}

/// <summary>The body of <c>/groups/try</c>, and of <c>/groups/confirm</c> with the members as applied.</summary>
internal sealed class GroupChangeRequest
{
    public required string TransactionId { get; init; }

    public required string OrganizationId { get; init; }

    /// <summary><c>upsert</c> or <c>delete</c>.</summary>
    public required string Change { get; init; }

    public required GroupReference Group { get; init; }

    public required IReadOnlyList<string> AddMembers { get; init; }

    public required IReadOnlyList<string> RemoveMembers { get; init; }
}

/// <summary>The group a callback is about, as it is after the change.</summary>
internal sealed class GroupReference
{
    public required string Id { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExternalId { get; init; }

    public required string DisplayName { get; init; }
}

/// <summary>The body of <c>/groups/cancel</c>.</summary>
internal sealed class GroupCancelRequest
{
    public required string TransactionId { get; init; }

    public required string OrganizationId { get; init; }
}

/// <summary>What an app answers a try with. One that says nothing agrees.</summary>
internal sealed class GroupTryResponse
{
    public bool Approved { get; set; } = true;

    public string? Reason { get; set; }

    public List<GroupRefusedMember?>? RefusedMembers { get; set; }
}

/// <summary>A person the app will not have in the group, or will not have taken out of it.</summary>
internal sealed class GroupRefusedMember
{
    public string? UserId { get; set; }

    public string? Reason { get; set; }
}
