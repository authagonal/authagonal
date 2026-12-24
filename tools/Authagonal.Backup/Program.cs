using Azure.Core;
using Azure.Data.Tables;
using Authagonal.Backup;
using Authagonal.Tools;

// ---------------------------------------------------------------------------
// Authagonal Table Storage Backup CLI
// Thin wrapper over Authagonal.Backup library.
// ---------------------------------------------------------------------------

const string Usage = """
    Authagonal Table Storage Backup Tool

    Usage:
      authagonal-backup --connection-string <conn> [options]

    Options:
      --connection-string <conn>   Azure Table Storage connection string
                                   (or set STORAGE_CONNECTION_STRING env var)
      --output <dir>               Output directory (default: ./backups)
      --incremental                Only back up entities changed since last backup
      --tables <t1,t2,...>         Comma-separated list of tables to back up
      --prefix <prefix>            Table name prefix (for multi-tenant)
      --gzip                       Compress backup files with gzip (.jsonl.gz)
      --encryption-key <base64>    32-byte AES-256 key-encryption key. Encrypts every data file with
                                   AES-256-GCM under a per-backup content key, wrapped under this one
                                   and recorded in the manifest. Keep it OUTSIDE the backup target —
                                   an envelope whose key sits beside the archive protects nothing.
      --manifest-key <base64>      >=32-byte HMAC key. Signs the manifest, so a restore holding the
                                   same key can prove the recorded file hashes were not rewritten
                                   along with the files they describe. Without it the hashes detect
                                   corruption but not tampering. Keep it OUTSIDE the backup target.
      --dry-run                    Show what would be backed up without writing
      --help                       Show this help

    Switches may be followed by true or false. --DryRun is accepted for --dry-run.
    Any other argument, or an option without its value, is refused before anything is touched.
    """;

// The whole command line is checked first: nothing is connected to or written while any of it is not understood.
var cli = ToolCommands.Backup.Parse(args);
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
var outputRoot = cli.Get("output") ?? "./backups";

// Both keys accept an environment variable, exactly as --connection-string already does.
//
// argv-only was the whole problem: the shipped image puts these in the container's command line, so a
// Kubernetes CronJob spec literally contains the base64 KEK and the manifest HMAC key. Anyone with
// get/list on cronjobs or pods in that namespace — a far wider set than holders of the Secret, and
// routinely granted to read-only dashboards and CI service accounts — reads both with
// `kubectl get cronjob -o yaml`. The same values sit in /proc/<pid>/cmdline for any process on the node
// and in any shell history or CI log that assembled the command. The connection string had an env path
// for exactly this reason; the two keys that protect the archive did not.
byte[]? encryptionKey = null;
var encryptionKeyArg = cli.Get("encryption-key")
    ?? Environment.GetEnvironmentVariable("BACKUP_ENCRYPTION_KEY");
if (!string.IsNullOrWhiteSpace(encryptionKeyArg))
{
    try { encryptionKey = Convert.FromBase64String(encryptionKeyArg); }
    catch (FormatException)
    {
        Console.Error.WriteLine("ERROR: --encryption-key must be base64.");
        return 1;
    }

    if (encryptionKey.Length != 32)
    {
        Console.Error.WriteLine($"ERROR: --encryption-key must decode to exactly 32 bytes (got {encryptionKey.Length}).");
        return 1;
    }
}
// The manifest MAC. BackupOptions has carried this since manifest signing landed and no CLI flag
// ever set it, so every backup the shipped tool produced was unsigned — the library could
// authenticate a manifest that nothing in the release could actually sign.
byte[]? manifestKey = null;
var manifestKeyArg = cli.Get("manifest-key")
    ?? Environment.GetEnvironmentVariable("BACKUP_MANIFEST_KEY");
if (!string.IsNullOrWhiteSpace(manifestKeyArg))
{
    try { manifestKey = Convert.FromBase64String(manifestKeyArg); }
    catch (FormatException)
    {
        Console.Error.WriteLine("ERROR: --manifest-key must be base64.");
        return 1;
    }

    if (manifestKey.Length < 32)
    {
        Console.Error.WriteLine($"ERROR: --manifest-key must decode to at least 32 bytes (got {manifestKey.Length}).");
        return 1;
    }
}
var incremental = cli.Has("incremental");
var tableFilter = cli.Get("tables")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var prefix = cli.Get("prefix") ?? "";
var dryRun = cli.Has("dry-run");
var useGzip = cli.Has("gzip");

