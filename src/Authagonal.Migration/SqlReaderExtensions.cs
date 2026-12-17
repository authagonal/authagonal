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
    /// Columns of <paramref name="table"/>, keyed case-insensitively to the name as the database spells
    /// it, scoped the same way <see cref="TableExistsAsync"/> scopes its table lookup (by name, via
    /// INFORMATION_SCHEMA).
    /// </summary>
    public static async Task<Dictionary<string, string>> GetColumnNamesAsync(this SqlConnection conn, string table, CancellationToken ct)
    {
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = @t";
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
