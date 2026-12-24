using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>An organization deleted while an update of it is under way stays deleted.</summary>
public abstract class OrganizationDeletedUnderUpdateScenarios : IAsyncLifetime
{
    private Func<Task>? _beforeNextWrite;

    /// <summary>A store over the same tables each call. A hooked one runs what the test queued, once, before
    /// the next write of an organization's row.</summary>
    protected abstract Task<IOrganizationStore> StoreAsync(bool hooked = false);

    protected async Task BeforeWriteAsync()
    {
        if (Interlocked.Exchange(ref _beforeNextWrite, null) is { } queued)
            await queued();
    }

    public virtual Task InitializeAsync() => Task.CompletedTask;
    public virtual Task DisposeAsync() => Task.CompletedTask;

    private static Organization Organization()
    {
        var id = "org_" + Guid.NewGuid().ToString("N");
        return new()
        {
            Id = id, Slug = "s" + id[^20..], DisplayName = "Acme", CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    private static async Task AssertGoneAsync(IOrganizationStore store, Organization organization)
    {
        Assert.Null(await store.GetAsync(organization.Id));
        Assert.Null(await store.GetBySlugAsync(organization.Slug));
        Assert.DoesNotContain(await store.ListAsync(), o => o.Id == organization.Id);
    }

    [Fact]
    public async Task ADeleteLandingInsideAnUpsert_StaysDeleted()
    {
        var plain = await StoreAsync();
        var organization = Organization();
        await plain.UpsertAsync(organization);
        var store = await StoreAsync(hooked: true);
        var read = (await store.GetAsync(organization.Id))!;
        read.DisplayName = "Renamed";
        _beforeNextWrite = () => plain.DeleteAsync(organization.Id);

        var error = await Record.ExceptionAsync(() => store.UpsertAsync(read));

        Assert.Null(_beforeNextWrite);
        await AssertGoneAsync(plain, organization);
        Assert.IsAssignableFrom<InvalidOperationException>(error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplaceOfADeletedOne_WritesNothing(bool duringTheWrite)
    {
        var plain = await StoreAsync();
        var organization = Organization();
        await plain.UpsertAsync(organization);
        var store = await StoreAsync(hooked: true);
        var read = (await store.GetAsync(organization.Id))!;
        read.DisplayName = "Renamed";
        if (duringTheWrite)
            _beforeNextWrite = () => plain.DeleteAsync(organization.Id);
        else
            await plain.DeleteAsync(organization.Id);

        Assert.False(await store.TryReplaceAsync(read));

        Assert.Null(_beforeNextWrite);
        await AssertGoneAsync(plain, organization);
    }

    [Fact]
    public async Task AnUpsertOfOneThatIsStillThere_IsWritten()
    {
        var store = await StoreAsync();
        var organization = Organization();
        await store.UpsertAsync(organization);
        organization.DisplayName = "Renamed";

        await store.UpsertAsync(organization);

        Assert.Equal("Renamed", (await store.GetAsync(organization.Id))!.DisplayName);
    }

    [Fact]
    public async Task AnUpdateReadBeforeADeleteAndACreateOfTheSameId_WritesNothing()
    {
        var plain = await StoreAsync();
        var organization = Organization();
        await plain.UpsertAsync(organization);
        var store = await StoreAsync(hooked: true);
        _beforeNextWrite = async () =>
        {
            await plain.DeleteAsync(organization.Id);
            organization.DisplayName = "Made again";
            await plain.UpsertAsync(organization);
        };

        var written = await store.TryUpdateAsync(organization.Id, read =>
        {
            read.DisplayName = "Stale";
            return true;
        });

        Assert.Null(_beforeNextWrite);
        Assert.False(written);
        Assert.Equal("Made again", (await plain.GetAsync(organization.Id))!.DisplayName);
    }

    [Theory]
    [InlineData("rename")]
    [InlineData("addDomain")]
    [InlineData("removeDomain")]
    [InlineData("verifyDomain")]
    [InlineData("signInRules")]
    [InlineData("scimSettings")]
    public async Task AnAdminChangeOverlappingTheDelete_Is404_AndItStaysDeleted(string change)
    {
        var plain = await StoreAsync();
        var organization = Organization();
        organization.Domains = [new() { Domain = "acme.example", VerificationToken = "", CreatedAt = DateTimeOffset.UtcNow }];
        var (proxy, gate) = DeletedAfterRead.Wrap(plain);
        await using var factory = new AuthagonalTestFactory
        {
            OverrideStores = services => services.AddSingleton(proxy),
        };
        using var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(client));
        await plain.UpsertAsync(organization);
        var url = $"/api/v1/organizations/{organization.Id}";
        gate.DeleteAfterRead = organization.Id;

        var response = change switch
        {
            "rename" => await client.PutAsJsonAsync(url, new { name = "Renamed" }),
            "addDomain" => await client.PostAsJsonAsync($"{url}/domains", new { domain = "other.example" }),
            "removeDomain" => await client.DeleteAsync($"{url}/domains/acme.example"),
            // A claim with no token is given one, which is a write.
            "verifyDomain" => await client.PostAsync($"{url}/domains/acme.example/verify", null),
            "signInRules" => await client.PutAsJsonAsync($"{url}/sign-in-rules", new { methods = new[] { "password" } }),
            _ => await client.PutAsJsonAsync($"{url}/scim", new { defaultRole = (string?)null }),
        };

        Assert.Null(gate.DeleteAfterRead);
        await AssertGoneAsync(plain, organization);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}

/// <summary>An organization store in which one organization is deleted just after it is next read.</summary>
public class DeletedAfterRead : DispatchProxy
{
    private IOrganizationStore _inner = null!;

    public string? DeleteAfterRead { get; set; }

    public static (IOrganizationStore Store, DeletedAfterRead Gate) Wrap(IOrganizationStore inner)
    {
        var proxy = Create<IOrganizationStore, DeletedAfterRead>();
        var self = (DeletedAfterRead)(object)proxy;
        self._inner = inner;
        return (proxy, self);
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == nameof(IOrganizationStore.GetAsync) && (string)args![0]! == DeleteAfterRead)
        {
            DeleteAfterRead = null;
            return ReadThenDeleteAsync((string)args[0]!);
        }

        return method.Invoke(_inner, args);
    }

    private async Task<Organization?> ReadThenDeleteAsync(string id)
    {
        var read = await _inner.GetAsync(id);
        await _inner.DeleteAsync(id);
        return read;
    }
}

public abstract class SqlOrganizationDeletedUnderUpdateScenarios : OrganizationDeletedUnderUpdateScenarios
{
    // A file rather than a shared in-memory database, so concurrent writers wait instead of failing.
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"authagonal-ou-{Guid.NewGuid():N}.db");

    protected virtual ISqlDialect Dialect() => new SqliteDialect($"Data Source={_file};Pooling=False");

    protected override async Task<IOrganizationStore> StoreAsync(bool hooked = false)
    {
        var dialect = Dialect();
        if (hooked) dialect = new HookedDialect(dialect, BeforeWriteAsync);
        var t = await new SqlDataSource(dialect).EnsureTablesAsync(["Organizations", "OrganizationSlugs"]);
        return new SqlOrganizationStore(t["Organizations"], t["OrganizationSlugs"], EnvPartitioner.Live);
    }

    public override Task DisposeAsync()
    {
        foreach (var path in new[] { _file, _file + "-wal", _file + "-shm" })
            File.Delete(path);
        return Task.CompletedTask;
    }

    /// <summary>Every write of a row's attributes asks the dialect for their parameter as it is built.</summary>
    private sealed class HookedDialect(ISqlDialect inner, Func<Task> beforeWrite) : ISqlDialect
    {
        public string Name => inner.Name;
        public System.Data.Common.DbConnection CreateConnection() => inner.CreateConnection();
        public Task PrepareAsync(System.Data.Common.DbConnection connection, CancellationToken ct)
            => inner.PrepareAsync(connection, ct);
        public string TableRef(string table) => inner.TableRef(table);
        public string AttrExpression(string attribute, string? alias = null) => inner.AttrExpression(attribute, alias);
        public string AttrsWith(params (string Attribute, string Value)[] assignments) => inner.AttrsWith(assignments);

        public string AttrsParameter
        {
            get
            {
                beforeWrite().GetAwaiter().GetResult();
                return inner.AttrsParameter;
            }
        }

        public IReadOnlyList<string> CreateTableStatements(string table) => inner.CreateTableStatements(table);
        public Task VerifyTableAsync(System.Data.Common.DbConnection connection, string table, CancellationToken ct)
            => inner.VerifyTableAsync(connection, table, ct);
    }
}

public sealed class SqliteOrganizationDeletedUnderUpdateTests : SqlOrganizationDeletedUnderUpdateScenarios;

[Collection("Postgres")]
public sealed class PostgresOrganizationDeletedUnderUpdateTests(PostgresFixture postgres)
    : SqlOrganizationDeletedUnderUpdateScenarios
{
    private readonly string _schema = $"ou{Guid.NewGuid():N}";

    protected override ISqlDialect Dialect()
        => new PostgresDialect(postgres.ConnectionString, schema: _schema, allowUnverifiedTls: true);
}

[Collection("Dynamo")]
public sealed class DynamoOrganizationDeletedUnderUpdateTests(DynamoFixture dynamo)
    : OrganizationDeletedUnderUpdateScenarios
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"ou{Guid.NewGuid():N}"[..16];

    protected override async Task<IOrganizationStore> StoreAsync(bool hooked = false)
    {
        async Task<DynamoTable> T(string name, IAmazonDynamoDB? db = null)
        {
            await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
            return new DynamoTable(db ?? _db, $"{_prefix}{name}");
        }

        var organizations = await T(
            "Orgs", hooked ? new HookedClient(_db.Config.ServiceURL, BeforeWriteAsync) : null);
        return new DynamoOrganizationStore(organizations, await T("Slugs"), EnvPartitioner.Live);
    }

    private sealed class HookedClient(string serviceUrl, Func<Task> beforeWrite)
        : AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
            new AmazonDynamoDBConfig { ServiceURL = serviceUrl })
    {
        public override async Task<PutItemResponse> PutItemAsync(
            PutItemRequest request, CancellationToken cancellationToken = default)
        {
            await beforeWrite();
            return await base.PutItemAsync(request, cancellationToken);
        }
    }
}

