using Azure.Core;
using Azure.Data.Tables;
using Authagonal.Backup;
using Authagonal.Tools;

// ---------------------------------------------------------------------------
// Authagonal Table Storage Restore CLI
// Thin wrapper over Authagonal.Backup library.
// ---------------------------------------------------------------------------

const string Usage = """
    Authagonal Table Storage Restore Tool

    Usage:
      authagonal-restore --connection-string <conn> --input <dir> [options]

    Options:
      --connection-string <conn>   Azure Table Storage connection string
                                   (or set STORAGE_CONNECTION_STRING env var)
      --input <dir>                Backup directory to restore from
      --tables <t1,t2,...>         Comma-separated list of tables to restore
      --prefix <prefix>            Table name prefix (for multi-tenant)
      --mode <mode>                Restore mode: upsert (default), merge, or clean
      --clean-env <env>            With --mode clean, wipe only this env's rows
                                   (PartitionKey prefix "<env>|"). Omit only when the
                                   tables hold a single env — otherwise a clean restore
                                   destroys every sibling env in the same table.
      --allow-clean-from-incremental
                                   Permit --mode clean against an incremental backup.
                                   Refused by default: it would leave the table holding
                                   only the delta, destroying every unchanged row.
      --allow-clean-all-envs       Permit --mode clean with no --clean-env, emptying the
                                   whole physical table rather than one env's rows.
      --encryption-key <base64>    32-byte key-encryption key the backup was written with.
                                   Required to restore an encrypted archive.
      --manifest-key <base64>      >=32-byte HMAC key the backup was signed with. Proves the
                                   file hashes in the manifest were not rewritten along with
                                   the files. REQUIRED unless --allow-unauthenticated-manifest.
      --allow-unauthenticated-manifest
                                   Restore without --manifest-key, accepting hashes that
                                   detect corruption but not tampering.
      --allow-unencrypted          With --encryption-key, accept a backup that is not
                                   encrypted, or the plaintext tombstone file of an older one.
      --allow-unverified           Restore a backup whose manifest carries no file hashes
                                   at all (written before integrity hashing existed).
      --dry-run                    Show what would be restored without writing
                                   (writes nothing and deletes nothing)
      --help                       Show this help

    Switches may be followed by true or false. --DryRun is accepted for --dry-run.
    Any other argument, or an option without its value, is refused before anything is touched.
    """;

// The whole command line is checked first: nothing is connected to, written or deleted while any of it is not
// understood.
var cli = ToolCommands.Restore.Parse(args);
if (cli.Help)
{
    Console.WriteLine(Usage);
    return 0;
}
if (cli.Errors.Count > 0)
{
    cli.WriteErrors(Usage);
    return 1;
}

var connectionString = cli.Get("connection-string") ?? Environment.GetEnvironmentVariable("STORAGE_CONNECTION_STRING");
var inputDir = cli.Get("input");
var tableFilter = cli.Get("tables")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var prefix = cli.Get("prefix") ?? "";
var modeStr = cli.Get("mode") ?? "upsert";
var dryRun = cli.Has("dry-run");
var cleanEnv = cli.Get("clean-env");
var allowCleanIncremental = cli.Has("allow-clean-from-incremental");
var allowCleanAllEnvs = cli.Has("allow-clean-all-envs");
var allowUnverified = cli.Has("allow-unverified");
var allowUnauthenticatedManifest = cli.Has("allow-unauthenticated-manifest");
var allowUnencrypted = cli.Has("allow-unencrypted");

// RestoreOptions has carried EncryptionKey and ManifestKey since backup encryption and manifest
// signing landed, and this tool set neither: an encrypted archive was unrestorable by the shipped
// CLI, and a signed manifest was never checked by it. Both keys must come from outside the backup
// target — a vault entry, a KMS key, an environment secret on the restoring host — or they protect
// nothing.
byte[]? encryptionKey = ReadKey(cli, "--encryption-key", exactBytes: 32);
byte[]? manifestKey = ReadKey(cli, "--manifest-key", minBytes: 32);
if (KeyError is not null)
{
    Console.Error.WriteLine(KeyError);
    return 1;
}

if (connectionString is null || inputDir is null)
{
    Console.WriteLine(Usage);
    return 1;
}

var mode = modeStr.ToLowerInvariant() switch
{
    "merge" => RestoreMode.Merge,
    "clean" => RestoreMode.Clean,
    _ => RestoreMode.Upsert,
};

var clientOptions = new TableClientOptions();
clientOptions.Retry.MaxRetries = 5;
clientOptions.Retry.Delay = TimeSpan.FromMilliseconds(500);
clientOptions.Retry.MaxDelay = TimeSpan.FromSeconds(30);
clientOptions.Retry.Mode = RetryMode.Exponential;

