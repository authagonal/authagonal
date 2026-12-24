using System.Diagnostics;
using Authagonal.Backup;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>The tools under <c>tools/</c> run as processes.</summary>
[Collection("Azurite")]
public sealed class ToolProcessTests(AzuriteFixture azurite)
{
    private const string Backup = "Authagonal.Backup";
    private const string Restore = "Authagonal.Restore";
    private const string Migration = "Authagonal.Migration.Cli";

    internal static async Task<(int Exit, string Output, string Error)> RunToolAsync(string project, params string[] args)
    {
        // bin/<configuration>/<framework> of this project, the same two folders the tool was built into.
        var framework = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var root = framework;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Authagonal.slnx")))
            root = root.Parent;
        Assert.NotNull(root);

        var assembly = project switch { Backup => "authagonal-backup", Restore => "authagonal-restore", _ => project };
        var dll = Path.Combine(root.FullName, "tools", project, "bin", framework.Parent!.Name, framework.Name, assembly + ".dll");
        Assert.True(File.Exists(dll), $"{dll} was not built.");

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        start.ArgumentList.Add(dll);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment.Remove("STORAGE_CONNECTION_STRING");

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }

        return (process.ExitCode, await output, await error);
    }

    [Theory]
    [InlineData(Backup)]
    [InlineData(Restore)]
    [InlineData(Migration)]
    public async Task An_unknown_option_is_refused_with_exit_code_1(string tool)
    {
        var run = await RunToolAsync(tool, "--no-such-option");

        Assert.Equal(1, run.Exit);
        Assert.Contains("ERROR: unknown option --no-such-option.", run.Error);
    }

    [Theory]
    [InlineData(Backup)]
    [InlineData(Restore)]
    [InlineData(Migration)]
    public async Task Help_is_written_to_stdout_with_exit_code_0(string tool)
    {
        var run = await RunToolAsync(tool, "--help");

        Assert.Equal(0, run.Exit);
        Assert.Contains("Usage:", run.Output);
        Assert.Equal("", run.Error);
    }

    [Theory]
    [InlineData("--Source:ConnectionString", "Server=db;Password=hunter2;NoSuchKeyword=1", "UseDevelopmentStorage=true")]
    [InlineData("--Source:ConnectionString", "hunter2", "UseDevelopmentStorage=true")]
    [InlineData("--Target:ConnectionString", "Server=db", "AccountName=a;AccountKey=hunter2;nonsense")]
    [InlineData("--Target:ConnectionString", "Server=db", "hunter2")]
    public async Task A_connection_string_that_cannot_be_read_is_refused_without_repeating_it(
        string bad, string source, string target)
    {
        var run = await RunToolAsync(Migration,
            "--Source:ConnectionString", source, "--Target:ConnectionString", target,
            "--AllowPlaintextSecrets", "--AllowPlaintextPii", "--DryRun");

        Assert.Equal(1, run.Exit);
        Assert.Contains($"ERROR: {bad} is not a usable", run.Error);
        Assert.DoesNotContain("hunter2", run.Output + run.Error);
        Assert.DoesNotContain("Unhandled exception", run.Error);
        Assert.DoesNotContain("NoSuchKeyword", run.Output + run.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_import_refuses_an_unreadable_target_without_repeating_it()
    {
        var input = Path.GetTempFileName();
        try
        {
            var run = await RunToolAsync(Migration, "import-ndjson-users", "--Input", input,
                "--Target:ConnectionString", "AccountName=a;AccountKey=hunter2;nonsense", "--AllowPlaintextPii");

            Assert.Equal(1, run.Exit);
            Assert.Contains("ERROR: --Target:ConnectionString is not a usable", run.Error);
            Assert.DoesNotContain("hunter2", run.Output + run.Error);
            Assert.DoesNotContain("Unhandled exception", run.Error);
        }
        finally
        {
            File.Delete(input);
        }
    }

    [Fact]
    public async Task The_restore_tool_accepts_an_input_with_a_trailing_separator()
    {
        var service = new TableServiceClient(azurite.ConnectionString);
        var prefix = $"slash{Guid.NewGuid():N}";
        var users = service.GetTableClient($"{prefix}Users");
        await users.CreateIfNotExistsAsync();
        await users.AddEntityAsync(new TableEntity("u1", "profile") { ["UserId"] = "u1" });

        var dir = Path.Combine(Path.GetTempPath(), prefix);
        try
        {
            var backup = await new BackupService(service, new FileSystemBackupTarget(dir),
                new BackupOptions { TablePrefix = prefix, Gzip = false }).RunAsync();

            var restorePrefix = $"slashr{Guid.NewGuid():N}";
            var run = await RunToolAsync(Restore,
                "--connection-string", azurite.ConnectionString,
                "--input", Path.Combine(dir, backup.BackupId) + Path.DirectorySeparatorChar,
                "--prefix", restorePrefix, "--allow-unauthenticated-manifest");

            Assert.True(run.Exit == 0, run.Output + run.Error);
            var restored = await service.GetTableClient($"{restorePrefix}Users").GetEntityAsync<TableEntity>("u1", "profile");
            Assert.Equal("u1", restored.Value.GetString("UserId"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_failed_restore_exits_with_code_1_and_a_message()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing{Guid.NewGuid():N}");

        var run = await RunToolAsync(Restore,
            "--connection-string", azurite.ConnectionString,
            "--input", missing, "--allow-unauthenticated-manifest");

        Assert.Equal(1, run.Exit);
        Assert.Contains($"ERROR: Backup '{Path.GetFileName(missing)}' was not found", run.Error);
        Assert.DoesNotContain("Unhandled exception", run.Error);
    }

    [Fact]
    public async Task A_failed_backup_exits_with_code_1_and_a_message()
    {
        // A file where the output directory belongs, so writing the backup fails.
        var output = Path.GetTempFileName();
        try
        {
            var run = await RunToolAsync(Backup,
                "--connection-string", azurite.ConnectionString,
                "--output", output, "--tables", "Users", "--prefix", $"fail{Guid.NewGuid():N}");

            Assert.Equal(1, run.Exit);
            Assert.Contains("ERROR: ", run.Error);
            Assert.Contains(output, run.Error);
            Assert.DoesNotContain("Unhandled exception", run.Error);
        }
        finally
        {
            File.Delete(output);
        }
    }
}
