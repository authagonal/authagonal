using Microsoft.Data.SqlClient;

namespace Authagonal.Migration;

internal static class SqlReaderExtensions
{
    public static string? GetStringOrNull(this SqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static async Task<bool> TableExistsAsync(this SqlConnection conn, string table, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_NAME = @t";
        cmd.Parameters.AddWithValue("@t", table);
        var count = (int)(await cmd.ExecuteScalarAsync(ct))!;
        return count > 0;
    }

    /// <summary>
    /// Columns of the user table <paramref name="table"/>, keyed case-insensitively to the name as the database
    /// spells it. The name is resolved by <c>OBJECT_ID(@t, N'U')</c>, i.e. exactly the way an unqualified
    /// <c>FROM AspNetUsers</c> resolves it (the caller's default schema first, then dbo), so the probe describes
    /// the table the caller's SELECT will read. <c>N'U'</c> restricts it to a user table: a view of that name, or
    /// nothing, resolves to NULL and yields no rows.
    /// </summary>
    public static async Task<Dictionary<string, string>> GetColumnNamesAsync(this SqlConnection conn, string table, CancellationToken ct)
    {
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT c.name FROM sys.columns c WHERE c.object_id = OBJECT_ID(@t, N'U')";
        cmd.Parameters.AddWithValue("@t", table);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var name = reader.GetString(0);
            columns[name] = name;
        }
        return columns;
    }
}
