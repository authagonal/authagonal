using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;

namespace Authagonal.AzureProvider.Entities;

public sealed class BrandingSetEntity : ITableEntity
{
    public required string PartitionKey { get; set; }
    public required string RowKey { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public const string BrandingSetPartition = "brandingset";

    public string BrandingJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public static BrandingSetEntity FromModel(BrandingSet set) => new()
    {
        PartitionKey = BrandingSetPartition,
        RowKey = set.Name,
        BrandingJson = set.BrandingJson,
        CreatedAt = set.CreatedAt,
        UpdatedAt = set.UpdatedAt,
    };

    public BrandingSet ToModel() => new()
    {
        Name = RowKey,
        BrandingJson = BrandingJson,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
    };
}
