using Azure;
using Azure.Data.Tables;

namespace Authagonal.AzureProvider.Entities;

public sealed class UserFirstNameEntity : ITableEntity
{
    public required string PartitionKey { get; set; }
    public required string RowKey { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    /// <summary>
    /// Number of leading characters of the normalized name that form the
    /// PartitionKey. With 2, a population of 1M users spreads across ~200–400
    /// active partitions in real distributions (a few thousand rows per active
    /// PK), lifting the write ceiling from ~2k ops/sec (one global "all"
    /// partition) to N×2k ops/sec. Names shorter than this length use the whole
    /// name as their PK; SearchAsync requires a query of at least this many
    /// chars to use the name index (callers can require a min input length on
    /// admin search UIs to keep queries single-partition).
    /// </summary>
    public const int PartitionKeyLength = 2;

    public required string UserId { get; set; }

    /// <summary>
    /// PartitionKey for a normalized name. Returns the first
    /// <see cref="PartitionKeyLength"/> Unicode scalar values, or the whole name if shorter.
    /// Caller is responsible for normalization (upper-cased trim).
    /// </summary>
    /// <remarks>
    /// Scalars rather than UTF-16 code units: a name whose second character is non-BMP ("A😀…") cut at
    /// two code units yields a bare high surrogate, which Table Storage rejects as a PartitionKey — so
    /// the index write for that user failed rather than the search merely missing.
    /// </remarks>
    public static string GetPartitionKey(string normalizedName)
        => TableKey.Encode(Authagonal.Core.Services.TextPrefix.Take(normalizedName, PartitionKeyLength));

    // A name too long to fit beside the id is cut, never the id: such a key was refused whole, so no row is
    // stored under it.
    public static string MakeRowKey(string normalizedFirstName, string userId)
    {
        var user = TableKey.ForUserId(userId);
        return $"{TableKey.EncodeWithin(normalizedFirstName, TableKey.MaxLength - user.Length - 1)}|{user}";
    }

    public static UserFirstNameEntity Create(string normalizedFirstName, string userId) => new()
    {
        PartitionKey = GetPartitionKey(normalizedFirstName),
        RowKey = MakeRowKey(normalizedFirstName, userId),
        UserId = userId,
    };
}
