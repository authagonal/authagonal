using System.Globalization;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.AwsProvider.Stores;

/// <summary>DynamoDB <see cref="IScimGroupStore"/>. Primary group rows (pk = groupId, sk = "group")
/// plus an external-id index (pk = "{orgId}|{externalId}", sk = "group-lookup"). Membership lookups
/// scan and filter in-process, mirroring the Azure store (members live inside the group document).
/// A large <see cref="ScimGroup.Unconfirmed"/> is kept beside the document in items of its own
/// (pk = groupId, sk = "mark|{mark}|{n}"), since it names ids the document may hold already.</summary>
public sealed class DynamoScimGroupStore(
    DynamoTable groups,
    DynamoTable groupExternalIds,
    EnvPartitioner partitioner,
    IChangeWriter? tombstones = null) : IScimGroupStore
{
    private const string GroupSk = "group";
    private const string GroupLookupSk = "group-lookup";

    /// <summary>
    /// The version the conditional write compares. A group made, or last written, by a release that had none
    /// carries no attribute, which is itself the version its next write has to find.
    /// </summary>
    private const string VersionAttribute = "_v";

    private const string MarkAttribute = "mark";
    private const string MarkPartsAttribute = "markParts";

    /// <summary>The longest mark the group's own item carries; an item holds 400 KB and the members need most of it.</summary>
    private const int MarkInlineChars = 16_000;

    /// <summary>Characters of a mark's JSON, which is ASCII, to each item of its own.</summary>
    private const int MarkPartChars = 350_000;

    public async Task<ScimGroup?> GetAsync(string groupId, CancellationToken ct = default)
    {
        var item = await groups.GetAsync(partitioner.PK(groupId), GroupSk, ct).ConfigureAwait(false);
        return await ReadAsync(item, ct).ConfigureAwait(false);
    }

    public async Task<ScimGroup?> FindByExternalIdAsync(string organizationId, string externalId, CancellationToken ct = default)
    {
        var idx = await groupExternalIds.GetAsync(partitioner.PK($"{organizationId}|{externalId}"), GroupLookupSk, ct).ConfigureAwait(false);
        return idx is null ? null : await GetAsync(idx.GetStr("groupId"), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScimGroup>> GetGroupsByUserIdAsync(string userId, CancellationToken ct = default)
    {
        var result = new List<ScimGroup>();
        await foreach (var group in ScanGroupsAsync(ct).ConfigureAwait(false))
            if (group.MemberUserIds.Contains(userId)) result.Add(group);
        return result;
    }

    public async Task<(IReadOnlyList<ScimGroup> Groups, int TotalCount)> ListAsync(
        string? organizationId, int startIndex, int count, CancellationToken ct = default)
    {
        var all = new List<ScimGroup>();
        await foreach (var group in ScanGroupsAsync(ct).ConfigureAwait(false))
            if (organizationId is null || string.Equals(group.OrganizationId, organizationId, StringComparison.Ordinal))
                all.Add(group);

        var paged = all.OrderBy(g => g.CreatedAt).Skip(startIndex - 1).Take(count).ToList();
        return (paged, all.Count);
    }

    public async Task CreateAsync(ScimGroup group, CancellationToken ct = default)
    {
        group.WriteId = Guid.NewGuid().ToString("N");
        var (item, parts) = GroupItem(group);
        await PutMarkAsync(parts, ct).ConfigureAwait(false);
        try
        {
            await groups.PutAsync(item, ct).ConfigureAwait(false);
        }
        catch (AmazonDynamoDBException ex) when (DynamoErrors.IsItemTooLarge(ex))
        {
            await DeleteMarkAsync(item, ct).ConfigureAwait(false);
            throw TooLarge(ex);
        }
        if (!string.IsNullOrEmpty(group.ExternalId) && !string.IsNullOrEmpty(group.OrganizationId))
            await groupExternalIds.PutAsync(ExternalIdItem(group.OrganizationId, group.ExternalId, group.Id), ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(ScimGroup group, CancellationToken ct = default)
    {
        if (!await TryReplaceAsync(group, ct).ConfigureAwait(false))
            await CreateAsync(group, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryReplaceAsync(ScimGroup group, CancellationToken ct = default)
    {
        group.WriteId = Guid.NewGuid().ToString("N");
        // The last writer wins here, but it still has to move the version on, or a conditional write that read
        // the group before this one would find the version it expects and erase it. Losing the version to
        // another writer is another write landing, so going round again always follows somebody's progress.
        // Every write is over the row just read, so a group that is gone stays gone.
        while (await groups.GetAsync(partitioner.PK(group.Id), GroupSk, ct).ConfigureAwait(false) is { } existing)
        {
            if (await PutOverAsync(group, existing, ct).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    public async Task<bool> TryUpdateAsync(ScimGroup group, CancellationToken ct = default)
    {
        group.WriteId = Guid.NewGuid().ToString("N");
        var existing = await groups.GetAsync(partitioner.PK(group.Id), GroupSk, ct).ConfigureAwait(false);
        return existing is not null
            && Token(existing.GetN(VersionAttribute)) == group.ConcurrencyToken
            && await PutOverAsync(group, existing, ct).ConfigureAwait(false);
    }

    private async Task<bool> PutOverAsync(
        ScimGroup group, Dictionary<string, AttributeValue> existing, CancellationToken ct)
    {
        var version = existing.GetN(VersionAttribute);
        var (item, parts) = GroupItem(group);
        item.PutN(VersionAttribute, version + 1);
        // Every mark item there is before this write adds its own: the one being replaced, and any left behind.
        var earlier = await MarkKeysAsync(partitioner.PK(group.Id), ct).ConfigureAwait(false);
        // Before the item that names them.
        await PutMarkAsync(parts, ct).ConfigureAwait(false);
        bool written;
        try
        {
            written = await groups.UpdateIfVersionAsync(item, existing.ContainsKey(VersionAttribute) ? version : null, ct)
                .ConfigureAwait(false);
        }
        catch (AmazonDynamoDBException ex) when (DynamoErrors.IsItemTooLarge(ex))
        {
            await DeleteMarkAsync(item, ct).ConfigureAwait(false);
            throw TooLarge(ex);
        }

        if (!written)
        {
            // The SDK makes a write whose answer it lost again, and that one finds the row the first one wrote.
            var now = await groups.GetAsync(partitioner.PK(group.Id), GroupSk, ct).ConfigureAwait(false);
            // A mark's name is new with each write, so a row that names this one's is this write, whatever it says.
            var named = now is not null && now.ContainsKey(MarkAttribute) && item.ContainsKey(MarkAttribute)
                && now.GetStr(MarkAttribute) == item.GetStr(MarkAttribute);
            if (!named && (now is null || now.GetN(VersionAttribute) != version + 1 || !Read(now).IsSameWriteAs(group)))
            {
                // Refused, so no item names these. A write that threw keeps them: it may have landed.
                await DeleteMarkAsync(item, ct).ConfigureAwait(false);
                return false;
            }
        }

        group.ConcurrencyToken = Token(version + 1);
        // This write replaced the item it read, so none of those is named now, and a write still under way
        // that put one of them there was made over an older item and will be refused.
        await DeleteMarkItemsAsync(partitioner.PK(group.Id), earlier, ct).ConfigureAwait(false);
        await ReindexAsync(Read(existing), group, ct).ConfigureAwait(false);
        return true;
    }

    private static StoreItemTooLargeException TooLarge(AmazonDynamoDBException ex)
        => new("DynamoDB holds at most 400 KB in one group.", ex);

    private async Task ReindexAsync(ScimGroup old, ScimGroup group, CancellationToken ct)
    {
        // Drop a stale external-id index entry if the (org, externalId) pair changed.
        if (!string.IsNullOrEmpty(old.ExternalId) && !string.IsNullOrEmpty(old.OrganizationId) &&
            (!string.Equals(old.ExternalId, group.ExternalId, StringComparison.Ordinal) ||
             !string.Equals(old.OrganizationId, group.OrganizationId, StringComparison.Ordinal)))
        {
            await DeleteExternalIdAsync(old.OrganizationId, old.ExternalId, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(group.ExternalId) && !string.IsNullOrEmpty(group.OrganizationId))
            await groupExternalIds.PutAsync(ExternalIdItem(group.OrganizationId, group.ExternalId, group.Id), ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string groupId, CancellationToken ct = default)
    {
        var groupPk = partitioner.PK(groupId);
        var existing = await groups.GetAsync(groupPk, GroupSk, ct).ConfigureAwait(false);
        if (existing is null) return;

        var group = Read(existing);
        if (!string.IsNullOrEmpty(group.ExternalId) && !string.IsNullOrEmpty(group.OrganizationId))
            await DeleteExternalIdAsync(group.OrganizationId, group.ExternalId, ct).ConfigureAwait(false);

        await groups.DeleteAsync(groupPk, GroupSk, ct).ConfigureAwait(false);
        if (tombstones is not null) await tombstones.WriteAsync("ScimGroups", groupPk, GroupSk, ct).ConfigureAwait(false);
        await DeleteMarkItemsAsync(groupPk, await MarkKeysAsync(groupPk, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    private async IAsyncEnumerable<ScimGroup> ScanGroupsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var (filter, values) = DynamoClientStore.ConfigScanFilter(partitioner, GroupSk);
        // The group roles are worked out from this straight after a group is written, and have to see that write.
        await foreach (var item in groups.ScanAsync(filter, values, ct, consistentRead: true).ConfigureAwait(false))
            if (await ReadAsync(item, ct).ConfigureAwait(false) is { } group)
                yield return group;
    }

    private async Task DeleteExternalIdAsync(string organizationId, string externalId, CancellationToken ct)
    {
        var pk = partitioner.PK($"{organizationId}|{externalId}");
        await groupExternalIds.DeleteAsync(pk, GroupLookupSk, ct).ConfigureAwait(false);
        if (tombstones is not null) await tombstones.WriteAsync("ScimGroupExternalIds", pk, GroupLookupSk, ct).ConfigureAwait(false);
    }

    /// <summary>The group's item, and the items its mark goes in when it is too large to go in that one.</summary>
    private (Dictionary<string, AttributeValue> Item, List<Dictionary<string, AttributeValue>> Parts) GroupItem(ScimGroup group)
    {
        var pk = partitioner.PK(group.Id);
        var item = Dyn.Item(pk, GroupSk);
        var parts = new List<Dictionary<string, AttributeValue>>();
        var mark = group.Unconfirmed;
        var json = mark is null ? null : JsonSerializer.Serialize(mark, AwsJsonContext.Default.ScimGroupUnconfirmed);
        if (json is null || json.Length <= MarkInlineChars)
        {
            item.PutS("data", JsonSerializer.Serialize(group, AwsJsonContext.Default.ScimGroup));
            return (item, parts);
        }

        // A new name each time, so that no write changes what another's item names.
        var name = Guid.NewGuid().ToString("N");
        for (var start = 0; start < json.Length; start += MarkPartChars)
        {
            var part = Dyn.Item(pk, MarkSk(name, parts.Count));
            part.PutS("data", json.Substring(start, Math.Min(MarkPartChars, json.Length - start)));
            parts.Add(part);
        }

        item.PutS(MarkAttribute, name);
        item.PutN(MarkPartsAttribute, parts.Count);
        group.Unconfirmed = null;
        try
        {
            item.PutS("data", JsonSerializer.Serialize(group, AwsJsonContext.Default.ScimGroup));
        }
        finally
        {
            group.Unconfirmed = mark;
        }

        return (item, parts);
    }

    private static string MarkSk(string name, long part) => $"mark|{name}|{part.ToString(CultureInfo.InvariantCulture)}";

    private async Task PutMarkAsync(List<Dictionary<string, AttributeValue>> parts, CancellationToken ct)
    {
        foreach (var part in parts)
            await groups.PutAsync(part, ct).ConfigureAwait(false);
    }

    /// <summary>Removes the items an item's mark was in. One left behind is named by nothing.</summary>
    private Task DeleteMarkAsync(Dictionary<string, AttributeValue> item, CancellationToken ct)
        => item.ContainsKey(MarkAttribute)
            ? DeleteMarkItemsAsync(
                item.GetStr("pk"),
                Enumerable.Range(0, (int)item.GetN(MarkPartsAttribute)).Select(i => MarkSk(item.GetStr(MarkAttribute), i)),
                ct)
            : Task.CompletedTask;

    /// <summary>The sort keys of every mark item in a group's partition, named or not.</summary>
    private async Task<List<string>> MarkKeysAsync(string pk, CancellationToken ct)
    {
        var values = new Dictionary<string, AttributeValue> { [":mark"] = new() { S = "mark|" } };
        var keys = new List<string>();
        await foreach (var item in groups.QueryAsync(
                           pk, "begins_with(sk, :mark)", values: values, consistentRead: true, ct: ct).ConfigureAwait(false))
            keys.Add(item.GetStr("sk"));
        return keys;
    }

    private async Task DeleteMarkItemsAsync(string pk, IEnumerable<string> keys, CancellationToken ct)
    {
        foreach (var sk in keys)
        {
            await groups.DeleteAsync(pk, sk, ct).ConfigureAwait(false);
            if (tombstones is not null) await tombstones.WriteAsync("ScimGroups", pk, sk, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The group an item holds, with the mark it keeps elsewhere.</summary>
    private async Task<ScimGroup?> ReadAsync(Dictionary<string, AttributeValue>? item, CancellationToken ct)
    {
        while (item is not null)
        {
            var group = Read(item);
            if (!item.ContainsKey(MarkAttribute))
                return group;

            var name = item.GetStr(MarkAttribute);
            var json = new System.Text.StringBuilder();
            var whole = true;
            for (var i = 0; whole && i < item.GetN(MarkPartsAttribute); i++)
            {
                if (await groups.GetAsync(item.GetStr("pk"), MarkSk(name, i), ct).ConfigureAwait(false) is { } part)
                    json.Append(part.GetStr("data"));
                else
                    whole = false;
            }

            if (whole)
            {
                group.Unconfirmed = JsonSerializer.Deserialize(json.ToString(), AwsJsonContext.Default.ScimGroupUnconfirmed);
                return group;
            }

            // Somebody has written or deleted the group since this item was read, and removed what it names.
            var now = await groups.GetAsync(item.GetStr("pk"), GroupSk, ct).ConfigureAwait(false);
            if (now is not null && now.ContainsKey(MarkAttribute) && now.GetStr(MarkAttribute) == name)
                throw new InvalidOperationException($"SCIM group {group.Id} has lost part of its unconfirmed change.");
            item = now;
        }

        return null;
    }

    private Dictionary<string, AttributeValue> ExternalIdItem(string organizationId, string externalId, string groupId)
    {
        var item = Dyn.Item(partitioner.PK($"{organizationId}|{externalId}"), GroupLookupSk);
        item.PutS("groupId", groupId);
        return item;
    }

    private static ScimGroup Read(Dictionary<string, AttributeValue> item)
    {
        var group = JsonSerializer.Deserialize(item.GetStr("data"), AwsJsonContext.Default.ScimGroup)!;
        group.ConcurrencyToken = Token(item.GetN(VersionAttribute));
        return group;
    }

    private static string Token(long version) => version.ToString(CultureInfo.InvariantCulture);
}
