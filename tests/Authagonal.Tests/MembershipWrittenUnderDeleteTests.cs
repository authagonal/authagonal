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
using Authagonal.Backup;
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
/// A membership is two rows. A delete running beside a write of it leaves no row under the person for a membership
/// that is not there, which would stand as an invitation nobody can close.
/// </summary>
public abstract class MembershipWrittenUnderDeleteScenarios : IAsyncLifetime
{
    private const string Home = "org-home";
    private const string Other = "org-other";
    private const string Email = "person@acme.test";
    private const string Moved = "person@acme-two.test";

    private Func<Task>? _queued;
    private Task? _beside;

    /// <summary>A store over the same tables each call. A hooked one runs <see cref="BeforeSecondWriteAsync"/>
    /// between the two writes of a membership, or before the one write that makes both.</summary>
    protected abstract Task<IOrganizationMembershipStore> StoreAsync(bool hooked = false);

    protected bool Queued => _queued is not null;

    /// <summary>Whether a delete can come between the writes of the two rows, which the write then answers for.</summary>
    protected virtual bool DeleteComesBetween => false;

    /// <summary>Runs what the test queued, once.</summary>
    protected async Task BeforeSecondWriteAsync()
    {
        if (Interlocked.Exchange(ref _queued, null) is not { } queued)
            return;
        _beside = Task.Run(queued);
        // A database that holds writers until this one commits keeps the other waiting, so it is not waited for.
        await Task.WhenAny(_beside, Task.Delay(TimeSpan.FromSeconds(3)));
    }

    public virtual Task InitializeAsync() => Task.CompletedTask;
    public virtual Task DisposeAsync() => Task.CompletedTask;

    private static OrganizationMembership Row(string userId, params string[] roles) => new()
    {
        OrganizationId = Other, UserId = userId, Status = MembershipStatus.Invited, Roles = [.. roles],
        CreatedAt = DateTimeOffset.UtcNow,
    };

    [Theory]
    [InlineData("upsert-new")]
    [InlineData("upsert")]
    [InlineData("add")]
    [InlineData("replace")]
    public async Task ADeleteBesideAWrite_LeavesBothRowsOrNeither(string write)
    {
        var plain = await StoreAsync();
        var store = await StoreAsync(hooked: true);
        var userId = Guid.NewGuid().ToString("N");
        if (write is "upsert" or "replace")
            await plain.UpsertAsync(Row(userId));
        var read = await plain.GetAsync(Other, userId);
        _queued = () => plain.DeleteAsync(Other, userId);

        bool? written = null;
        if (write.StartsWith("upsert", StringComparison.Ordinal))
            await store.UpsertAsync(Row(userId, "Reader"));
        else
            written = await store.ReplaceIfUnchangedAsync(read, Row(userId, "Reader"));

        Assert.Null(_queued);
        await _beside!;
        var forward = await plain.GetAsync(Other, userId);
        var byUser = await plain.ListByUserAsync(userId);
        Assert.Equal(forward is null ? 0 : 1, byUser.Count);
        if (DeleteComesBetween)
        {
            Assert.Null(forward);
            if (written is { } answer)
                Assert.False(answer);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteOverlappingTheOrganizationsDeletion_LeavesNoRow_AndTheAddressCanStillBeMoved(bool add)
    {
        var plain = await StoreAsync();
        var hooked = await StoreAsync(hooked: true);
        var parked = new Gate();
        await using var factory = new AuthagonalTestFactory();
        factory.OverrideStores = services =>
        {
            services.AddSingleton(hooked);
            // Held between its first look at the members and the removal of the organisation's row.
            services.AddSingleton(Intercept<IOrganizationStore>.Around(factory.OrganizationStore, (method, _, call) =>
            {
                if (method.Name != nameof(IOrganizationStore.DeleteAsync))
                    return call();
                return ParkThenAsync();

                async Task ParkThenAsync()
                {
                    await parked.ParkAsync();
                    await (Task)call()!;
                }
            }));
        };
        using var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        await SeedOrganizationAsync(factory, Home, "acme.test", "acme-two.test");
        await SeedOrganizationAsync(factory, Other, "other.test");
        var (_, token) = await factory.SeedScimClientAsync("directory-home", Home, organizationScoped: true);
        using var directory = factory.CreateClient();
        directory.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(client));

        var created = await directory.PostAsJsonAsync("/scim/v2/Users", new { userName = Email });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var userId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var members = $"/api/v1/organizations/{Other}/members";
        var invitation = new { userId, status = MembershipStatus.Invited };
        if (!add)
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync(members, invitation)).StatusCode);
        Task<HttpResponseMessage>? deleting = null;
        parked.Arm();
        _queued = async () =>
        {
            deleting = admin.DeleteAsync($"/api/v1/organizations/{Other}");
            await parked.WaitUntilReachedAsync();
        };

