using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// Who owns a slug, on every durable organisation store: a create that fails leaves it free, and concurrent
/// creates end with one owner whose slug resolves. The hooks land a second writer between two steps.
/// </summary>
public abstract class OrganizationSlugOwnershipTestsBase
{
    protected static readonly EnvPartitioner Live = EnvPartitioner.Live;

    /// <summary>One set of empty tables. <paramref name="Store"/> builds a store over them, and
    /// <paramref name="ParkedReplace"/> one whose first conditional rewrite of a slug row waits at the gate
    /// before it is sent.</summary>
    private protected sealed record Backend(
        Func<IChangeWriter?, IOrganizationStore> Store,
        Func<Gate, IOrganizationStore> ParkedReplace,
        Func<string, Task<string?>> SlugOwnerAsync,
        Func<string, string, Task> SeedSlugAsync);

    private protected abstract Task<Backend> NewBackendAsync();

    /// <summary>A branding value the storage service rejects for its size, or null when it has no such limit.</summary>
    protected abstract string? OversizedBranding { get; }

    /// <summary>The service's own exception for that rejection.</summary>
    protected virtual Type ServiceException => typeof(Exception);

    /// <summary>The delete tombstone written while another create could be taking the slug over.</summary>
    protected virtual string DeleteHook => "delete:Organizations";

    protected static Organization Org(string id, string slug = "acme", string? branding = null) => new()
    {
        Id = id, Slug = slug, DisplayName = "Acme", BrandingJson = branding, CreatedAt = DateTimeOffset.UtcNow,
    };

    protected static string Branding(int length) => "{\"x\":\"" + new string('y', length) + "\"}";

    private static async Task AssertSoleOwnerAsync(Backend backend, string id)
    {
        var store = backend.Store(null);
        Assert.Equal(id, await backend.SlugOwnerAsync("acme"));
        Assert.Equal(id, (await store.GetBySlugAsync("acme"))?.Id);
        Assert.Equal([id], (await store.ListAsync()).Select(o => o.Id));
    }

    private static async Task AssertNothingLeftAsync(Backend backend)
    {
        Assert.Null(await backend.SlugOwnerAsync("acme"));
        Assert.Empty(await backend.Store(null).ListAsync());
    }

    [Fact]
    public async Task A_slug_row_naming_no_organization_does_not_block_a_create_under_another_id()
    {
        var backend = await NewBackendAsync();
        await backend.SeedSlugAsync("acme", "org_dead");

        await backend.Store(null).UpsertAsync(Org("org_fresh"));

        await AssertSoleOwnerAsync(backend, "org_fresh");
    }

    [Fact]
    public async Task A_repeat_create_under_the_id_the_slug_row_names_finishes_it()
    {
        var backend = await NewBackendAsync();
        await backend.SeedSlugAsync("acme", "org_a");

        await backend.Store(null).UpsertAsync(Org("org_a"));

        await AssertSoleOwnerAsync(backend, "org_a");
    }

    [Theory]
    [InlineData("upsert:OrganizationSlugs", 0)] // after the claim, before the organisation row
    [InlineData("upsert:Organizations", 0)]     // the row is stored but the write is reported as failed
    [InlineData("upsert:OrganizationSlugs", 1)] // after the confirm
    public async Task A_failed_create_leaves_neither_row_and_the_slug_can_be_used_again(string failAt, int skip)
    {
        var backend = await NewBackendAsync();

        await Assert.ThrowsAsync<IOException>(
            () => backend.Store(new HookChangeWriter().FailAt(failAt, skip)).UpsertAsync(Org("org_a")));
        await AssertNothingLeftAsync(backend);

        await backend.Store(null).UpsertAsync(Org("org_b"));
        await AssertSoleOwnerAsync(backend, "org_b");
    }

