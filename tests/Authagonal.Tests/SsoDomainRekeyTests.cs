using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// SSO domain rows written by a version that keyed them lower-cased, which for a few letters is not the key the
/// SSO gates look under. The server has to have moved them by the time it takes traffic.
/// </summary>
internal static class SsoDomainRekeyScenario
{
    /// <summary>Writes a row straight into the table under <paramref name="key"/>, as an earlier version did.</summary>
    public delegate Task RawWrite(string key, SsoDomain row);

    private const string Greek = "\u03BF\u03B4\u03CC\u03C2.gr";   // οδός.gr, final sigma
    private const string GreekKey = "\u03BF\u03B4\u03CC\u03C3.gr"; // οδόσ.gr
    private const string Micro = "\u00B5lab.de";                  // µlab.de, micro sign
    private const string LongS = "\u017Fales.com";                // ſales.com, long s
    private const string Control = "sales-corp.com";

    private static SsoDomain Row(string domain, string connection)
        => new() { Domain = domain, ProviderType = "oidc", ConnectionId = connection, Scheme = $"oidc-{connection}" };

    public static async Task OldKeyRowsAreGatedAsync(ISsoDomainStore store, RawWrite write)
    {
        var rows = new[] { Row(Greek, "greek"), Row(Micro, "micro"), Row(LongS, "longs"), Row(Control, "control") };
        foreach (var row in rows)
            await write(row.Domain.ToLowerInvariant(), row);

        await using var factory = Host(store);
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        var expected = new List<string>();
        var answered = new List<string>();
        foreach (var row in rows)
        {
            var email = $"user@{row.Domain}";
            await factory.SeedTestUserAsync(email: email, password: "Test1234!");

            var check = await client.GetFromJsonAsync<JsonElement>(
                $"/api/auth/sso-check?email={Uri.EscapeDataString(email)}");
            var connection = check.GetProperty("ssoRequired").GetBoolean()
                ? check.GetProperty("connectionId").GetString()
                : "(none)";
            var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "Test1234!" });

            expected.Add($"{row.Domain}: sso-check={row.ConnectionId} login={(int)HttpStatusCode.Conflict}");
            answered.Add($"{row.Domain}: sso-check={connection} login={(int)login.StatusCode}");
        }

        Assert.Equal(string.Join("; ", expected), string.Join("; ", answered));

        // Moved, not copied, and every field as it was.
        var stored = await store.GetAllAsync();
        Assert.Equal(
            rows.Select(Describe).Order(StringComparer.Ordinal),
            stored.Select(Describe).Order(StringComparer.Ordinal));
    }

    public static async Task ANewerRowWinsAsync(ISsoDomainStore store, RawWrite write)
    {
        await write(Greek, Row(Greek, "old-idp"));
        await write(GreekKey, Row(GreekKey, "new-idp"));

        await using var factory = Host(store);
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        var check = await client.GetFromJsonAsync<JsonElement>(
            $"/api/auth/sso-check?email={Uri.EscapeDataString($"user@{Greek}")}");
        Assert.Equal("new-idp", check.GetProperty("connectionId").GetString());

        // The row that lost is gone, and does not come back into force once the other one is deleted.
        var stored = await store.GetAllAsync();
        Assert.Equal([Describe(Row(GreekKey, "new-idp"))], stored.Select(Describe));
        Assert.Contains(factory.LogSink.Messages, m => m.Contains("old-idp") && m.Contains("new-idp"));

        await store.DeleteByConnectionAsync("new-idp");
        await SsoDomainRekey.RunAsync(store, NullLogger.Instance);
        Assert.Null(await store.GetAsync(GreekKey));
    }

    private static string Describe(SsoDomain d) => $"{d.Domain}|{d.ProviderType}|{d.ConnectionId}|{d.Scheme}";

    private static AuthagonalTestFactory Host(ISsoDomainStore store) => new()
    {
        ConfigureServices = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(store));
            services.AddHostedService<ProviderSeedService>();
        },
    };
}

[Collection("Azurite")]
public class TableSsoDomainRekeyTests(AzuriteFixture azurite)
{
    [Fact]
    public async Task RowsUnderTheEarlierKey_AreGatedOnceTheHostHasStarted()
    {
        var (store, write) = await CreateAsync();
        await SsoDomainRekeyScenario.OldKeyRowsAreGatedAsync(store, write);
    }

    [Fact]
    public async Task ARowAlreadyUnderTheNewKey_IsKept()
    {
        var (store, write) = await CreateAsync();
        await SsoDomainRekeyScenario.ANewerRowWinsAsync(store, write);
    }

    private async Task<(ISsoDomainStore, SsoDomainRekeyScenario.RawWrite)> CreateAsync()
    {
        var table = new TableServiceClient(azurite.ConnectionString).GetTableClient($"sr{Guid.NewGuid():N}");
        await table.CreateAsync();

        return (new TableSsoDomainStore(table, EnvPartitioner.Live), async (key, row) =>
            await table.AddEntityAsync(new TableEntity(key, "mapping")
            {
                ["Domain"] = row.Domain,
                ["ProviderType"] = row.ProviderType,
                ["ConnectionId"] = row.ConnectionId,
                ["Scheme"] = row.Scheme,
            }));
    }
}

public class SqlSsoDomainRekeyTests
{
    private static readonly JsonSerializerOptions Stored = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task RowsUnderTheEarlierKey_AreGatedOnceTheHostHasStarted()
    {
        await using var source = SqlTestSource.Sqlite();
        var (store, write) = await CreateAsync(source);
        await SsoDomainRekeyScenario.OldKeyRowsAreGatedAsync(store, write);
    }