        var response = add
            ? await admin.PostAsJsonAsync(members, invitation)
            : await admin.PutAsJsonAsync($"{members}/{userId}", new { roles = new[] { "Reader" } });

        Assert.Null(_queued);
        await _beside!;
        parked.Release();
        Assert.True((await deleting!).IsSuccessStatusCode);
        Assert.Null(await plain.GetAsync(Other, userId));
        Assert.DoesNotContain(await plain.ListByUserAsync(userId), m => m.OrganizationId == Other);
        if (DeleteComesBetween)
        {
            // Nothing says there is a membership where the write found it gone.
            Assert.Equal(add ? HttpStatusCode.Conflict : HttpStatusCode.NotFound, response.StatusCode);
            Assert.Contains(add ? "membership_changed" : "membership_not_found",
                await response.Content.ReadAsStringAsync());
        }

        var moved = await directory.PatchAsJsonAsync($"/scim/v2/Users/{userId}", new
        {
            Operations = new[] { new { op = "Replace", path = "emails[type eq \"work\"].value", value = Moved } },
        });

        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Equal(Moved, (await factory.UserStore.GetAsync(userId))!.Email);
    }

    private static Task SeedOrganizationAsync(AuthagonalTestFactory factory, string id, params string[] domains) =>
        factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = id, Slug = id, DisplayName = id, CreatedAt = DateTimeOffset.UtcNow,
            Domains = [.. domains.Select(d => new OrganizationDomain { Domain = d, VerifiedAt = DateTimeOffset.UtcNow })],
        });
}

public abstract class SqlMembershipWrittenUnderDeleteScenarios : MembershipWrittenUnderDeleteScenarios
{
    // A file rather than a shared in-memory database, so concurrent writers wait instead of failing.
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"authagonal-mu-{Guid.NewGuid():N}.db");
    private int _writes;

    protected virtual ISqlDialect Dialect() => new SqliteDialect($"Data Source={_file};Pooling=False");

    protected override async Task<IOrganizationMembershipStore> StoreAsync(bool hooked = false)
    {
        var dialect = Dialect();
        if (hooked) dialect = new HookedDialect(dialect, BeforeWriteAsync);
        var t = await new SqlDataSource(dialect).EnsureTablesAsync(["OrganizationMembers", "UserMemberships"]);
        return new SqlOrganizationMembershipStore(t["OrganizationMembers"], t["UserMemberships"], EnvPartitioner.Live);
    }

    private Task BeforeWriteAsync() => Queued && ++_writes == 2 ? BeforeSecondWriteAsync() : Task.CompletedTask;

    public override Task DisposeAsync()
    {
        foreach (var path in new[] { _file, _file + "-wal", _file + "-shm" })
            File.Delete(path);
        return Task.CompletedTask;
    }

    /// <summary>Every write of a row asks the dialect for the parameter of its attributes as it is built.</summary>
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

public sealed class SqliteMembershipWrittenUnderDeleteTests : SqlMembershipWrittenUnderDeleteScenarios;

[Collection("Postgres")]
public sealed class PostgresMembershipWrittenUnderDeleteTests(PostgresFixture postgres)
    : SqlMembershipWrittenUnderDeleteScenarios
{
    private readonly string _schema = $"mu{Guid.NewGuid():N}";

    protected override ISqlDialect Dialect()
        => new PostgresDialect(postgres.ConnectionString, schema: _schema, allowUnverifiedTls: true);
}

