using Authagonal.Tools;

namespace Authagonal.Tests;

/// <summary>The command lines the tools under <c>tools/</c> accept and refuse.</summary>
public sealed class ToolArgumentTests
{
    private static CliCommand Command(string name) => name switch
    {
        "backup" => ToolCommands.Backup,
        "restore" => ToolCommands.Restore,
        "duende" => ToolCommands.DuendeMigration,
        _ => ToolCommands.NdjsonImport,
    };

    [Theory]
    [InlineData("backup")]
    [InlineData("restore")]
    [InlineData("duende")]
    [InlineData("ndjson")]
    public void Both_dry_run_spellings_work_in_every_tool(string tool)
    {
        foreach (var spelling in new[] { "--DryRun", "--dry-run", "--dryrun", "--DRY-RUN" })
        {
            var parsed = Command(tool).Parse([spelling]);
            Assert.Empty(parsed.Errors);
            Assert.True(parsed.Has(tool is "backup" or "restore" ? "dry-run" : "DryRun"), spelling);
        }
    }

    [Theory]
    [InlineData("--dry-run", true)]
    [InlineData("--dry-run true", true)]
    [InlineData("--dry-run TRUE", true)]
    [InlineData("--dry-run false", false)]
    [InlineData("--dry-run=False", false)]
    [InlineData("--DryRun False", false)]
    [InlineData("--dry-run false --dry-run", true)]
    [InlineData("--dry-run --DryRun false", true)]
    public void A_switch_takes_an_optional_boolean(string line, bool expected)
    {
        var parsed = ToolCommands.Restore.Parse(line.Split(' '));

        Assert.Empty(parsed.Errors);
        Assert.Equal(expected, parsed.Has("dry-run"));
    }

    [Theory]
    [InlineData("backup", "--output", "  ")]
    [InlineData("backup", "--tables", ",")]
    [InlineData("backup", "--tables", " , ,")]
    [InlineData("restore", "--input", "\t")]
    [InlineData("restore", "--tables", ",")]
    [InlineData("restore", "--manifest-key", " ")]
    [InlineData("duende", "--Version", " ")]
    [InlineData("ndjson", "--Input", " ")]
    [InlineData("backup", "--prefix", " ")]
    [InlineData("restore", "--prefix", " ")]
    [InlineData("restore", "--clean-env", " ")]
    [InlineData("duende", "--SecretProvider:VaultUri", " ")]
    public void A_value_that_holds_nothing_is_refused(string tool, string name, string value)
    {
        var parsed = Command(tool).Parse([name, value]);

        Assert.Equal([$"{name} needs a value."], parsed.Errors);
    }

    [Theory]
    [InlineData("backup", "--prefix", "")]
    [InlineData("restore", "--clean-env", "")]
    [InlineData("duende", "--SecretProvider:VaultUri", "")]
    [InlineData("backup", "--tables", "Users,")]
    public void An_empty_value_stays_allowed_where_it_was(string tool, string name, string value)
    {
        var parsed = Command(tool).Parse([name, value]);

        Assert.Empty(parsed.Errors);
        Assert.Equal(value, parsed.Get(name[2..]));
    }

    [Theory]
    [InlineData("backup", "--dry-rnu")]
    [InlineData("backup", "--incremental yes")]
    [InlineData("backup", "--output")]
    [InlineData("backup", "--output --gzip")]
    [InlineData("backup", "--tables=")]
    [InlineData("backup", "extra")]
    [InlineData("backup", "/output x")]
    [InlineData("restore", "--mode clen")]
    [InlineData("restore", "--mode")]
    [InlineData("restore", "--dry-run=1")]
    [InlineData("restore", "--input x --clean")]
    [InlineData("duende", "--DyrRun true")]
    [InlineData("duende", "--DryRun yes")]
    [InlineData("duende", "--UsersMode Overwrite")]
    [InlineData("duende", "--MaxDegreeOfParallelism many")]
    [InlineData("duende", "--Source:ConnectionString")]
    [InlineData("duende", "-DryRun")]
    [InlineData("duende", "-- --DryRun true")]
    [InlineData("ndjson", "--OnDuplicate Replace")]
    [InlineData("ndjson", "--BatchSize 1.5")]
    public void What_is_not_understood_is_refused(string tool, string line)
        => Assert.NotEmpty(Command(tool).Parse(line.Split(' ')).Errors);

