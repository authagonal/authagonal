using System.Text.RegularExpressions;
using Authagonal.Backup;

namespace Authagonal.Tests;

public sealed class BackupDocsTests
{
    [Theory]
    [InlineData("")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("fr")]
    [InlineData("ja")]
    [InlineData("pt")]
    [InlineData("vi")]
    [InlineData("zh-Hans")]
    public void TheChangeLogPresetRow_NamesExactlyTheCapturedTables(string language)
    {
        var page = File.ReadAllLines(Path.Combine(RepositoryRoot(), "docs", language, "backup-restore.md"));
        var row = page.Single(l => l.StartsWith("| `BackupDefaults.ChangeLoggedTables` |", StringComparison.Ordinal));
        var named = Regex.Matches(row.Split('|')[2], "`([^`]+)`").Select(m => m.Groups[1].Value);

        Assert.Equal(BackupDefaults.ChangeLoggedTables.Order(), named.Order());
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "global.json")))
            directory = directory.Parent ?? throw new InvalidOperationException("No global.json above the tests.");
        return directory.FullName;
    }
}