[Collection("Dynamo")]
public sealed class DynamoMembershipWrittenUnderDeleteTests(DynamoFixture dynamo) : MembershipWrittenUnderDeleteScenarios
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"mu{Guid.NewGuid():N}"[..16];

    protected override async Task<IOrganizationMembershipStore> StoreAsync(bool hooked = false) => await StoreAsync(
        hooked ? new HookedClient(_db.Config.ServiceURL, _prefix + "ByUser", BeforeSecondWriteAsync) : _db);

    private async Task<DynamoOrganizationMembershipStore> StoreAsync(IAmazonDynamoDB client)
    {
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(_db, _prefix + name);
            return new DynamoTable(client, _prefix + name);
        }

        return new DynamoOrganizationMembershipStore(await T("Forward"), await T("ByUser"), EnvPartitioner.Live);
    }

    // The local server does not refuse a write that meets a transaction in flight, so the client does here.
    [Theory]
    [InlineData("delete")]
    [InlineData("group-roles")]
    public async Task AWriteThatMeetsATransaction_IsTriedAgain(string write)
    {
        var client = new ConflictingClient(_db.Config.ServiceURL);
        var store = await StoreAsync(client);
        await store.UpsertAsync(new OrganizationMembership
        {
            OrganizationId = "org", UserId = "user", Status = MembershipStatus.Active, CreatedAt = DateTimeOffset.UtcNow,
        });
        client.Conflicts = 1;

        if (write == "delete")
            await store.DeleteAsync("org", "user");
        else
            Assert.True(await store.SetGroupRolesAsync("org", "user", ["Admin"], DateTimeOffset.UtcNow));

        Assert.Equal(0, client.Conflicts);
        if (write == "delete")
        {
            Assert.Null(await store.GetAsync("org", "user"));
            Assert.Empty(await store.ListByUserAsync("user"));
        }
        else
        {
            Assert.Equal(["Admin"], (await store.GetAsync("org", "user"))!.GroupRoles);
        }
    }

    private class LocalClient(string serviceUrl) : AmazonDynamoDBClient(
        new BasicAWSCredentials("local", "local"), new AmazonDynamoDBConfig { ServiceURL = serviceUrl });

    private sealed class ConflictingClient(string serviceUrl) : LocalClient(serviceUrl)
    {
        public int Conflicts { get; set; }

        private void Refuse()
        {
            if (Conflicts == 0) return;
            Conflicts--;
            throw new TransactionConflictException("Transaction is ongoing for the item");
        }

        public override Task<PutItemResponse> PutItemAsync(PutItemRequest request, CancellationToken ct = default)
        {
            Refuse();
            return base.PutItemAsync(request, ct);
        }

        public override Task<DeleteItemResponse> DeleteItemAsync(DeleteItemRequest request, CancellationToken ct = default)
        {
            Refuse();
            return base.DeleteItemAsync(request, ct);
        }
    }

    private sealed class HookedClient(string serviceUrl, string byUserTable, Func<Task> beforeWrite)
        : LocalClient(serviceUrl)
    {
        public override async Task<PutItemResponse> PutItemAsync(PutItemRequest request, CancellationToken ct = default)
        {
            if (request.TableName == byUserTable)
                await beforeWrite();
            return await base.PutItemAsync(request, ct);
        }

        public override async Task<TransactWriteItemsResponse> TransactWriteItemsAsync(
            TransactWriteItemsRequest request, CancellationToken ct = default)
        {
            await beforeWrite();
            return await base.TransactWriteItemsAsync(request, ct);
        }
    }
}

[Collection("Azurite")]
public sealed class AzureMembershipWrittenUnderDeleteTests(AzuriteFixture azurite) : MembershipWrittenUnderDeleteScenarios
{
    private readonly string _prefix = $"mu{Guid.NewGuid():N}"[..16];

    protected override bool DeleteComesBetween => true;

