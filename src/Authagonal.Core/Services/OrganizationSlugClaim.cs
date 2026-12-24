using Authagonal.Core.Stores;

namespace Authagonal.Core.Services;

/// <summary>
/// One organisation's create against one slug, as the storage operations <see cref="OrganizationSlugClaim"/>
/// needs. A token identifies one version of the slug row and changes with every write of it.
/// </summary>
internal interface IOrganizationSlugRows
{
    /// <summary>Inserts the slug row naming this organisation. Null when the slug row already exists.</summary>
    Task<string?> TryAddSlugAsync(CancellationToken ct);

    Task<(string OrganizationId, string Token)?> ReadSlugAsync(CancellationToken ct);

    /// <summary>Rewrites the slug row to name this organisation, only if it is still at
    /// <paramref name="token"/>. Never inserts. Null when it changed or has gone.</summary>
    Task<string?> TryReplaceSlugAsync(string token, CancellationToken ct);

    /// <summary>Deletes the slug row only if it is still at <paramref name="token"/>.</summary>
    Task<bool> TryDeleteSlugAsync(string token, CancellationToken ct);

    Task<bool> OrganizationExistsAsync(string organizationId, CancellationToken ct);

    Task WriteOrganizationAsync(CancellationToken ct);

    /// <summary>Deletes this organisation's row. A row that is not there is not an error.</summary>
    Task DeleteOrganizationAsync(CancellationToken ct);
}

/// <summary>
/// Creates an organisation over a store that cannot write its row and its slug row together, so that one
/// organisation at most ends up holding a slug and a create that fails removes what it wrote.
/// </summary>
/// <remarks>
/// The slug row is claimed first. A slug row naming an organisation that has no row is abandoned and may be
/// taken over, but it may also belong to a create that has not written its row yet, so every creator ends by
/// rewriting the slug row it claimed, conditionally: whoever the row then names owns the slug, and a creator
/// that finds it names someone else removes its own organisation row.
/// <para>
/// A failed create leaves its rows in two cases. When the confirming write landed but its answer was lost or
/// cancelled, the organisation and its slug both stay, and agree, although the caller got an exception. When
/// the clean-up itself fails, what it had not yet removed stays: the slug can be claimed again only if the
/// organisation row is gone.
/// </para>
/// </remarks>
internal static class OrganizationSlugClaim
{
    private const string OrganizationsTable = "Organizations";
    private const string SlugsTable = "OrganizationSlugs";
    private const int MaxAttempts = 5;

    /// <exception cref="InvalidOperationException">Another organisation holds the slug.</exception>
    public static async Task CreateAsync(
        IOrganizationSlugRows rows, string organizationPartition, string organizationId,
        string slugPartition, string slug, IChangeWriter? changes, CancellationToken ct)
    {
        var (token, claimed) = await ClaimAsync(rows, organizationId, slug, ct).ConfigureAwait(false);
        bool holdsSlug;
        try
        {
            if (claimed && changes is not null)
                await changes.WriteUpsertAsync(SlugsTable, slugPartition, slug, ct).ConfigureAwait(false);

            await rows.WriteOrganizationAsync(ct).ConfigureAwait(false);
            if (changes is not null)
                await changes.WriteUpsertAsync(OrganizationsTable, organizationPartition, organizationId, ct).ConfigureAwait(false);

            (holdsSlug, token) = await ConfirmAsync(rows, organizationId, token, ct).ConfigureAwait(false);
            if (holdsSlug && changes is not null)
                await changes.WriteUpsertAsync(SlugsTable, slugPartition, slug, ct).ConfigureAwait(false);
        }
        catch when (claimed)
        {
            // Only what this call claimed: a retry that found the slug already naming its own id may be
            // racing the call that claimed it.
            try
            {
                await UndoAsync(rows, organizationPartition, organizationId, slugPartition, slug, token, changes)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The caller needs the failure that brought us here. A slug row left without an
                // organisation row is taken over by the next create; one whose organisation row could not be
                // deleted stays held by it.
            }
            throw;
        }

        if (holdsSlug) return;

        await RemoveOrganizationAsync(rows, organizationPartition, organizationId, changes).ConfigureAwait(false);
        throw Conflict(slug, holderId: null);
    }

