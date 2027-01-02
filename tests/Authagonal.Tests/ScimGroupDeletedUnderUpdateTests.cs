using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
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

/// <summary>
/// A group deleted while an update of it is under way stays deleted, and one another PATCH wrote meanwhile keeps
/// what that one added.
/// </summary>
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

    [Fact]
    public async Task TwoPatchesAddingAMemberAtOnce_KeepBoth()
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
        var ada = await ProvisionedAsync(client, "ada@example.com");
        var bob = await ProvisionedAsync(client, "bob@example.com");
        var url = $"/scim/v2/Groups/{group.Id}";
        HttpResponseMessage? theirs = null;
        _beforeNextWrite = async () => theirs = await client.PatchAsJsonAsync(url, Adding(bob));

        var mine = await client.PatchAsJsonAsync(url, Adding(ada));

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (theirs!.StatusCode, mine.StatusCode));
        Assert.Equal(new[] { ada, bob }.Order(), (await plain.GetAsync(group.Id))!.MemberUserIds.Order());
    }

    private static async Task<string> ProvisionedAsync(HttpClient client, string email)
    {
        var response = await client.PostAsJsonAsync("/scim/v2/Users",
            new { userName = email, emails = new[] { new { value = email } }, active = true });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static object Adding(string userId) => new
    {
        schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" },
        Operations = new[] { new { op = "add", path = "members", value = new[] { new { value = userId } } } },
    };
}

/// <summary>A group that is never the one just read is given up on, as an organization's group is.</summary>
public sealed class GroupKeptChangingUnderPatchTests
{
    [Fact]
    public async Task APatchThatLosesEveryTime_Is503_AndWritesNothing()
    {
        var writes = 0;
        await using var factory = new AuthagonalTestFactory();
        factory.OverrideStores = services => services.AddSingleton(Intercept<IScimGroupStore>.Around(
            factory.ScimGroupStore, (method, args, call) =>
            {
                if (method.Name != nameof(IScimGroupStore.TryUpdateAsync))
                    return call();
                writes++;
                return Task.FromResult(false);
            }));
        using var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var (_, token) = await factory.SeedScimClientAsync("scim-client");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var group = new ScimGroup
        {
            Id = Guid.NewGuid().ToString("N"), DisplayName = "staff", OrganizationId = "scim-client",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await factory.ScimGroupStore.CreateAsync(group);

        var response = await client.PatchAsJsonAsync($"/scim/v2/Groups/{group.Id}", new
        {
            schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" },
            Operations = new[] { new { op = "replace", path = "displayName", value = "renamed" } },
        });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("Send it again later", await response.Content.ReadAsStringAsync());
        Assert.Equal(20, writes);
        Assert.Equal("staff", (await factory.ScimGroupStore.GetAsync(group.Id))!.DisplayName);
    }
}

/// <summary>A host's own store with no conditional write: it has <c>UpdateAsync</c> and no
/// <c>TryUpdateAsync</c> of its own.</summary>
public sealed class HostGroupStoreUpdateTests
{
    [Fact]
    public async Task ATryUpdateOfADeletedGroup_DoesNotBringItBack()
    {
        IScimGroupStore store = new HostGroupStore(new InMemoryScimGroupStore());
        var group = Group();
        await store.CreateAsync(group);
        await store.DeleteAsync(group.Id);

        var written = await store.TryUpdateAsync(group);

        Assert.Null(await store.GetAsync(group.Id));
        Assert.False(written);
    }

    [Fact]
    public async Task APatchOverlappingTheDelete_Is404_AndTheGroupStaysDeleted()
    {
        var rows = new InMemoryScimGroupStore();
        var group = Group();
        var deleted = false;
        var host = new HostGroupStore(rows)
        {
            // The PATCH asks who has the externalId after reading the group and before writing it.
            OnFindByExternalId = async () =>
            {
                deleted = true;
                await rows.DeleteAsync(group.Id);
            },
        };
        await using var factory = new AuthagonalTestFactory
        {
            OverrideStores = services => services.AddSingleton<IScimGroupStore>(host),
        };
        using var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var (_, token) = await factory.SeedScimClientAsync("scim-client");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await rows.CreateAsync(group);

        var response = await client.PatchAsJsonAsync($"/scim/v2/Groups/{group.Id}", new
        {
            schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" },
            Operations = new[] { new { op = "replace", path = "displayName", value = "renamed" } },
        });

        Assert.True(deleted);
        Assert.Null(await rows.GetAsync(group.Id));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static ScimGroup Group() => new()
    {
        Id = Guid.NewGuid().ToString("N"), DisplayName = "staff", ExternalId = $"ext-{Guid.NewGuid():N}",
        OrganizationId = "scim-client", CreatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class HostGroupStore(InMemoryScimGroupStore inner) : IScimGroupStore
    {
        public Func<Task>? OnFindByExternalId { get; init; }

        public Task<ScimGroup?> GetAsync(string groupId, CancellationToken ct = default) => inner.GetAsync(groupId, ct);

        public async Task<ScimGroup?> FindByExternalIdAsync(
            string organizationId, string externalId, CancellationToken ct = default)
        {
            if (OnFindByExternalId is { } hook)
                await hook();
            return await inner.FindByExternalIdAsync(organizationId, externalId, ct);
        }

        public Task<(IReadOnlyList<ScimGroup> Groups, int TotalCount)> ListAsync(
            string? organizationId, int startIndex, int count, CancellationToken ct = default)
            => inner.ListAsync(organizationId, startIndex, count, ct);

        public Task<IReadOnlyList<ScimGroup>> GetGroupsByUserIdAsync(string userId, CancellationToken ct = default)
            => inner.GetGroupsByUserIdAsync(userId, ct);

        public Task CreateAsync(ScimGroup group, CancellationToken ct = default) => inner.CreateAsync(group, ct);
        public Task UpdateAsync(ScimGroup group, CancellationToken ct = default) => inner.UpdateAsync(group, ct);
        public Task DeleteAsync(string groupId, CancellationToken ct = default) => inner.DeleteAsync(groupId, ct);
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