    protected override Task<IOrganizationMembershipStore> StoreAsync(bool hooked = false)
    {
        var byUser = AzureStores.Table(azurite.ConnectionString, _prefix + "ByUser");
        if (hooked) byUser = new HookedTable(azurite.ConnectionString, _prefix + "ByUser", BeforeSecondWriteAsync);
        return Task.FromResult<IOrganizationMembershipStore>(new TableOrganizationMembershipStore(
            AzureStores.Table(azurite.ConnectionString, _prefix + "Forward"), byUser, EnvPartitioner.Live));
    }

    // The row under the person is taken back once the forward row is gone, and only while it is the one written.
    [Fact]
    public async Task ARowAddedAgainWhileAStaleOneIsTakenBack_IsKept()
    {
        var plain = await StoreAsync();
        var byUser = new AddedAgainTable(azurite.ConnectionString, _prefix + "ByUser");
        var store = new TableOrganizationMembershipStore(
            AzureStores.Table(azurite.ConnectionString, _prefix + "Forward"), byUser, EnvPartitioner.Live);
        var first = new OrganizationMembership
        {
            OrganizationId = "org", UserId = "user", Status = MembershipStatus.Invited, CreatedAt = DateTimeOffset.UtcNow,
        };
        var again = new OrganizationMembership
        {
            OrganizationId = "org", UserId = "user", Status = MembershipStatus.Active, CreatedAt = DateTimeOffset.UtcNow,
        };
        // A delete that has taken the forward row and not yet looked under the person.
        var halfway = new TableOrganizationMembershipStore(
            AzureStores.Table(azurite.ConnectionString, _prefix + "Forward"),
            AzureStores.Table(azurite.ConnectionString, _prefix + "Unwritten"), EnvPartitioner.Live);
        byUser.AfterWrite = () => halfway.DeleteAsync("org", "user");
        byUser.BeforeDelete = () => plain.UpsertAsync(again);

        Assert.False(await store.ReplaceIfUnchangedAsync(null, first));

        Assert.Null(byUser.BeforeDelete);
        Assert.Equal(MembershipStatus.Active, (await plain.GetAsync("org", "user"))!.Status);
        Assert.Equal(MembershipStatus.Active, Assert.Single(await plain.ListByUserAsync("user")).Status);
    }

    // The stale row is taken back just as somebody adds the person again, before the delete is recorded: the delete
    // is refused, and what is recorded for the row has to be the one that is live.
    [Fact]
    public async Task ADeleteRefusedByARowAddedAgain_IsRestoredFromTheLogWithBothRows()
    {
        var log = new HookedLog(Log());
        var plain = Logged(log);
        var byUser = new AddedAgainTable(azurite.ConnectionString, _prefix + "UserMemberships");
        var store = Logged(log, byUser);
        var halfway = Logged(log, AzureStores.Table(azurite.ConnectionString, _prefix + "Unwritten"));
        byUser.AfterWrite = () => halfway.DeleteAsync("org", "user");
        log.BeforeDeleteRecord = table => table == "UserMemberships"
            ? plain.UpsertAsync(Member(MembershipStatus.Active))
            : null;

        var restored = await RestoreAsync(async () =>
            Assert.False(await store.ReplaceIfUnchangedAsync(null, Member(MembershipStatus.Invited))));

        Assert.Equal(MembershipStatus.Active, (await restored.GetAsync("org", "user"))!.Status);
        Assert.Equal(MembershipStatus.Active, Assert.Single(await restored.ListByUserAsync("user")).Status);
    }

    // The delete lands after the row under the person is written and before that write is recorded.
    [Fact]
    public async Task ADeleteBeforeTheRowUnderThePersonIsRecorded_IsRestoredFromTheLogWithNeitherRow()
    {
        var log = new HookedLog(Log());
        var plain = Logged(log);
        await plain.UpsertAsync(Member(MembershipStatus.Invited));

        var restored = await RestoreAsync(async () =>
        {
            log.BeforeUpsertRecord = table => table == "UserMemberships" ? plain.DeleteAsync("org", "user") : null;
            await plain.UpsertAsync(Member(MembershipStatus.Active));
        });

        Assert.Null(await restored.GetAsync("org", "user"));
        Assert.Empty(await restored.ListByUserAsync("user"));
    }