    [Fact]
    public async Task A_create_overtaken_before_it_writes_its_row_gets_the_conflict()
    {
        var backend = await NewBackendAsync();
        var writer = new HookChangeWriter();
        var claimed = writer.ParkAt("upsert:OrganizationSlugs");

        var first = backend.Store(writer).UpsertAsync(Org("org_a"));
        await claimed.WaitUntilReachedAsync();
        await backend.Store(null).UpsertAsync(Org("org_b"));
        claimed.Release();

        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await AssertSoleOwnerAsync(backend, "org_b");
    }

    [Fact]
    public async Task A_create_that_has_written_its_row_cannot_be_overtaken()
    {
        var backend = await NewBackendAsync();
        var writer = new HookChangeWriter();
        var written = writer.ParkAt("upsert:Organizations");

        var first = backend.Store(writer).UpsertAsync(Org("org_a"));
        await written.WaitUntilReachedAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => backend.Store(null).UpsertAsync(Org("org_b")));
        written.Release();

        await first;
        await AssertSoleOwnerAsync(backend, "org_a");
    }

    [Fact]
    public async Task A_takeover_that_reads_before_the_creator_confirms_is_refused()
    {
        var backend = await NewBackendAsync();
        var writer = new HookChangeWriter();
        var claimed = writer.ParkAt("upsert:OrganizationSlugs");
        var creator = backend.Store(writer).UpsertAsync(Org("org_a"));
        await claimed.WaitUntilReachedAsync();

        // The taker has found no organisation row, and holds the version of the slug row it read.
        var replacing = Armed();
        var taker = Task.Run(() => backend.ParkedReplace(replacing).UpsertAsync(Org("org_b")));
        await replacing.WaitUntilReachedAsync();

        claimed.Release();
        await creator;
        replacing.Release();

        await Assert.ThrowsAsync<InvalidOperationException>(() => taker);
        await AssertSoleOwnerAsync(backend, "org_a");
    }

    [Fact]
    public async Task A_takeover_that_lands_after_the_row_is_written_and_before_the_confirm_wins()
    {
        var backend = await NewBackendAsync();
        var writer = new HookChangeWriter();
        var claimed = writer.ParkAt("upsert:OrganizationSlugs");
        var written = writer.ParkAt("upsert:Organizations");
        var creator = backend.Store(writer).UpsertAsync(Org("org_a"));
        await claimed.WaitUntilReachedAsync();

        var replacing = Armed();
        var taker = Task.Run(() => backend.ParkedReplace(replacing).UpsertAsync(Org("org_b")));
        await replacing.WaitUntilReachedAsync();

        claimed.Release();
        await written.WaitUntilReachedAsync();
        replacing.Release();
        await taker;
        written.Release();

        await Assert.ThrowsAsync<InvalidOperationException>(() => creator);
        await AssertSoleOwnerAsync(backend, "org_b");
    }

    [Fact]
    public async Task A_failed_create_keeps_the_rows_a_repeat_under_the_same_id_has_confirmed()
    {
        var backend = await NewBackendAsync();
        var writer = new HookChangeWriter().FailAt("upsert:Organizations");
        var claimed = writer.ParkAt("upsert:OrganizationSlugs");
        var first = backend.Store(writer).UpsertAsync(Org("org_a"));
        await claimed.WaitUntilReachedAsync();

        await backend.Store(null).UpsertAsync(Org("org_a"));
        claimed.Release();

        await Assert.ThrowsAsync<IOException>(() => first);
        await AssertSoleOwnerAsync(backend, "org_a");
    }

    [Fact]
    public async Task A_delete_between_the_row_and_the_confirm_leaves_nothing()
    {
        var backend = await NewBackendAsync();
        var writer = new HookChangeWriter();
        var written = writer.ParkAt("upsert:Organizations");
        var create = backend.Store(writer).UpsertAsync(Org("org_a"));
        await written.WaitUntilReachedAsync();

        await backend.Store(null).DeleteAsync("org_a");
        written.Release();

        await create;
        await AssertNothingLeftAsync(backend);
    }

    // SeedSlugAsync writes a slug row as stores that keep no claim token wrote it.

    [Fact]
    public async Task A_slug_row_without_a_claim_token_still_refuses_another_organization()
    {
        var backend = await NewBackendAsync();
        await backend.Store(null).UpsertAsync(Org("org_a"));
        await backend.SeedSlugAsync("acme", "org_a");

        await Assert.ThrowsAsync<InvalidOperationException>(() => backend.Store(null).UpsertAsync(Org("org_b")));
        await AssertSoleOwnerAsync(backend, "org_a");
    }

    [Fact]
    public async Task An_organization_whose_slug_row_has_no_claim_token_can_be_updated_and_deleted()
    {
        var backend = await NewBackendAsync();
        await backend.Store(null).UpsertAsync(Org("org_a"));
        await backend.SeedSlugAsync("acme", "org_a");
        var changed = Org("org_a");
        changed.DisplayName = "Changed";

        await backend.Store(null).UpsertAsync(changed);
        await AssertSoleOwnerAsync(backend, "org_a");
        Assert.Equal("Changed", (await backend.Store(null).GetBySlugAsync("acme"))?.DisplayName);

        await backend.Store(null).DeleteAsync("org_a");
        await AssertNothingLeftAsync(backend);
    }

    [Fact]
    public async Task Of_two_takeovers_of_a_row_without_a_claim_token_one_wins()
    {
        var backend = await NewBackendAsync();
        await backend.SeedSlugAsync("acme", "org_dead");
        var replacing = Armed();
        var late = Task.Run(() => backend.ParkedReplace(replacing).UpsertAsync(Org("org_a")));
        await replacing.WaitUntilReachedAsync();

        await backend.Store(null).UpsertAsync(Org("org_b"));
        replacing.Release();

        await Assert.ThrowsAsync<InvalidOperationException>(() => late);
        await AssertSoleOwnerAsync(backend, "org_b");
    }

    private static Gate Armed()
    {
        var gate = new Gate();
        gate.Arm();
        return gate;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Three_creates_that_overtake_each_other_end_with_the_last_claimant(bool releaseFirstFirst)
    {
        var backend = await NewBackendAsync();
        var writerA = new HookChangeWriter();
        var writerB = new HookChangeWriter();
        var a = writerA.ParkAt("upsert:OrganizationSlugs");
        var b = writerB.ParkAt("upsert:OrganizationSlugs");

        var first = backend.Store(writerA).UpsertAsync(Org("org_a"));
        await a.WaitUntilReachedAsync();
        var second = backend.Store(writerB).UpsertAsync(Org("org_b"));
        await b.WaitUntilReachedAsync();
        await backend.Store(null).UpsertAsync(Org("org_c"));

        foreach (var (gate, task) in releaseFirstFirst ? new[] { (a, first), (b, second) } : [(b, second), (a, first)])
        {
            gate.Release();
            await Assert.ThrowsAsync<InvalidOperationException>(() => task);
        }
        await AssertSoleOwnerAsync(backend, "org_c");
    }

    [Fact]
    public async Task Of_three_creates_the_one_that_took_the_slug_and_wrote_its_row_keeps_it()
    {
        var backend = await NewBackendAsync();
        var writerA = new HookChangeWriter();
        var writerB = new HookChangeWriter();
        var a = writerA.ParkAt("upsert:OrganizationSlugs");
        var b = writerB.ParkAt("upsert:Organizations");

        var first = backend.Store(writerA).UpsertAsync(Org("org_a"));
        await a.WaitUntilReachedAsync();
        var second = backend.Store(writerB).UpsertAsync(Org("org_b"));
        await b.WaitUntilReachedAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => backend.Store(null).UpsertAsync(Org("org_c")));

        a.Release();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        b.Release();
        await second;
        await AssertSoleOwnerAsync(backend, "org_b");
    }

    [Fact]
    public async Task An_overtaken_create_that_then_fails_leaves_the_new_owner_alone()
    {
        var backend = await NewBackendAsync();
        var gate = new Gate();
        gate.Arm();
        var writer = new HookChangeWriter().FailAt("upsert:Organizations").On("upsert:OrganizationSlugs", gate.ParkAsync);

        var first = backend.Store(writer).UpsertAsync(Org("org_a"));
        await gate.WaitUntilReachedAsync();
        await backend.Store(null).UpsertAsync(Org("org_b"));
        gate.Release();

        await Assert.ThrowsAsync<IOException>(() => first);
        await AssertSoleOwnerAsync(backend, "org_b");
    }

    [Fact]
    public async Task A_failed_or_refused_update_leaves_both_rows()
    {
        var backend = await NewBackendAsync();
        await backend.Store(null).UpsertAsync(Org("org_a"));
        var changed = Org("org_a");
        changed.DisplayName = "Changed";

        await Assert.ThrowsAsync<IOException>(
            () => backend.Store(new HookChangeWriter().FailAt("upsert:Organizations")).UpsertAsync(changed));
        await AssertSoleOwnerAsync(backend, "org_a");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => backend.Store(null).UpsertAsync(Org("org_a", "renamed")));
        await AssertSoleOwnerAsync(backend, "org_a");
        Assert.Null(await backend.SlugOwnerAsync("renamed"));
    }

    [Fact]
    public async Task A_delete_does_not_remove_a_slug_row_a_later_create_holds()
    {
        var backend = await NewBackendAsync();
        await backend.Store(null).UpsertAsync(Org("org_a"));
        var writer = new HookChangeWriter();
        var deleting = writer.ParkAt(DeleteHook);

        var delete = backend.Store(writer).DeleteAsync("org_a");
        await deleting.WaitUntilReachedAsync();
        Exception? conflict = await Record.ExceptionAsync(() => backend.Store(null).UpsertAsync(Org("org_b")));
        deleting.Release();
        await delete;

        if (conflict is not null)
        {
            Assert.IsType<InvalidOperationException>(conflict);
            await backend.Store(null).UpsertAsync(Org("org_b"));
        }
        await AssertSoleOwnerAsync(backend, "org_b");
    }

    [Fact]
    public async Task An_oversized_write_changes_nothing()
    {
        var backend = await NewBackendAsync();
        var store = backend.Store(null);
        if (OversizedBranding is not { } oversized)
        {
            // No column here rejects on size, so a document far past the other providers' limits stores.
            await store.UpsertAsync(Org("org_a", branding: Branding(2_000_000)));
            Assert.Equal(Branding(2_000_000), (await store.GetBySlugAsync("acme"))?.BrandingJson);
            return;
        }

        var refused = await Assert.ThrowsAsync<StoreItemTooLargeException>(
            () => store.UpsertAsync(Org("org_a", branding: oversized)));
        Assert.IsAssignableFrom(ServiceException, refused.InnerException);
        Assert.DoesNotContain("yyyy", refused.Message);
        await AssertNothingLeftAsync(backend);

        await store.UpsertAsync(Org("org_b", branding: Branding(10)));
        var oversizedUpdate = Org("org_b", branding: oversized);
        oversizedUpdate.DisplayName = "Changed";
        await Assert.ThrowsAsync<StoreItemTooLargeException>(() => store.UpsertAsync(oversizedUpdate));
        await AssertSoleOwnerAsync(backend, "org_b");
        var kept = await store.GetBySlugAsync("acme");
        Assert.Equal(("Acme", Branding(10)), (kept?.DisplayName, kept?.BrandingJson));
    }
}

