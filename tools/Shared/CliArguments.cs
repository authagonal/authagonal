using System.Globalization;
using System.Text.RegularExpressions;

// Compiled into each tool under tools/ (and into the test project) rather than shipped as a library.
namespace Authagonal.Tools;

internal enum CliOptionKind
{
    Text,
    /// <summary>A boolean switch: bare means true, a following <c>true</c>/<c>false</c> is its value.</summary>
    Switch,
    Integer,
    /// <summary>One of <see cref="CliOption.Choices"/>, case ignored.</summary>
    Choice,
}

/// <param name="Name">The canonical name, without the leading dashes.</param>
internal sealed record CliOption(string Name, CliOptionKind Kind = CliOptionKind.Text)
{
    public string[] Aliases { get; init; } = [];
    public string[] Choices { get; init; } = [];
    public bool AllowEmpty { get; init; }
    /// <summary>The value is a comma-separated list that must name at least one item.</summary>
    public bool NameList { get; init; }
}

/// <summary>The command lines the tools accept. Anything not listed here is refused.</summary>
internal static class ToolCommands
{
    private static CliOption Text(string name, bool allowEmpty = false) => new(name) { AllowEmpty = allowEmpty };
    private static CliOption Switch(string name, params string[] aliases) => new(name, CliOptionKind.Switch) { Aliases = aliases };
    private static CliOption NameList(string name) => new(name) { NameList = true };
    private static CliOption Integer(string name) => new(name, CliOptionKind.Integer);
    private static CliOption Choice(string name, params string[] choices) => new(name, CliOptionKind.Choice) { Choices = choices };

    public static readonly CliCommand Backup = new(
    [
        Text("connection-string"), Text("output"), Switch("incremental"), NameList("tables"),
        Text("prefix", allowEmpty: true), Switch("gzip"), Text("encryption-key"), Text("manifest-key"),
        Switch("dry-run", "DryRun"),
    ]);

    public static readonly CliCommand Restore = new(
    [
        Text("connection-string"), Text("input"), NameList("tables"), Text("prefix", allowEmpty: true),
        Choice("mode", "upsert", "merge", "clean"), Text("clean-env", allowEmpty: true),
        Switch("allow-clean-from-incremental"), Switch("allow-clean-all-envs"),
        Text("encryption-key"), Text("manifest-key"), Switch("allow-unauthenticated-manifest"),
        Switch("allow-unverified"), Switch("allow-unencrypted"), Switch("dry-run", "DryRun"),
    ]);

    // The two Migration CLI commands bind through Microsoft.Extensions.Configuration.CommandLine, which also
    // reads "/key value", "/key=value" and "key=value"; those spellings stay accepted.
    public static readonly CliCommand DuendeMigration = new(
    [
        Text("Source:ConnectionString"), Text("Target:ConnectionString"), Switch("Enabled"),
        Switch("DryRun", "dry-run"), Text("Version"), Choice("UsersMode", "CreateOnly", "Upsert"),
        Switch("MigrateClients"), Switch("MigrateRefreshTokens"), Switch("SourceGrantKeysAreUnhashed"),
        Integer("MaxDegreeOfParallelism"), Integer("LeaseWaitMinutes"), Integer("StartupDelaySeconds"),
        Text("SecretProvider:VaultUri", allowEmpty: true), Switch("SecretProvider:RequireVaultReferences"),
        Switch("AllowPlaintextSecrets"), Switch("AllowPlaintextPii"),
    ])
    { ConfigurationForms = true };

    public static readonly CliCommand NdjsonImport = new(
    [
        Text("Input"), Text("Target:ConnectionString"), Switch("DryRun", "dry-run"),
        Choice("OnDuplicate", "Skip", "Fail", "Update"), Integer("BatchSize"), Switch("AllowUnknownFields"),
        Switch("ContinueOnError"), Switch("AllowPlaintextPii"),
    ])
    { ConfigurationForms = true };
}

internal sealed partial class CliCommand(CliOption[] options)
{
    public IReadOnlyList<CliOption> Options => options;

    /// <summary>Also accept <c>/key</c> and <c>key=value</c>, the other spellings the configuration binder reads.</summary>
    public bool ConfigurationForms { get; init; }