    // The row under the person is gone when it comes to be taken back, and somebody adds the person again before that
    // is recorded: the delete recorded then is not to be the last word on the new row.
    [Fact]
    public async Task ARowAddedAgainAsAGoneOneIsRecordedDeleted_IsRestoredFromTheLogWithBothRows()
    {
        var log = new HookedLog(Log());
        var plain = Logged(log);
        var byUser = new AddedAgainTable(azurite.ConnectionString, _prefix + "UserMemberships");
        var store = Logged(log, byUser);
        byUser.AfterWrite = async () =>
        {
            await plain.DeleteAsync("org", "user");
            log.BeforeDeleteRecord = table => table == "UserMemberships"
                ? plain.UpsertAsync(Member(MembershipStatus.Active))
                : null;
        };

        var restored = await RestoreAsync(async () =>
            Assert.False(await store.ReplaceIfUnchangedAsync(null, Member(MembershipStatus.Invited))));

        Assert.Null(log.BeforeDeleteRecord);
        Assert.Equal(MembershipStatus.Active, (await restored.GetAsync("org", "user"))!.Status);
        Assert.Equal(MembershipStatus.Active, Assert.Single(await restored.ListByUserAsync("user")).Status);
    }

    // The delete of the stale row is refused because somebody added the person again, and a delete of that one lands
    // before what the refusal left is recorded.
    [Fact]
    public async Task ADeleteRefusedByARowThatThenGoes_IsRestoredFromTheLogWithNeitherRow()
    {
        var log = new HookedLog(Log());
        var plain = Logged(log);
        await plain.UpsertAsync(Member(MembershipStatus.Invited));
        var byUser = new AddedAgainTable(azurite.ConnectionString, _prefix + "UserMemberships");
        var store = Logged(log, byUser);
        var halfway = Logged(log, AzureStores.Table(azurite.ConnectionString, _prefix + "Unwritten"));
        byUser.AfterWrite = () => halfway.DeleteAsync("org", "user");
        log.BeforeDeleteRecord = table => table == "UserMemberships"
            ? plain.UpsertAsync(Member(MembershipStatus.Active))
            : null;
        byUser.AfterRefusedDelete = () => plain.DeleteAsync("org", "user");

        var restored = await RestoreAsync(() => store.UpsertAsync(Member(MembershipStatus.Active)));

        Assert.Null(byUser.AfterRefusedDelete);
        Assert.Null(await restored.GetAsync("org", "user"));
        Assert.Empty(await restored.ListByUserAsync("user"));
    }

    // A change of group roles writes the row under the person first, so it moves the ETag of one being taken back
    // although the membership is still gone.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARowWrittenByAGroupRoleChangeAsItIsTakenBack_IsStillTakenBack(bool beforeItIsRead)
    {
        var log = new HookedLog(Log());
        var plain = Logged(log);
        await plain.UpsertAsync(Member(MembershipStatus.Active));
        var byUser = new AddedAgainTable(azurite.ConnectionString, _prefix + "UserMemberships");
        var store = Logged(log, byUser);
        var halfway = Logged(log, AzureStores.Table(azurite.ConnectionString, _prefix + "Unwritten"));
        async Task ChangeRolesAsync() =>
            Assert.False(await plain.SetGroupRolesAsync("org", "user", ["role"], DateTimeOffset.UtcNow));
        byUser.AfterWrite = async () =>
        {
            await halfway.DeleteAsync("org", "user");
            if (beforeItIsRead) await ChangeRolesAsync();
        };
        if (!beforeItIsRead) byUser.BeforeDelete = ChangeRolesAsync;

        var restored = await RestoreAsync(() => store.UpsertAsync(Member(MembershipStatus.Active)));

        Assert.Empty(await plain.ListByUserAsync("user"));
        Assert.Empty(await restored.ListByUserAsync("user"));
    }

    private static OrganizationMembership Member(string status) => new()
    {
        OrganizationId = "org", UserId = "user", Status = status, CreatedAt = DateTimeOffset.UtcNow,
    };