[Collection("Azurite")]
public sealed class TableOrganizationSlugOwnershipTests(AzuriteFixture azurite) : OrganizationSlugOwnershipTestsBase
{
    protected override string? OversizedBranding => Branding(70_000);

    protected override Type ServiceException => typeof(RequestFailedException);

    // The Azure store removes the slug row before the organisation row.
    protected override string DeleteHook => "delete:OrganizationSlugs";

    private readonly string _prefix = $"own{Guid.NewGuid():N}"[..20];

    private TableClient Table(string name) => AzureStores.Table(azurite.ConnectionString, _prefix + name);

    private protected override Task<Backend> NewBackendAsync()
    {
        var organizations = Table("Organizations");
        var slugs = Table("OrganizationSlugs");
        var slugPk = Live.PK(OrganizationSlugEntity.SlugsPartition);
        return Task.FromResult(new Backend(
            writer => new TableOrganizationStore(organizations, slugs, Live, writer),
            gate => new TableOrganizationStore(organizations, ParkingPuts(gate, "OrganizationSlugs"), Live),
            async slug => (await slugs.GetEntityIfExistsAsync<OrganizationSlugEntity>(slugPk, slug)) is { HasValue: true } row
                ? row.Value!.OrganizationId
                : null,
            async (slug, organizationId) => await slugs.UpsertEntityAsync(
                new OrganizationSlugEntity { PartitionKey = slugPk, RowKey = slug, OrganizationId = organizationId })));
    }

