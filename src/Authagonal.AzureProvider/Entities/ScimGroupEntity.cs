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

    /// <summary>Names the rows that hold the unconfirmed change, when it is kept outside this one.</summary>
    public string? WriteId { get; set; }

    public string? MarkName { get; set; }

    public int MarkRows { get; set; }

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
        WriteId = group.WriteId,
        UnconfirmedJson = group.Unconfirmed is null
            ? null
            : JsonSerializer.Serialize(group.Unconfirmed, AzureJsonContext.Default.ScimGroupUnconfirmed),
    };

    /// <summary>
    /// Characters of JSON per string property. A property holds at most 64 KiB, 32K UTF-16 characters, and a few
    /// thousand ids are more. The JSON is ASCII, so a split never cuts a surrogate pair.
    /// </summary>
    private const int ChunkChars = 30_000;

    /// <summary>
    /// The most one property holds. A value no longer than this stays in one, where a server that knows no
    /// parts, one being upgraded or rolled back to, reads all of it.
    /// </summary>
    private const int PropertyChars = 32_768;

    private const string MembersProperty = nameof(MemberUserIdsJson);
    private const string MemberPartsProperty = "MemberUserIdsJsonParts";
    private const string UnconfirmedProperty = nameof(UnconfirmedJson);
    private const string UnconfirmedPartsProperty = "UnconfirmedJsonParts";
    private const string MarkNameProperty = "UnconfirmedRows";
    private const string MarkRowsProperty = "UnconfirmedRowCount";

    /// <summary>The longest mark the group's own row carries; an entity holds 1 MiB and the members need most of it.</summary>
    private const int MarkInlineChars = 16_000;

    /// <summary>Characters of a mark's JSON to each row of its own.</summary>
    private const int MarkRowChars = 10 * ChunkChars;

    public static string MarkRowKey(string name, int row) => $"mark|{name}|{row.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Takes a mark too large for the group's row out of it, into rows of its own in the same partition, and
    /// returns them; they are written before the row that names them.
    /// </summary>
    public IReadOnlyList<TableEntity> MoveMarkOut()
    {
        if (UnconfirmedJson is not { Length: > MarkInlineChars } json)
            return [];

        // A new name each time, so that no write changes what another's row names.
        MarkName = Guid.NewGuid().ToString("N");
        var rows = new List<TableEntity>();
        for (var start = 0; start < json.Length; start += MarkRowChars)
        {
            var row = new TableEntity(PartitionKey, MarkRowKey(MarkName, rows.Count));
            Split(row, UnconfirmedProperty, UnconfirmedPartsProperty,
                json.Substring(start, Math.Min(MarkRowChars, json.Length - start)));
            rows.Add(row);
        }

        MarkRows = rows.Count;
        UnconfirmedJson = null;
        return rows;
    }

    /// <summary>The part of a mark's JSON that one of its own rows holds.</summary>
    public static string ReadMarkRow(TableEntity row) =>
        Join(row, UnconfirmedProperty, row.GetInt32(UnconfirmedPartsProperty) ?? 1);

    /// <summary>
    /// The row as it is written: the member ids in <c>MemberUserIdsJson</c> and, past what one property holds,
    /// <c>MemberUserIdsJson1</c> and on, each a whole array of its share of the ids, so that a server that reads the
    /// first alone reads a shorter group. <c>UnconfirmedJson</c>, which holds ids too and which such a server does
    /// not read, is cut into the same number of characters a property.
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
            [nameof(WriteId)] = WriteId,
        };
        SplitMembers(entity, MemberUserIdsJson);
        if (UnconfirmedJson is not null)
            Split(entity, UnconfirmedProperty, UnconfirmedPartsProperty, UnconfirmedJson);
        if (MarkName is not null)
        {
            entity[MarkNameProperty] = MarkName;
            entity[MarkRowsProperty] = MarkRows;
        }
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
            MemberUserIdsJson = JoinMembers(row),
            CreatedAt = row.GetDateTimeOffset(nameof(CreatedAt)) ?? default,
            UpdatedAt = row.GetDateTimeOffset(nameof(UpdatedAt)),
            WriteId = row.GetString(nameof(WriteId)),
            UnconfirmedJson = row.GetInt32(UnconfirmedPartsProperty) is { } marked
                ? Join(row, UnconfirmedProperty, marked)
                : null,
            MarkName = row.GetString(MarkNameProperty),
            MarkRows = row.GetInt32(MarkRowsProperty) ?? 0,
        };
    }

    private static void SplitMembers(TableEntity entity, string? value)
    {
        var json = value ?? string.Empty;
        if (json.Length <= PropertyChars)
        {
            entity[MembersProperty] = json;
            entity[MemberPartsProperty] = 1;
            return;
        }

        var parts = 0;
        var share = new List<string>();
        var length = 1; // the opening bracket; each id adds itself and the comma or bracket after it
        foreach (var id in JsonSerializer.Deserialize(json, AzureJsonContext.Default.ListString)!)
        {
            var adds = JsonSerializer.Serialize(id, AzureJsonContext.Default.String).Length + 1;
            if (share.Count > 0 && length + adds > ChunkChars)
            {
                Put();
                share.Clear();
                length = 1;
            }
            share.Add(id);
            length += adds;
        }
        Put();
        entity[MemberPartsProperty] = parts;

        void Put() => entity[PartName(MembersProperty, parts++)] =
            JsonSerializer.Serialize(share, AzureJsonContext.Default.ListString);
    }

    private static string? JoinMembers(TableEntity row)
    {
        var parts = row.GetInt32(MemberPartsProperty) ?? 1;
        if (parts == 1)
            return row.GetString(MembersProperty);

        var ids = new List<string>();
        for (var i = 0; i < parts; i++)
            ids.AddRange(JsonSerializer.Deserialize(row.GetString(PartName(MembersProperty, i)), AzureJsonContext.Default.ListString)!);
        return JsonSerializer.Serialize(ids, AzureJsonContext.Default.ListString);
    }

    private static void Split(TableEntity entity, string property, string partsProperty, string? value)
    {
        var json = value ?? string.Empty;
        var size = json.Length <= PropertyChars ? PropertyChars : ChunkChars;
        var parts = Math.Max(1, (json.Length + size - 1) / size);
        for (var i = 0; i < parts; i++)
        {
            var start = i * size;
            entity[PartName(property, i)] = json.Substring(start, Math.Min(size, json.Length - start));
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
        WriteId = WriteId,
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