if (connectionString is null)
{
    Console.WriteLine(Usage);
    return 1;
}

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
var normalizedPrefix = string.IsNullOrEmpty(prefix) ? null : prefix;
// Nests this run's backups under {outputRoot}/{prefix}/ — see FileSystemBackupTarget's constructor
// remarks. Without it, two --prefix values run against the same --output within the same
// wall-clock second shared a directory (backupId alone named it, with one-second resolution).
var target = new FileSystemBackupTarget(outputRoot, normalizedPrefix);

var options = new BackupOptions
{
    Tables = tableFilter,
    TablePrefix = normalizedPrefix,
    Incremental = incremental,
    Gzip = useGzip,
    DryRun = dryRun,
    EncryptionKey = encryptionKey,
    ManifestKey = manifestKey,
};

// Say what is about to be written in the clear, before writing it.
//
// The archive is plaintext JSONL and the only warning that existed was about SigningKeys. It is not
// the only table that warrants one: MfaCredentials holds TOTP seeds, which are directly replayable —
// whoever reads one generates that user's second factor indefinitely, undetectably, with no rotation
// short of re-enrolling them. An operator running "back up the identity provider" should not have to
// infer that from the table list.
var selected = (options.Tables ?? BackupDefaults.Tables)
    .Where(t => BackupDefaults.SecretBearingTables.ContainsKey(t))
    .Where(t => options.IncludeSigningKeys || !string.Equals(t, "SigningKeys", StringComparison.OrdinalIgnoreCase))
    .ToList();

if (selected.Count > 0 && !dryRun && encryptionKey is null)
{
    Console.Error.WriteLine();
    Console.Error.WriteLine("This backup will contain credential material in CLEARTEXT:");
    foreach (var table in selected)
        Console.Error.WriteLine($"  {table,-24} {BackupDefaults.SecretBearingTables[table]}");
    Console.Error.WriteLine();
    Console.Error.WriteLine("Files are created owner-only, which is not encryption. Pass --encryption-key");
    Console.Error.WriteLine("to encrypt the archive, or store it somewhere encrypted and access-controlled");
    Console.Error.WriteLine("and treat it as a credential.");
    Console.Error.WriteLine();
}

var service = new BackupService(serviceClient, target, options)
{
    // So that an incremental can say the full it follows was not asked for one of its tables.
    ChainSource = new FileSystemBackupSource(outputRoot, normalizedPrefix),
};
BackupManifest manifest;
try
{
    manifest = await service.RunAsync();
}
catch (Exception ex)
{
    return Failed(ex);
}

Console.WriteLine();
Console.WriteLine($"Backup: {manifest.BackupId}");
// Restore's --input wants the actual directory, which is nested under the prefix when one is set —
// print it rather than making the operator reconstruct it from --prefix themselves.
var backupDir = normalizedPrefix is null
    ? Path.Combine(outputRoot, manifest.BackupId)
    : Path.Combine(outputRoot, normalizedPrefix, manifest.BackupId);
Console.WriteLine($"Location: {backupDir}");
Console.WriteLine($"Mode: {manifest.Mode}");
foreach (var (table, info) in manifest.Tables)
{
    Console.WriteLine($"  {table}: {info.EntityCount:N0} entities ({info.DurationSeconds:F1}s)");
}
if (manifest.TombstoneCount > 0)
    Console.WriteLine($"  Tombstones: {manifest.TombstoneCount:N0}");
Console.WriteLine($"Done: {manifest.TotalEntities:N0} entities in {manifest.DurationSeconds:F1}s");

return 0;

static int Failed(Exception ex)
{
    Console.Error.WriteLine($"ERROR: {ex.Message}");
    if (ex.InnerException is { } inner && !ex.Message.Contains(inner.Message, StringComparison.Ordinal))
        Console.Error.WriteLine($"  {inner.Message}");
    return 1;
}