    [Fact]
    public async Task A_delete_leaves_a_slug_row_that_changed_owner_under_it()
    {
        var backend = await NewBackendAsync();
        await backend.Store(null).UpsertAsync(Org("org_a"));
        var writer = new HookChangeWriter();
        var deleting = writer.ParkAt("delete:OrganizationSlugs");

        var delete = backend.Store(writer).DeleteAsync("org_a");
        await deleting.WaitUntilReachedAsync();
        await backend.SeedSlugAsync("acme", "org_other");
        deleting.Release();
        await delete;

        Assert.Equal("org_other", await backend.SlugOwnerAsync("acme"));
    }

    /// <summary>A replace is the only PUT the store sends to the slug table: an insert is a POST.</summary>
    private TableClient ParkingPuts(Gate gate, string name)
    {
        var options = new TableClientOptions();
        options.AddPolicy(new BeforePut(gate), HttpPipelinePosition.PerCall);
        return new TableServiceClient(azurite.ConnectionString, options).GetTableClient(_prefix + name);
    }

    private sealed class BeforePut(Gate gate) : HttpPipelinePolicy
    {
        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
            => throw new NotSupportedException();

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            if (message.Request.Method == RequestMethod.Put) await gate.ParkAsync();
            await ProcessNextAsync(message, pipeline);
        }
    }

    /// <summary>The codes the store treats as a size refusal, as the service sends them.</summary>
    [Theory]
    [InlineData(1, 40_000, "PropertyValueTooLarge")] // one string property over 64 KiB of UTF-16
    [InlineData(40, 30_000, "EntityTooLarge")]       // 40 properties within it, over 1 MiB together
    public async Task The_service_names_a_size_refusal(int properties, int characters, string code)
    {
        var table = Table("Sizes");
        var entity = new TableEntity("p", "r");
        for (var i = 0; i < properties; i++) entity[$"P{i}"] = new string('y', characters);

        var single = await Assert.ThrowsAnyAsync<RequestFailedException>(() => table.UpsertEntityAsync(entity));
        var batched = await Assert.ThrowsAnyAsync<RequestFailedException>(() => table.SubmitTransactionAsync(
            [new TableTransactionAction(TableTransactionActionType.UpsertReplace, entity)]));

        Assert.Equal((400, code), (single.Status, single.ErrorCode));
        Assert.Equal((400, code), (batched.Status, batched.ErrorCode));
        Assert.IsType<TableTransactionFailedException>(batched);
    }
}