TableServiceClient serviceClient;
try
{
    serviceClient = new TableServiceClient(connectionString, clientOptions);
}
catch (Exception)
{
    // The SDK's own message can repeat part of the string, which carries the account key.
    Console.Error.WriteLine("ERROR: --connection-string (or STORAGE_CONNECTION_STRING) is not a usable Table Storage connection string.");
    return 1;
}

// Determine the backup ID from the input path
// A trailing separator (shell completion adds one) would leave no directory name to use as the backup id.
var inputPath = inputDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
var rootDir = Path.GetDirectoryName(inputPath) ?? "";
var backupId = Path.GetFileName(inputPath);
var source = new FileSystemBackupSource(rootDir);

var options = new RestoreOptions
{
    Tables = tableFilter,
    TablePrefix = string.IsNullOrEmpty(prefix) ? null : prefix,
    Mode = mode,
    DryRun = dryRun,
    CleanEnvPrefix = string.IsNullOrEmpty(cleanEnv) ? null : $"{cleanEnv}|",
    AllowCleanFromIncremental = allowCleanIncremental,
    AllowCleanAllEnvs = allowCleanAllEnvs,
    AllowUnverified = allowUnverified,
    AllowUnauthenticatedManifest = allowUnauthenticatedManifest,
    AllowUnencrypted = allowUnencrypted,
    EncryptionKey = encryptionKey,
    ManifestKey = manifestKey,
};

var service = new RestoreService(serviceClient, source, options);
RestoreResult result;
try
{
    result = await service.RunAsync(backupId);
}
catch (Exception ex)
{
    return Failed(ex);
}

Console.WriteLine();
foreach (var (table, info) in result.Tables)
{
    var errorSuffix = info.Errors > 0 ? $" ({info.Errors} errors)" : "";
    Console.WriteLine($"  {table}: {info.Restored:N0} entities restored{errorSuffix}");
}
if (result.CleanedTables.Count > 0)
    Console.WriteLine($"  {(dryRun ? "Would clean" : "Cleaned")}: {string.Join(", ", result.CleanedTables)}");
Console.WriteLine(dryRun
    ? $"Dry run: {result.TotalRestored:N0} entities would be restored" + (result.TotalErrors > 0 ? $", {result.TotalErrors} errors" : "")
    : $"Done: {result.TotalRestored:N0} entities restored, {result.TotalErrors} errors");

return result.TotalErrors > 0 ? 2 : 0;

/// <remarks>
/// Falls back to an environment variable, exactly as --connection-string does. argv-only was the whole
/// problem: a Kubernetes CronJob or Job spec then literally contains the base64 KEK and the manifest HMAC
/// key, readable by anyone with get/list on those objects — a far wider set than holders of the Secret — and
/// present in /proc/&lt;pid&gt;/cmdline, shell history and CI logs besides.
/// </remarks>
static byte[]? ReadKey(CliArguments cli, string name, int? exactBytes = null, int? minBytes = null)
{
    var raw = cli.Get(name[2..]) ?? Environment.GetEnvironmentVariable(EnvVarFor(name));
    if (string.IsNullOrWhiteSpace(raw)) return null;

    byte[] key;
    try { key = Convert.FromBase64String(raw); }
    catch (FormatException)
    {
        KeyError = $"ERROR: {name} must be base64.";
        return null;
    }

    if (exactBytes is { } exact && key.Length != exact)
        KeyError = $"ERROR: {name} must decode to exactly {exact} bytes (got {key.Length}).";
    else if (minBytes is { } min && key.Length < min)
        KeyError = $"ERROR: {name} must decode to at least {min} bytes (got {key.Length}).";

    return KeyError is null ? key : null;
}

static int Failed(Exception ex)
{
    Console.Error.WriteLine($"ERROR: {ex.Message}");
    if (ex.InnerException is { } inner && !ex.Message.Contains(inner.Message, StringComparison.Ordinal))
        Console.Error.WriteLine($"  {inner.Message}");
    return 1;
}

/// <summary><c>--encryption-key</c> → <c>BACKUP_ENCRYPTION_KEY</c>, matching the backup tool.</summary>
static string EnvVarFor(string argName) => argName switch
{
    "--encryption-key" => "BACKUP_ENCRYPTION_KEY",
    "--manifest-key" => "BACKUP_MANIFEST_KEY",
    _ => argName.TrimStart('-').Replace('-', '_').ToUpperInvariant(),
};

partial class Program { private static string? KeyError; }
