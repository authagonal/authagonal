using System.Globalization;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;
using Authagonal.Core.Services;

namespace Authagonal.AzureProvider.Entities;

public sealed class ScimGroupEntity : ITableEntity
{
    public required string PartitionKey { get; set; }
    public required string RowKey { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public const string GroupRowKey = "group";
    public const string GroupLookupRowKey = "group-lookup";

    public required string DisplayName { get; set; }
    public string? ExternalId { get; set; }
    public string? OrganizationId { get; set; }
    public string? MemberUserIdsJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? UnconfirmedJson { get; set; }

    public static ScimGroupEntity FromModel(ScimGroup group) => new()
    {
        PartitionKey = group.Id,
        RowKey = GroupRowKey,
        DisplayName = group.DisplayName,
        ExternalId = group.ExternalId,
        OrganizationId = group.OrganizationId,
        MemberUserIdsJson = JsonSerializer.Serialize(group.MemberUserIds, AzureJsonContext.Default.ListString),
        CreatedAt = group.CreatedAt,
        UpdatedAt = group.UpdatedAt,
        UnconfirmedJson = group.Unconfirmed is null
            ? null
            : JsonSerializer.Serialize(group.Unconfirmed, AzureJsonContext.Default.ScimGroupUnconfirmed),
    };

    /// <summary>
    /// Characters of the member ids' JSON per string property. A property holds at most 64 KiB, 32K UTF-16
    /// characters, and a few thousand ids are more. The JSON is ASCII, so a split never cuts a surrogate pair.
    /// </summary>
    private const int ChunkChars = 30_000;

    private const string MembersProperty = nameof(MemberUserIdsJson);
    private const string MemberPartsProperty = "MemberUserIdsJsonParts";
    private const string UnconfirmedProperty = nameof(UnconfirmedJson);
    private const string UnconfirmedPartsProperty = "UnconfirmedJsonParts";

    /// <summary>
    /// The row as it is written: the member ids in <c>MemberUserIdsJson</c> and, past what one property holds,
    /// <c>MemberUserIdsJson1</c> and on. <c>UnconfirmedJson</c>, which holds ids too, is split the same way.
    /// </summary>
    public TableEntity ToTableEntity()
    {
        var entity = new TableEntity(PartitionKey, RowKey)
        {
            [nameof(DisplayName)] = DisplayName,
            [nameof(ExternalId)] = ExternalId,
            [nameof(OrganizationId)] = OrganizationId,
            [nameof(CreatedAt)] = CreatedAt,
            [nameof(UpdatedAt)] = UpdatedAt,
        };
        Split(entity, MembersProperty, MemberPartsProperty, MemberUserIdsJson);
        if (UnconfirmedJson is not null)
            Split(entity, UnconfirmedProperty, UnconfirmedPartsProperty, UnconfirmedJson);
        return entity;
    }

    /// <summary>Reads a row, one written with all its member ids in one property too.</summary>
    public static ScimGroupEntity FromTableEntity(TableEntity row)
    {
        return new()
        {
            PartitionKey = row.PartitionKey,
            RowKey = row.RowKey,
            Timestamp = row.Timestamp,
            ETag = row.ETag,
            DisplayName = row.GetString(nameof(DisplayName)),
            ExternalId = row.GetString(nameof(ExternalId)),
            OrganizationId = row.GetString(nameof(OrganizationId)),
            MemberUserIdsJson = Join(row, MembersProperty, row.GetInt32(MemberPartsProperty) ?? 1),
            CreatedAt = row.GetDateTimeOffset(nameof(CreatedAt)) ?? default,
            UpdatedAt = row.GetDateTimeOffset(nameof(UpdatedAt)),
            UnconfirmedJson = row.GetInt32(UnconfirmedPartsProperty) is { } marked
                ? Join(row, UnconfirmedProperty, marked)
                : null,
        };
    }

    private static void Split(TableEntity entity, string property, string partsProperty, string? value)
    {
        var json = value ?? string.Empty;
        var parts = Math.Max(1, (json.Length + ChunkChars - 1) / ChunkChars);
        for (var i = 0; i < parts; i++)
        {
            var start = i * ChunkChars;
            entity[PartName(property, i)] = json.Substring(start, Math.Min(ChunkChars, json.Length - start));
        }
        entity[partsProperty] = parts;
    }

    private static string Join(TableEntity row, string property, int parts)
    {
        var json = new StringBuilder();
        for (var i = 0; i < parts; i++)
            json.Append(row.GetString(PartName(property, i)));
        return json.ToString();
    }

    private static string PartName(string property, int i) => i == 0 ? property : property + i.ToString(CultureInfo.InvariantCulture);

    /// <remarks>
    /// Takes the partitioner because <c>PartitionKey</c> carries the <c>{env}|</c> prefix outside the live
    /// env, and this field is the model's IDENTITY — it is echoed to callers and fed straight back into
    /// <c>PK()</c> on the next write. Unstripped, a read-modify-write re-prefixes it and targets a phantom
    /// row: the update returns 200 and changes nothing. Stripping was done at two of the nine stores that
    /// needed it, so it is a required parameter here rather than a call-site convention.
    /// </remarks>
    public ScimGroup ToModel(EnvPartitioner partitioner) => new()
    {
        Id = partitioner.Strip(PartitionKey),
        DisplayName = DisplayName,
        ExternalId = ExternalId,
        OrganizationId = OrganizationId,
        MemberUserIds = string.IsNullOrEmpty(MemberUserIdsJson)
            ? []
            : JsonSerializer.Deserialize(MemberUserIdsJson, AzureJsonContext.Default.ListString) ?? [],
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
        Unconfirmed = string.IsNullOrEmpty(UnconfirmedJson)
            ? null
            : JsonSerializer.Deserialize(UnconfirmedJson, AzureJsonContext.Default.ScimGroupUnconfirmed),
        ConcurrencyToken = ETag.ToString(),
    };

    /// <summary>ExternalId index entity: PK="{orgId}|{externalId}", RK="group-lookup".</summary>
    public static ScimGroupExternalIdEntity CreateExternalIdIndex(string organizationId, string externalId, string groupId) => new()
    {
        PartitionKey = $"{organizationId}|{externalId}",
        RowKey = GroupLookupRowKey,
        GroupId = groupId,
    };
}

public sealed class ScimGroupExternalIdEntity : ITableEntity
{
    public required string PartitionKey { get; set; }
    public required string RowKey { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public required string GroupId { get; set; }
}