[Collection("Dynamo")]
public sealed class DynamoOrganizationSlugOwnershipTests(DynamoFixture dynamo) : OrganizationSlugOwnershipTestsBase
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();

    protected override string? OversizedBranding => Branding(450_000);

    protected override Type ServiceException => typeof(AmazonDynamoDBException);

    private async Task<DynamoTable> TableAsync(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, name);
        return new DynamoTable(_db, name);
    }

    private protected override async Task<Backend> NewBackendAsync()
    {
        var prefix = $"own{Guid.NewGuid():N}"[..20];
        var organizations = await TableAsync(prefix + "Orgs");
        var slugs = await TableAsync(prefix + "OrgSlugs");
        var slugPk = Live.PK("orgslug");
        return new Backend(
            writer => new DynamoOrganizationStore(organizations, slugs, Live, writer),
            gate => new DynamoOrganizationStore(
                organizations, new DynamoTable(ParkingDynamo.Over(_db, gate), prefix + "OrgSlugs"), Live),
            async slug => (await slugs.GetAsync(slugPk, slug))?["data"].S,
            (slug, organizationId) => slugs.PutAsync(new Dictionary<string, AttributeValue>
            {
                ["pk"] = new() { S = slugPk },
                ["sk"] = new() { S = slug },
                ["data"] = new() { S = organizationId },
            }));
    }

    /// <summary>Waits at the gate before sending a put whose condition names the slug item's claim.</summary>
    public class ParkingDynamo : System.Reflection.DispatchProxy
    {
        private IAmazonDynamoDB _inner = null!;
        private Gate _gate = null!;

        internal static IAmazonDynamoDB Over(IAmazonDynamoDB inner, Gate gate)
        {
            var proxy = Create<IAmazonDynamoDB, ParkingDynamo>();
            var parking = (ParkingDynamo)(object)proxy;
            (parking._inner, parking._gate) = (inner, gate);
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
            => args is [PutItemRequest { ExpressionAttributeNames: { } names } put, CancellationToken ct]
                && names.ContainsValue("claim")
                    ? PutAfterGateAsync(put, ct)
                    : method!.Invoke(_inner, args);

        private async Task<PutItemResponse> PutAfterGateAsync(PutItemRequest request, CancellationToken ct)
        {
            await _gate.ParkAsync();
            return await _inner.PutItemAsync(request, ct);
        }
    }

    /// <summary>DynamoDB has no code for an oversized item, so the message is what tells it apart.</summary>
    [Fact]
    public async Task Only_a_size_refusal_is_read_as_one()
    {
        var name = $"sizes{Guid.NewGuid():N}"[..20];
        await DynamoTableProvisioner.EnsureTableAsync(_db, name);
        var key = new Dictionary<string, AttributeValue> { ["pk"] = new() { S = "p" }, ["sk"] = new() { S = "r" } };
        var item = new Dictionary<string, AttributeValue>(key) { ["data"] = new() { S = new string('y', 450_000) } };

        var put = await Assert.ThrowsAnyAsync<AmazonDynamoDBException>(
            () => _db.PutItemAsync(new PutItemRequest { TableName = name, Item = item }));
        var update = await Assert.ThrowsAnyAsync<AmazonDynamoDBException>(() => _db.UpdateItemAsync(new UpdateItemRequest
        {
            TableName = name,
            Key = key,
            UpdateExpression = "SET #d = :d",
            ExpressionAttributeNames = new Dictionary<string, string> { ["#d"] = "data" },
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":d"] = item["data"] },
        }));
        var transaction = await Assert.ThrowsAnyAsync<AmazonDynamoDBException>(() => _db.TransactWriteItemsAsync(
            new TransactWriteItemsRequest
            {
                TransactItems = [new TransactWriteItem { Put = new Put { TableName = name, Item = item } }],
            }));
        var other = await Assert.ThrowsAnyAsync<AmazonDynamoDBException>(() => _db.PutItemAsync(new PutItemRequest
        {
            TableName = name,
            Item = new Dictionary<string, AttributeValue> { ["pk"] = new() { S = "p" }, ["sk"] = new() { S = "" } },
        }));

        foreach (var ex in new[] { put, update, transaction, other })
            Console.WriteLine($"DYNAMO {ex.GetType().Name} {ex.ErrorCode}: {ex.Message}");
        Assert.True(DynamoErrors.IsItemTooLarge(put));
        Assert.True(DynamoErrors.IsItemTooLarge(update));
        Assert.Equal("ValidationException", other.ErrorCode);
        Assert.False(DynamoErrors.IsItemTooLarge(other));
    }
}