    /// <summary>
    /// Reads the whole command line before anything acts on it. A repeated option keeps its first value for the
    /// hand-parsed tools (a switch stays on once turned on) and its last for the configuration-bound ones.
    /// </summary>
    public CliArguments Parse(IReadOnlyList<string> args)
    {
        var result = new CliArguments();
        if (args.Any(IsHelp))
        {
            result.Help = true;
            return result;
        }

        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (!TryMatch(token, out var option, out var value))
            {
                result.Errors.Add(Unknown(token, i));
                continue;
            }

            var name = "--" + option.Name;
            if (value is null)
            {
                var next = i + 1 < args.Count ? args[i + 1] : null;
                // "--x" or a known option spelled any other way is the next option, never a value. A bare
                // "name=value" only counts after a switch: a connection string has that shape too.
                var nextIsOption = next is null
                    || next.StartsWith("--", StringComparison.Ordinal)
                    || (TryMatch(next, out _, out var inline) && (inline is null || option.Kind == CliOptionKind.Switch));

                if (option.Kind == CliOptionKind.Switch)
                {
                    value = nextIsOption ? "true" : args[++i];
                }
                else if (nextIsOption)
                {
                    result.Errors.Add($"{name} needs a value.");
                    continue;
                }
                else
                {
                    value = args[++i];
                }
            }

            switch (option.Kind)
            {
                case CliOptionKind.Switch when !bool.TryParse(value, out _):
                    result.Errors.Add($"{name} takes true or false{Got(value)}.");
                    continue;
                case CliOptionKind.Integer when !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _):
                    result.Errors.Add($"{name} takes a whole number{Got(value)}.");
                    continue;
                case CliOptionKind.Choice:
                    var choice = option.Choices.FirstOrDefault(c => c.Equals(value, StringComparison.OrdinalIgnoreCase));
                    if (choice is null)
                    {
                        result.Errors.Add($"{name} takes one of {string.Join(", ", option.Choices)}{Got(value)}.");
                        continue;
                    }
                    value = choice;
                    break;
                case CliOptionKind.Text when string.IsNullOrWhiteSpace(value) && !(option.AllowEmpty && value.Length == 0):
                case CliOptionKind.Text when option.NameList
                    && value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length == 0:
                    result.Errors.Add($"{name} needs a value.");
                    continue;
            }

            // A hand-parsed switch was on if it appeared at all, so a later occurrence can still turn one on.
            if (ConfigurationForms || (option.Kind == CliOptionKind.Switch && bool.Parse(value)))
                result.Values[option.Name] = value;
            else
                result.Values.TryAdd(option.Name, value);
        }

        return result;
    }

    private bool IsHelp(string token) =>
        token.Equals("--help", StringComparison.OrdinalIgnoreCase) || token.Equals("-h", StringComparison.Ordinal)
        || (ConfigurationForms && (token.Equals("/help", StringComparison.OrdinalIgnoreCase) || token == "/?"));

    private bool TryMatch(string token, out CliOption option, out string? inlineValue)
    {
        option = null!;
        inlineValue = null;

        int start;
        if (token.StartsWith("--", StringComparison.Ordinal)) start = 2;
        else if (ConfigurationForms && token.StartsWith('/')) start = 1;
        else if (ConfigurationForms && !token.StartsWith('-') && token.Contains('=')) start = 0;
        else return false;

        var separator = token.IndexOf('=');
        var key = separator < 0 ? token[start..] : token[start..separator];
        var found = options.FirstOrDefault(o =>
            o.Name.Equals(key, StringComparison.OrdinalIgnoreCase)
            || o.Aliases.Contains(key, StringComparer.OrdinalIgnoreCase));
        if (found is null) return false;

        option = found;
        if (separator >= 0) inlineValue = token[(separator + 1)..];
        return true;
    }

    // An argument that is not understood may be a connection string or a key that lost its option name, so only
    // something shaped like an option name, or a short plain word, is ever repeated back.
    private static string Unknown(string token, int index)
    {
        var separator = token.IndexOf('=');
        var head = separator < 0 ? token : token[..separator];
        if (OptionName().IsMatch(head))
            return $"unknown option {head}.";
        return PlainWord().IsMatch(token)
            ? $"unexpected argument '{token}'."
            : $"unexpected argument at position {index + 1} (not shown: it may be a secret).";
    }

    private static string Got(string value) => PlainWord().IsMatch(value) ? $", not '{value}'" : "";

    [GeneratedRegex(@"^(--[A-Za-z][A-Za-z0-9:_-]{0,63}|[-/][A-Za-z][A-Za-z0-9:_-]{0,38})$")]
    private static partial Regex OptionName();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex PlainWord();
}

internal sealed class CliArguments
{
    public bool Help { get; set; }
    public List<string> Errors { get; } = [];
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string name) => Values.GetValueOrDefault(name);

    public bool Has(string name) => Values.TryGetValue(name, out var value) && bool.Parse(value);

    /// <summary>The arguments respelled as <c>--Name=value</c>, for the configuration binder.</summary>
    public string[] ToConfigurationArgs() => [.. Values.Select(v => $"--{v.Key}={v.Value}")];

    /// <summary>Writes what was wrong, then <paramref name="usage"/>, to stderr.</summary>
    public void WriteErrors(string usage)
    {
        foreach (var error in Errors)
            Console.Error.WriteLine($"ERROR: {error}");
        Console.Error.WriteLine();
        Console.Error.WriteLine(usage);
    }
}
