using Azure;
using Azure.Data.Tables;

namespace Authagonal.AzureProvider.Entities;

public sealed class UserLastNameEntity : ITableEntity
{
    public required string PartitionKey { get; set; }
    public required string RowKey { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    /// <summary>
    /// First-N-char-prefix PartitionKey scheme — see
    /// <see cref="UserFirstNameEntity.PartitionKeyLength"/> for the rationale.
    /// </summary>
    public const int PartitionKeyLength = 2;

    public required string UserId { get; set; }

    public static string GetPartitionKey(string normalizedName)
        => TableKey.Encode(normalizedName.Length >= PartitionKeyLength
            ? normalizedName[..PartitionKeyLength]
            : normalizedName);

    // A name too long to fit beside the id is cut, never the id: such a key was refused whole, so no row is
    // stored under it.
    public static string MakeRowKey(string normalizedLastName, string userId)
    {
        var user = TableKey.ForUserId(userId);
        return $"{TableKey.EncodeWithin(normalizedLastName, TableKey.MaxLength - user.Length - 1)}|{user}";
    }

    public static UserLastNameEntity Create(string normalizedLastName, string userId) => new()
    {
        PartitionKey = GetPartitionKey(normalizedLastName),
        RowKey = MakeRowKey(normalizedLastName, userId),
        UserId = userId,
    };
}
