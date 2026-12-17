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
    /// Columns of the base table <paramref name="table"/> in the connection's default schema, keyed
    /// case-insensitively to the name as the database spells it. Base tables only, like
    /// <see cref="TableExistsAsync"/>; and the default schema (<c>SCHEMA_NAME()</c>) because that is where an
    /// unqualified <c>FROM AspNetUsers</c> resolves, so a same-named table in another schema (or a view) cannot
    /// make the caller select columns the table it will actually read lacks.
    /// </summary>
    public static async Task<Dictionary<string, string>> GetColumnNamesAsync(this SqlConnection conn, string table, CancellationToken ct)
    {
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.COLUMN_NAME
            FROM INFORMATION_SCHEMA.COLUMNS c
            JOIN INFORMATION_SCHEMA.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
            WHERE t.TABLE_TYPE = 'BASE TABLE' AND c.TABLE_NAME = @t AND c.TABLE_SCHEMA = SCHEMA_NAME()
            """;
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
