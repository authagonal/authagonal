using System.Text;

namespace Authagonal.Tests;

/// <summary>
/// An archive as the backup, restore and rollup code wrote it before a merge checked its chain: a full, three
/// incrementals, and a rollup of the full and the first incremental that ran after the second was taken. The
/// bytes are as written (UTF-8 with a preamble); the manifests are signed with <see cref="Key"/>.
/// </summary>
internal static class EarlierArchive
{
    public const string Full = "20261222-162924";
    public const string I1 = "20261222-162926-incr";
    public const string I2 = "20261222-162927-incr";
    public const string I3 = "20261222-162929-incr";
    public const string Rollup = "rolled";

    public static readonly byte[] Key = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];

    public static async Task<string> WriteAsync(string dir)
    {
        foreach (var (backup, file, content) in Files)
        {
            var folder = Directory.CreateDirectory(Path.Combine(dir, backup)).FullName;
            // Data files end each line with a newline; the manifest does not end with one.
            var text = file == "_manifest.json" ? content : content + "\n";
            await File.WriteAllTextAsync(
                Path.Combine(folder, file), text.ReplaceLineEndings("\n"), new UTF8Encoding(true));
        }

        return dir;
    }

    private static readonly (string Backup, string File, string Content)[] Files =
    [
        ("20261222-162924", "Users.jsonl",
            """
            {"@v":2,"PartitionKey":"u1","RowKey":"profile","Timestamp":"2026-12-22T16:29:24.472465+00:00","ETag":"W/\u0022datetime\u00272026-12-22T16%3A29%3A24.4724650Z\u0027\u0022","Value":"v1"}
            {"@v":2,"PartitionKey":"u2","RowKey":"profile","Timestamp":"2026-12-22T16:29:24.484555+00:00","ETag":"W/\u0022datetime\u00272026-12-22T16%3A29%3A24.4845550Z\u0027\u0022","Value":"keep"}
            {"@v":2,"PartitionKey":"u3","RowKey":"profile","Timestamp":"2026-12-22T16:29:24.4936438+00:00","ETag":"W/\u0022datetime\u00272026-12-22T16%3A29%3A24.4936438Z\u0027\u0022","Value":"doomed"}
            """),
        ("20261222-162924", "_manifest.json",
            """
            {
              "BackupId": "20261222-162924",
              "BackupTimestamp": "2026-12-22T16:29:24.5501233+00:00",
              "Mode": "full",
              "Compressed": false,
              "Watermark": null,
              "ParentBackupId": null,
              "Tables": {
                "Users": {
                  "EntityCount": 3,
                  "DurationSeconds": 0.2894858
                }
              },
              "ChangeLogTables": null,
              "TombstoneCount": 0,
              "TotalEntities": 3,
              "DurationSeconds": 0.290256,
              "FileHashes": {
                "Users.jsonl": "6b83af74fe94ba05ce0203ffdf3b8567ad1b74e78f39127cbb45950b876b2406"
              },
              "ManifestMac": "1b7927173f31ae3823f52c0e25ee5b46618ac98707c71d824f52ef7e40abce67",
              "WrappedContentKey": null
            }
            """),
        ("20261222-162926-incr", "Users.jsonl",
            """
            {"@v":2,"PartitionKey":"u1","RowKey":"profile","Timestamp":"2026-12-22T16:29:26.0786494+00:00","ETag":"W/\u0022datetime\u00272026-12-22T16%3A29%3A26.0786494Z\u0027\u0022","Value":"v2"}
            """),
        ("20261222-162926-incr", "_manifest.json",
            """
            {
              "BackupId": "20261222-162926-incr",
              "BackupTimestamp": "2026-12-22T16:29:26.1353525+00:00",
              "Mode": "incremental",
              "Compressed": false,
              "Watermark": "2026-12-22T16:29:24.5501233+00:00",
              "ParentBackupId": "20261222-162924",
              "Tables": {
                "Users": {
                  "EntityCount": 1,
                  "DurationSeconds": 0.023035
                }
              },
              "ChangeLogTables": null,
              "TombstoneCount": 1,
              "TotalEntities": 1,
              "DurationSeconds": 0.0600254,
              "FileHashes": {
                "Users.jsonl": "594062233ad5c6d3ae4ab6976cb3c5269f966bedba2936937aafd6ea24308198",
                "_tombstones.jsonl": "3bac3592fb00742bf117e39374cd373dcb653ca398822a596d2988d14e4b1647"
              },
              "ManifestMac": "b1522465f93249dcb97deffcc78dbefe47bc00146f3f6ed4c438b1a6279ba204",
              "WrappedContentKey": null
            }
            """),
        ("20261222-162926-incr", "_tombstones.jsonl",
            """
            {"Table":"Users","PartitionKey":"u3","RowKey":"profile","DeletedAt":"2026-12-22T16:29:26.1206913+00:00"}
            """),
        ("20261222-162927-incr", "Users.jsonl",
            """
            {"@v":2,"PartitionKey":"u4","RowKey":"profile","Timestamp":"2026-12-22T16:29:27.3058765+00:00","ETag":"W/\u0022datetime\u00272026-12-22T16%3A29%3A27.3058765Z\u0027\u0022","Value":"from-i2"}
            """),
        ("20261222-162927-incr", "_manifest.json",
            """
            {
              "BackupId": "20261222-162927-incr",
              "BackupTimestamp": "2026-12-22T16:29:27.308462+00:00",
              "Mode": "incremental",
              "Compressed": false,
              "Watermark": "2026-12-22T16:29:26.1353525+00:00",
              "ParentBackupId": "20261222-162924",
              "Tables": {
                "Users": {
                  "EntityCount": 1,
                  "DurationSeconds": 0.0035324
                }
              },
              "ChangeLogTables": null,
              "TombstoneCount": 0,
              "TotalEntities": 1,
              "DurationSeconds": 0.022153,
              "FileHashes": {
                "Users.jsonl": "e6a989d086355dcd5c3666f5256d76e77584f7a244a950cd005a8e5537400b35"
              },
              "ManifestMac": "55ac07b014c410df71e683ce2135cf363b21e2db6bceec85778e779cb8b4a2e8",
              "WrappedContentKey": null
            }
            """),
        ("20261222-162929-incr", "Users.jsonl",
            """
            {"@v":2,"PartitionKey":"u5","RowKey":"profile","Timestamp":"2026-12-22T16:29:29.9074778+00:00","ETag":"W/\u0022datetime\u00272026-12-22T16%3A29%3A29.9074778Z\u0027\u0022","Value":"from-i3"}
            """),
        ("20261222-162929-incr", "_manifest.json",
            """
            {
              "BackupId": "20261222-162929-incr",
              "BackupTimestamp": "2026-12-22T16:29:29.9099655+00:00",
              "Mode": "incremental",
              "Compressed": false,
              "Watermark": "2026-12-22T16:29:27.308462+00:00",
              "ParentBackupId": "20261222-162924",
              "Tables": {
                "Users": {
                  "EntityCount": 1,
                  "DurationSeconds": 0.0040498
                }
              },
              "ChangeLogTables": null,
              "TombstoneCount": 0,
              "TotalEntities": 1,
              "DurationSeconds": 0.006471,
              "FileHashes": {
                "Users.jsonl": "5c6f5680959fbb0a2b7e0a8bb3d9f084446c5653af1b0744487f88f131af6359"
              },
              "ManifestMac": "051088cf23af949199490f54d3d24d4f597377741d61e2641b1a338525463143",
              "WrappedContentKey": null
            }
            """),
        ("rolled", "Users.jsonl",
            """
            {"@v":2,"PartitionKey":"u2","RowKey":"profile","Timestamp":"2026-12-22T16:29:24.484555+00:00","ETag":"W/\u0022datetime\u00272026-12-22T16%3A29%3A24.4845550Z\u0027\u0022","Value":"keep"}
            {"@v":2,"PartitionKey":"u1","RowKey":"profile","Timestamp":"2026-12-22T16:29:26.0786494+00:00","ETag":"W/\u0022datetime\u00272026-12-22T16%3A29%3A26.0786494Z\u0027\u0022","Value":"v2"}
            """),
        ("rolled", "_manifest.json",
            """
            {
              "BackupId": "rolled",
              "BackupTimestamp": "2026-12-22T16:29:28.7064782+00:00",
              "Mode": "full",
              "Compressed": false,
              "Watermark": null,
              "ParentBackupId": null,
              "Tables": {
                "Users": {
                  "EntityCount": 2,
                  "DurationSeconds": 0
                }
              },
              "ChangeLogTables": null,
              "TombstoneCount": 0,
              "TotalEntities": 2,
              "DurationSeconds": 0.0867991,
              "FileHashes": {
                "Users.jsonl": "fdc8a9567ccb49deee690d74681828f21bd5a97376b051d2b0f1a7b9c440a9b5"
              },
              "ManifestMac": "021e7b84b53d027e6fcb9d0235ff8b361ded3bd3c10d859b5295b7a581c4357b",
              "WrappedContentKey": null
            }
            """),
    ];
}
