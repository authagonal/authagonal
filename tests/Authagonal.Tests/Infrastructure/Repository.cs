using System.Runtime.CompilerServices;

namespace Authagonal.Tests.Infrastructure;

/// <summary>Where the checkout the tests were built from is.</summary>
internal static class Repository
{
    private const string Marker = "Authagonal.slnx";

    /// <summary>
    /// The folder holding the solution. Looked for above this source file first, so tests built to a folder outside
    /// the repository still find it, then above the output folder, for a build that rewrites its source paths.
    /// </summary>
    public static string Root() =>
        Above(Path.GetDirectoryName(ThisFile())) ?? Above(AppContext.BaseDirectory)
        ?? throw new InvalidOperationException($"No {Marker} above the test sources or the tests.");

    /// <summary>
    /// The assembly of a tool under <c>tools/</c>. A build to a folder of its own puts it beside the tests; otherwise
    /// it is in the tool's bin/&lt;configuration&gt;/&lt;framework&gt;, the same two folders as the tests'.
    /// </summary>
    public static string ToolAssembly(string project, string assembly)
    {
        var output = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var beside = Path.Combine(output.FullName, assembly + ".dll");
        if (File.Exists(beside)) return beside;

        var dll = Path.Combine(Root(), "tools", project, "bin", output.Parent!.Name, output.Name, assembly + ".dll");
        Assert.True(File.Exists(dll), $"{dll} was not built.");
        return dll;
    }

    private static string? Above(string? start)
    {
        var directory = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, Marker)))
            directory = directory.Parent;
        return directory?.FullName;
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