public abstract class SqlOrganizationSlugOwnershipTests : OrganizationSlugOwnershipTestsBase, IAsyncLifetime
{
    private readonly List<SqlDataSource> _sources = [];

    /// <summary>A dialect over this test's one database.</summary>
    protected abstract ISqlDialect NewDialect();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var source in _sources) await source.DisposeAsync();
    }

    protected override string? OversizedBranding => null;

    private SqlDataSource Source(ISqlDialect dialect)
    {
        var source = new SqlDataSource(dialect);
        _sources.Add(source);
        return source;
    }

    private protected override async Task<Backend> NewBackendAsync()
    {
        var source = Source(NewDialect());
        await source.EnsureTableAsync("Organizations");
        await source.EnsureTableAsync("OrganizationSlugs");
        var organizations = new SqlTable(source, "Organizations");
        var slugs = new SqlTable(source, "OrganizationSlugs");
        var slugPk = Live.PK("orgslug");
        return new Backend(
            writer => new SqlOrganizationStore(organizations, slugs, Live, writer),
            gate => new SqlOrganizationStore(
                organizations, new SqlTable(Source(new ParkingDialect(NewDialect(), gate)), "OrganizationSlugs"), Live),
            async slug => (await slugs.GetAsync(slugPk, slug))?.GetStr("organizationId"),
            (slug, organizationId) =>
            {
                var row = new SqlRow(slugPk, slug);
                row.PutS("organizationId", organizationId);
                return slugs.PutAsync(row);
            });
    }

    /// <summary>Waits at the gate while building the first statement conditioned on the slug row's claim.
    /// The wait blocks, so the store call has to run on its own thread.</summary>
    private sealed class ParkingDialect(ISqlDialect inner, Gate gate) : ISqlDialect, IAsyncDisposable
    {
        public string Name => inner.Name;
        public string AttrsParameter => inner.AttrsParameter;
        public string AttrsWith(params (string Attribute, string Value)[] assignments) => inner.AttrsWith(assignments);
        public System.Data.Common.DbConnection CreateConnection() => inner.CreateConnection();
        public Task PrepareAsync(System.Data.Common.DbConnection connection, CancellationToken ct)
            => inner.PrepareAsync(connection, ct);
        public string TableRef(string table) => inner.TableRef(table);
        public IReadOnlyList<string> CreateTableStatements(string table) => inner.CreateTableStatements(table);
        public Task VerifyTableAsync(System.Data.Common.DbConnection connection, string table, CancellationToken ct)
            => inner.VerifyTableAsync(connection, table, ct);

        public string AttrExpression(string attribute, string? alias = null)
        {
            if (attribute == "claim") gate.ParkAsync().GetAwaiter().GetResult();
            return inner.AttrExpression(attribute, alias);
        }

        public ValueTask DisposeAsync()
            => inner is IAsyncDisposable disposable ? disposable.DisposeAsync() : ValueTask.CompletedTask;
    }
}

public sealed class SqliteOrganizationSlugOwnershipTests : SqlOrganizationSlugOwnershipTests
{
    private readonly string _database = $"Data Source=own-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    protected override ISqlDialect NewDialect() => new SqliteDialect(_database);
}

[Collection("Postgres")]
public sealed class PostgresOrganizationSlugOwnershipTests(PostgresFixture postgres) : SqlOrganizationSlugOwnershipTests
{
    private readonly string _schema = $"own{Guid.NewGuid():N}";

    protected override ISqlDialect NewDialect()
        => new PostgresDialect(postgres.ConnectionString, schema: _schema, allowUnverifiedTls: true);
}
