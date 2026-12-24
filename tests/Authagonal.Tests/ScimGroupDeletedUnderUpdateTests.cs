using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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

/// <summary>A group deleted while an update of it is under way stays deleted.</summary>
public abstract class GroupDeletedUnderUpdateScenarios : IAsyncLifetime
{
    private const string ScimClient = "scim-client";
    private Func<Task>? _beforeNextWrite;

    /// <summary>A store over the same tables each call. A hooked one runs <see cref="BeforeWriteAsync"/> before
    /// each write to them.</summary>
    protected abstract Task<IScimGroupStore> StoreAsync(bool hooked = false);

    /// <summary>Runs what the test queued, once.</summary>
    protected async Task BeforeWriteAsync()
    {
        if (Interlocked.Exchange(ref _beforeNextWrite, null) is { } queued)
            await queued();
    }

    public virtual Task InitializeAsync() => Task.CompletedTask;
    public virtual Task DisposeAsync() => Task.CompletedTask;

    private static ScimGroup Group(string member) => new()
    {
        Id = Guid.NewGuid().ToString("N"), DisplayName = "staff", ExternalId = $"ext-{Guid.NewGuid():N}",
        OrganizationId = ScimClient, MemberUserIds = [member], CreatedAt = DateTimeOffset.UtcNow,
    };

    private static async Task AssertGoneAsync(IScimGroupStore store, ScimGroup group, string member)
    {
        Assert.Null(await store.GetAsync(group.Id));
        Assert.Null(await store.FindByExternalIdAsync(ScimClient, group.ExternalId!));
        Assert.Empty(await store.GetGroupsByUserIdAsync(member));
    }

    [Fact]
    public async Task AReplaceOfADeletedGroup_DoesNotBringItBack()
    {
        var store = await StoreAsync();
        var group = Group("member-1");
        await store.CreateAsync(group);
        var read = (await store.GetAsync(group.Id))!;
        await store.DeleteAsync(group.Id);

        var written = await store.TryReplaceAsync(read);

        await AssertGoneAsync(store, group, "member-1");
        Assert.False(written);
    }

    [Fact]
    public async Task ADeleteLandingInsideAReplace_StaysDeleted()
    {
        var plain = await StoreAsync();
        var group = Group("member-1");
        await plain.CreateAsync(group);
        var store = await StoreAsync(hooked: true);
        var read = (await store.GetAsync(group.Id))!;
        _beforeNextWrite = () => plain.DeleteAsync(group.Id);

        var written = await store.TryReplaceAsync(read);

        Assert.Null(_beforeNextWrite);
        await AssertGoneAsync(plain, group, "member-1");
        Assert.False(written);
    }

    [Fact]
    public async Task AnUpdateOverAnotherWrite_IsStillWritten()
    {
        var plain = await StoreAsync();
        var group = Group("member-1");
        await plain.CreateAsync(group);
        var store = await StoreAsync(hooked: true);
        var read = (await store.GetAsync(group.Id))!;
        _beforeNextWrite = async () =>
        {
            var theirs = (await plain.GetAsync(group.Id))!;
            theirs.DisplayName = "theirs";
            await plain.UpdateAsync(theirs);
        };
        read.DisplayName = "mine";

        Assert.True(await store.TryReplaceAsync(read));

        Assert.Equal("mine", (await plain.GetAsync(group.Id))!.DisplayName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplaceOrPatchOverlappingTheDelete_Is404_AndTheGroupStaysDeleted(bool patch)
    {
        var plain = await StoreAsync();
        var hooked = await StoreAsync(hooked: true);
        await using var factory = new AuthagonalTestFactory
        {
            OverrideStores = services => services.AddSingleton<IScimGroupStore>(hooked),
        };
        using var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var (_, token) = await factory.SeedScimClientAsync(ScimClient);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var group = Group("member-1");
        group.MemberUserIds = [];
        await plain.CreateAsync(group);
        _beforeNextWrite = () => plain.DeleteAsync(group.Id);
        var url = $"/scim/v2/Groups/{group.Id}";

        var response = patch
            ? await client.PatchAsJsonAsync(url, new
            {
                schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" },
                Operations = new[] { new { op = "replace", path = "displayName", value = "renamed" } },
            })
            : await client.PutAsJsonAsync(url, new { displayName = "renamed", externalId = group.ExternalId });

        Assert.Null(_beforeNextWrite);
        Assert.Null(await plain.GetAsync(group.Id));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}

public abstract class SqlGroupDeletedUnderUpdateScenarios : GroupDeletedUnderUpdateScenarios
{
    // A file rather than a shared in-memory database, so concurrent writers wait instead of failing.
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"authagonal-gu-{Guid.NewGuid():N}.db");

    protected virtual ISqlDialect Dialect() => new SqliteDialect($"Data Source={_file};Pooling=False");

    protected override async Task<IScimGroupStore> StoreAsync(bool hooked = false)
    {
        var dialect = Dialect();
        if (hooked) dialect = new HookedDialect(dialect, BeforeWriteAsync);
        var t = await new SqlDataSource(dialect).EnsureTablesAsync(["ScimGroups", "ScimGroupExternalIds"]);
        return new SqlScimGroupStore(t["ScimGroups"], t["ScimGroupExternalIds"], EnvPartitioner.Live);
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

public sealed class SqliteGroupDeletedUnderUpdateTests : SqlGroupDeletedUnderUpdateScenarios;

[Collection("Postgres")]
public sealed class PostgresGroupDeletedUnderUpdateTests(PostgresFixture postgres) : SqlGroupDeletedUnderUpdateScenarios
{
    private readonly string _schema = $"gu{Guid.NewGuid():N}";

    protected override ISqlDialect Dialect()
        => new PostgresDialect(postgres.ConnectionString, schema: _schema, allowUnverifiedTls: true);
}

[Collection("Dynamo")]
public sealed class DynamoGroupDeletedUnderUpdateTests(DynamoFixture dynamo) : GroupDeletedUnderUpdateScenarios
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"gu{Guid.NewGuid():N}"[..16];

    protected override async Task<IScimGroupStore> StoreAsync(bool hooked = false)
    {
        async Task<DynamoTable> T(string name, IAmazonDynamoDB? db = null)
        {
            await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
            return new DynamoTable(db ?? _db, $"{_prefix}{name}");
        }

        var groups = await T("Groups", hooked ? new HookedClient(_db.Config.ServiceURL, BeforeWriteAsync) : null);
        return new DynamoScimGroupStore(groups, await T("ExtIds"), EnvPartitioner.Live);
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
public sealed class AzureGroupDeletedUnderUpdateTests(AzuriteFixture azurite) : GroupDeletedUnderUpdateScenarios
{
    private readonly string _prefix = $"gu{Guid.NewGuid():N}"[..16];

    protected override Task<IScimGroupStore> StoreAsync(bool hooked = false)
    {
        var groups = AzureStores.Table(azurite.ConnectionString, _prefix + "Groups");
        if (hooked) groups = new HookedTable(azurite.ConnectionString, _prefix + "Groups", BeforeWriteAsync);
        return Task.FromResult<IScimGroupStore>(new TableScimGroupStore(
            groups, AzureStores.Table(azurite.ConnectionString, _prefix + "ExtIds"), EnvPartitioner.Live));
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