    [Theory]
    [InlineData("--allow-unencrypted", true)]
    [InlineData("--Allow-Unencrypted true", true)]
    [InlineData("--allow-unencrypted false", false)]
    [InlineData("--input x", false)]
    public void Restore_takes_allow_unencrypted(string line, bool expected)
    {
        var parsed = ToolCommands.Restore.Parse(line.Split(' '));

        Assert.Empty(parsed.Errors);
        Assert.Equal(expected, parsed.Has("allow-unencrypted"));
    }

    [Theory]
    [InlineData("--mode CLEAN", "clean")]
    [InlineData("--mode=Merge", "merge")]
    [InlineData("--MODE upsert", "upsert")]
    public void Enumerated_values_ignore_case(string line, string expected)
        => Assert.Equal(expected, ToolCommands.Restore.Parse(line.Split(' ')).Get("mode"));

    [Theory]
    [InlineData("--Target:ConnectionString UseDevelopmentStorage=true")]
    [InlineData("--Target:ConnectionString=UseDevelopmentStorage=true")]
    [InlineData("/Target:ConnectionString UseDevelopmentStorage=true")]
    [InlineData("/Target:ConnectionString=UseDevelopmentStorage=true")]
    [InlineData("Target:ConnectionString=UseDevelopmentStorage=true")]
    [InlineData("--target:connectionstring UseDevelopmentStorage=true")]
    public void The_migration_tool_keeps_every_spelling_the_configuration_binder_reads(string line)
    {
        var parsed = ToolCommands.DuendeMigration.Parse(line.Split(' '));

        Assert.Empty(parsed.Errors);
        Assert.Equal("UseDevelopmentStorage=true", parsed.Get("Target:ConnectionString"));
    }

    [Fact]
    public void A_repeated_option_resolves_as_it_did_before()
    {
        Assert.Equal("b", ToolCommands.DuendeMigration.Parse(["--Version", "a", "--Version", "b"]).Get("Version"));
        Assert.Equal("a", ToolCommands.Backup.Parse(["--output", "a", "--output", "b"]).Get("output"));
    }

    [Fact]
    public void Empty_values_are_kept_where_they_mean_something()
    {
        Assert.Equal("", ToolCommands.Restore.Parse(["--prefix", ""]).Get("prefix"));
        Assert.Equal("", ToolCommands.Restore.Parse(["--clean-env="]).Get("clean-env"));
        Assert.NotEmpty(ToolCommands.Restore.Parse(["--input", ""]).Errors);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("--dry-run --HELP --nonsense")]
    public void Help_is_recognised_wherever_it_appears(string line)
        => Assert.True(ToolCommands.Backup.Parse(line.Split(' ')).Help);

    [Theory]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=acct;AccountKey=c2VjcmV0LWtleS1ieXRlcw==")]
    [InlineData("c2VjcmV0LWtleS1ieXRlcw==")]
    [InlineData("c2VjcmV0LWtleS1ieXRlc2VjcmV0LWtleS1ieXRlcw")]
    [InlineData("--unknown=c2VjcmV0")]
    [InlineData("--dry-run=c2VjcmV0LWtleS1ieXRlcw==")]
    [InlineData("--mode=Server=db;Password=c2VjcmV0")]
    public void An_error_never_repeats_what_could_be_a_secret(string argument)
    {
        foreach (var tool in new[] { "backup", "restore", "duende", "ndjson" })
        {
            var errors = Command(tool).Parse([argument]).Errors;

            Assert.NotEmpty(errors);
            Assert.DoesNotContain("c2VjcmV0", string.Join(' ', errors));
        }
    }
}