    private TableChangeWriter Log() => new(AzureStores.Table(azurite.ConnectionString, _prefix + "Tombstones"));

    private TableOrganizationMembershipStore Logged(IChangeWriter log, TableClient? byUser = null, string? prefix = null) =>
        new(AzureStores.Table(azurite.ConnectionString, (prefix ?? _prefix) + "OrganizationMembers"),
            byUser ?? AzureStores.Table(azurite.ConnectionString, (prefix ?? _prefix) + "UserMemberships"),
            EnvPartitioner.Live, log);

    // A full backup, what happens after it, an incremental read from the change log, and both restored elsewhere.
    private async Task<TableOrganizationMembershipStore> RestoreAsync(Func<Task> after)
    {
        var service = new TableServiceClient(azurite.ConnectionString);
        var dir = Path.Combine(Path.GetTempPath(), $"mu{Guid.NewGuid():N}");
        var target = new FileSystemBackupTarget(dir);
        Task<BackupManifest> BackupAsync(bool incremental) => new BackupService(service, target, new BackupOptions
        {
            TablePrefix = _prefix, Gzip = false, Incremental = incremental, WatermarkSkewMargin = TimeSpan.Zero,
            ChangeLoggedTables = BackupDefaults.ChangeLoggedTables,
        }).RunAsync();
        try
        {
            var full = await BackupAsync(incremental: false);
            await after();
            var incremental = await BackupAsync(incremental: true);

            var prefix = _prefix + "r";
            var restore = new RestoreService(service, new FileSystemBackupSource(dir), new RestoreOptions
            {
                TablePrefix = prefix, AllowUnauthenticatedManifest = true,
            });
            var log = Log();
            var restored = Logged(log, prefix: prefix);
            await restore.RunAsync(full.BackupId);
            await restore.RunAsync(incremental.BackupId);
            return restored;
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private sealed class HookedLog(IChangeWriter inner) : IChangeWriter
    {
        public Func<string, Task?>? BeforeDeleteRecord { get; set; }
        public Func<string, Task?>? BeforeUpsertRecord { get; set; }

        public async Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        {
            if (BeforeDeleteRecord?.Invoke(tableName) is { } first)
            {
                BeforeDeleteRecord = null;
                await first;
            }
            await inner.WriteAsync(tableName, partitionKey, rowKey, ct);
        }

        public async Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        {
            if (BeforeUpsertRecord is { } hook && hook(tableName) is { } first)
            {
                BeforeUpsertRecord = null;
                await first;
            }
            await inner.WriteUpsertAsync(tableName, partitionKey, rowKey, ct);
        }

        public Task WriteBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default) =>
            inner.WriteBatchAsync(tableName, keys, ct);

        public Task WriteUpsertBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default) =>
            inner.WriteUpsertBatchAsync(tableName, keys, ct);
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
    }

    private sealed class AddedAgainTable(string connectionString, string name) : TableClient(connectionString, name)
    {
        public Func<Task>? AfterWrite { get; set; }
        public Func<Task>? BeforeDelete { get; set; }
        public Func<Task>? AfterRefusedDelete { get; set; }

        public override async Task<Response> UpsertEntityAsync<T>(
            T entity, TableUpdateMode mode = TableUpdateMode.Merge, CancellationToken cancellationToken = default)
        {
            var response = await base.UpsertEntityAsync(entity, mode, cancellationToken);
            if (AfterWrite is { } hook)
            {
                AfterWrite = null;
                await hook();
            }
            return response;
        }

        public override async Task<Response> DeleteEntityAsync(
            string partitionKey, string rowKey, ETag ifMatch = default, CancellationToken cancellationToken = default)
        {
            if (BeforeDelete is { } hook)
            {
                BeforeDelete = null;
                await hook();
            }
            try
            {
                return await base.DeleteEntityAsync(partitionKey, rowKey, ifMatch, cancellationToken);
            }
            catch (RequestFailedException ex) when (ex.Status == 412 && AfterRefusedDelete is not null)
            {
                var refused = AfterRefusedDelete;
                AfterRefusedDelete = null;
                await refused();
                throw;
            }
        }
    }
}
