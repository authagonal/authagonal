using Azure.Data.Tables;
using Microsoft.Data.SqlClient;
using Testcontainers.Azurite;

namespace Authagonal.Tests;

public partial class DuendeMigrationArchetypeTests
{
    [Fact]
    public async Task The_built_tool_reports_a_dry_run_and_creates_no_table()
    {
        // Its own Azurite: the shared one already holds other tests' tables.
        await using var azurite = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest").Build();
        await azurite.StartAsync();
        var csb = await CreateDatabaseAsync("ToolDryRun");
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await Exec(conn, PdfShapedUsersDdl);
            await AddUser(conn, "tool-dry-1", "tool-dry-1@tool.test", null, twoFactor: false);
        }

        var run = await ToolProcessTests.RunToolAsync("Authagonal.Migration.Cli",
            "--Source:ConnectionString", csb.ConnectionString,
            "--Target:ConnectionString", azurite.GetConnectionString(),
            "--AllowPlaintextSecrets", "--AllowPlaintextPii", "--dry-run");

        Assert.True(run.Exit == 0, run.Output + run.Error);
        Assert.Contains("** DRY RUN", run.Output);
        Assert.Contains("\"UsersCreated\": 1,", run.Output);
        var tables = new List<string>();
        await foreach (var table in new TableServiceClient(azurite.GetConnectionString()).QueryAsync())
            tables.Add(table.Name);
        Assert.Empty(tables);
    }
}