[Collection("Azurite")]
public sealed class AzureOrganizationDeletedUnderUpdateTests(AzuriteFixture azurite)
    : OrganizationDeletedUnderUpdateScenarios
{
    private readonly string _prefix = $"ou{Guid.NewGuid():N}"[..16];

    protected override Task<IOrganizationStore> StoreAsync(bool hooked = false)
    {
        var organizations = AzureStores.Table(azurite.ConnectionString, _prefix + "Orgs");
        if (hooked) organizations = new HookedTable(azurite.ConnectionString, _prefix + "Orgs", BeforeWriteAsync);
        return Task.FromResult<IOrganizationStore>(new TableOrganizationStore(
            organizations, AzureStores.Table(azurite.ConnectionString, _prefix + "Slugs"), EnvPartitioner.Live));
    }

    private sealed class HookedTable(string connectionString, string name, Func<Task> beforeWrite)
        : TableClient(connectionString, name)
    {
        public override async Task<Response> UpsertEntityAsync<T>(
            T entity, TableUpdateMode mode = TableUpdateMode.Merge, CancellationToken cancellationToken = default)
        {
            await beforeWrite();
            return await base.UpsertEntityAsync(entity, mode, cancellationToken);
        }

        public override async Task<Response> UpdateEntityAsync<T>(
            T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
        {
            await beforeWrite();
            return await base.UpdateEntityAsync(entity, ifMatch, mode, cancellationToken);
        }
    }
}
