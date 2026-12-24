namespace Authagonal.Core.Services;

/// <summary>Characters Azure Table Storage refuses in a PartitionKey or RowKey.</summary>
public static class StorageKeyCharacters
{
    /// <summary>
    /// True for <c>/ \ # ?</c>. The service refuses control characters too; test those with
    /// <see cref="char.IsControl(char)"/>.
    /// </summary>
    public static bool IsKeyHostile(char c) => c is '/' or '\\' or '#' or '?';
}