    private static async Task<(string Token, bool Claimed)> ClaimAsync(
        IOrganizationSlugRows rows, string organizationId, string slug, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (await rows.TryAddSlugAsync(ct).ConfigureAwait(false) is { } added)
                return (added, true);

            // The slug row first and the organisation row second: the takeover is conditional on the
            // version read here, so a creator that confirms in between defeats it.
            if (await rows.ReadSlugAsync(ct).ConfigureAwait(false) is not { } holder) continue;
            if (string.Equals(holder.OrganizationId, organizationId, StringComparison.Ordinal))
                return (holder.Token, false);
            if (await rows.OrganizationExistsAsync(holder.OrganizationId, ct).ConfigureAwait(false))
                throw Conflict(slug, holder.OrganizationId);
            if (await rows.TryReplaceSlugAsync(holder.Token, ct).ConfigureAwait(false) is { } taken)
                return (taken, true);
        }

        throw Conflict(slug, holderId: null);
    }

    /// <returns>Whether this organisation owns the slug, and the token of the slug row as this call last
    /// wrote it, or <paramref name="token"/> when it wrote none.</returns>
    private static async Task<(bool Holds, string Token)> ConfirmAsync(
        IOrganizationSlugRows rows, string organizationId, string token, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (await rows.TryReplaceSlugAsync(token, ct).ConfigureAwait(false) is { } confirmed)
                return (true, confirmed);

            // A refused replace does not prove a takeover: the client may have retried one that had landed.
            if (await rows.ReadSlugAsync(ct).ConfigureAwait(false) is { } holder)
                return (string.Equals(holder.OrganizationId, organizationId, StringComparison.Ordinal), token);

            // No slug row at all. Put it back, unless the organisation has meanwhile been deleted.
            if (!await rows.OrganizationExistsAsync(organizationId, ct).ConfigureAwait(false)) return (true, token);
            if (await rows.TryAddSlugAsync(ct).ConfigureAwait(false) is { } added) return (true, added);
        }

        return (false, token);
    }

    /// <summary>Runs even when the caller has gone: the organisation row first, because the write that
    /// failed may still have landed, then the slug row.</summary>
    private static async Task UndoAsync(
        IOrganizationSlugRows rows, string organizationPartition, string organizationId,
        string slugPartition, string slug, string token, IChangeWriter? changes)
    {
        var holder = await rows.ReadSlugAsync(CancellationToken.None).ConfigureAwait(false);
        var namesUs = string.Equals(holder?.OrganizationId, organizationId, StringComparison.Ordinal);

        // Rewritten since this call claimed it, and still naming this organisation: this call's own confirming
        // write landed and its answer was lost, or another write of the same organisation has confirmed it.
        // Either way the organisation and its slug are complete and agree, so both stay.
        if (namesUs && holder!.Value.Token != token) return;

        await RemoveOrganizationAsync(rows, organizationPartition, organizationId, changes).ConfigureAwait(false);

        if (!namesUs) return;
        if (changes is not null)
            await changes.WriteAsync(SlugsTable, slugPartition, slug, CancellationToken.None).ConfigureAwait(false);
        if (!await rows.TryDeleteSlugAsync(token, CancellationToken.None).ConfigureAwait(false) && changes is not null)
            await changes.WriteUpsertAsync(SlugsTable, slugPartition, slug, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task RemoveOrganizationAsync(
        IOrganizationSlugRows rows, string organizationPartition, string organizationId, IChangeWriter? changes)
    {
        if (changes is not null)
            await changes.WriteAsync(OrganizationsTable, organizationPartition, organizationId, CancellationToken.None)
                .ConfigureAwait(false);
        await rows.DeleteOrganizationAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static InvalidOperationException Conflict(string slug, string? holderId)
        => new(holderId is null
            ? $"Slug '{slug}' is already held by another organization."
            : $"Slug '{slug}' is already held by organization '{holderId}'.");
}