    [Fact]
    public async Task ARowAlreadyUnderTheNewKey_IsKept()
    {
        await using var source = SqlTestSource.Sqlite();
        var (store, write) = await CreateAsync(source);
        await SsoDomainRekeyScenario.ANewerRowWinsAsync(store, write);
    }

    private static async Task<(ISsoDomainStore, SsoDomainRekeyScenario.RawWrite)> CreateAsync(SqlDataSource source)
    {
        await source.EnsureTableAsync("SsoDomains");
        var table = new SqlTable(source, "SsoDomains");

        return (new SqlSsoDomainStore(table, EnvPartitioner.Live), async (key, row) =>
        {
            var raw = new SqlRow(key, "mapping") { Data = JsonSerializer.Serialize(row, Stored) };
            raw.PutS("connectionId", row.ConnectionId);
            await table.PutAsync(raw, default);
        });
    }
}

[Collection("Dynamo")]
public class DynamoSsoDomainRekeyTests(DynamoFixture dynamo)
{
    private static readonly JsonSerializerOptions Stored = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task RowsUnderTheEarlierKey_AreGatedOnceTheHostHasStarted()
    {
        var (store, write) = await CreateAsync();
        await SsoDomainRekeyScenario.OldKeyRowsAreGatedAsync(store, write);
    }

    [Fact]
    public async Task ARowAlreadyUnderTheNewKey_IsKept()
    {
        var (store, write) = await CreateAsync();
        await SsoDomainRekeyScenario.ANewerRowWinsAsync(store, write);
    }

    private async Task<(ISsoDomainStore, SsoDomainRekeyScenario.RawWrite)> CreateAsync()
    {
        var db = dynamo.CreateClient();
        var name = $"sr{Guid.NewGuid():N}";
        await DynamoTableProvisioner.EnsureTableAsync(db, name);
        var table = new DynamoTable(db, name);

        return (new DynamoSsoDomainStore(table, EnvPartitioner.Live), async (key, row) =>
            await table.PutAsync(new Dictionary<string, AttributeValue>
            {
                ["pk"] = new() { S = key },
                ["sk"] = new() { S = "mapping" },
                ["data"] = new() { S = JsonSerializer.Serialize(row, Stored) },
                ["connectionId"] = new() { S = row.ConnectionId },
            }, default));
    }
}

public class SsoDomainRekeyTests
{
    [Fact]
    public async Task NothingIsWritten_WhenNoRowNeedsMoving()
    {
        var store = new CountingSsoDomainStore();
        // Already where it belongs; spelled in capitals, which lower-casing keyed the same; and moved on an
        // earlier start, which leaves the domain spelled as it was.
        await store.Inner.UpsertAsync(Row("sales-corp.com", "a"));
        await store.Inner.UpsertAsync(Row("Acme.example", "b"));
        await store.Inner.UpsertAsync(Row("\u017Fales.com", "c"));

        await SsoDomainRekey.RunAsync(store, NullLogger.Instance);

        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task AStoreThatCannotBeRead_StopsTheStart()
    {
        var store = new CountingSsoDomainStore { Failure = new InvalidOperationException("unreachable") };
        await using var factory = new AuthagonalTestFactory
        {
            ConfigureServices = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISsoDomainStore>(store));
                services.AddHostedService<ProviderSeedService>();
            },
        };

        var thrown = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Equal("unreachable", thrown.Message);
    }

    /// <summary>
    /// A domain whose normalised form normalised again differed would be looked for under another key than
    /// the one it was saved under. No code point does that.
    /// </summary>
    [Fact]
    public void Normalize_GivesTheSameAnswerTwice_ForEveryCodePoint()
    {
        var unstable = new List<int>();
        for (var codePoint = 0; codePoint <= 0x10FFFF; codePoint++)
        {
            if (codePoint is >= 0xD800 and <= 0xDFFF) continue;
            var once = EmailDomain.Normalize(char.ConvertFromUtf32(codePoint));
            if (!string.Equals(once, EmailDomain.Normalize(once), StringComparison.Ordinal))
                unstable.Add(codePoint);
        }

        Assert.Empty(unstable);
    }

    private static SsoDomain Row(string domain, string connection)
        => new() { Domain = domain, ProviderType = "oidc", ConnectionId = connection, Scheme = "oidc" };

    private sealed class CountingSsoDomainStore : ISsoDomainStore
    {
        public InMemorySsoDomainStore Inner { get; } = new();
        public int Writes { get; private set; }
        public Exception? Failure { get; init; }

        public Task<SsoDomain?> GetAsync(string domain, CancellationToken ct = default) => Inner.GetAsync(domain, ct);

        public Task<IReadOnlyList<SsoDomain>> GetAllAsync(CancellationToken ct = default)
            => Failure is null ? Inner.GetAllAsync(ct) : throw Failure;

        public Task UpsertAsync(SsoDomain domain, CancellationToken ct = default)
        {
            Writes++;
            return Inner.UpsertAsync(domain, ct);
        }

        public Task DeleteAsync(string domain, CancellationToken ct = default)
        {
            Writes++;
            return Inner.DeleteAsync(domain, ct);
        }

        public Task DeleteByConnectionAsync(string connectionId, CancellationToken ct = default)
        {
            Writes++;
            return Inner.DeleteByConnectionAsync(connectionId, ct);
        }
    }
}
