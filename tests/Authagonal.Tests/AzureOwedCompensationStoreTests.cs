using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The owed-compensation store on Azure Tables, against real Table semantics (Azurite): the same contract
/// the SQL and Dynamo stores keep, including row keys built from ids that hold characters a Table key
/// refuses.
/// </summary>
[Collection("Azurite")]
public class AzureOwedCompensationStoreTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    [Fact]
    public async Task OwedCompensation_RecordListRemove_AndIsNotAProvisionRecord()
    {
        // Tables of this test's own, so nothing another test wrote is listed.
        var prefix = $"m{Guid.NewGuid():N}"[..17];
        TableClient T(string name)
        {
            var c = _svc.GetTableClient($"{prefix}{name}");
            c.CreateIfNotExists();
            return c;
        }

        await OwedCompensationStoreContract.RecordListRemove_AndIsNotAProvisionRecord(
            new TableOwedCompensationStore(T("OwedCompensations"), EnvPartitioner.Live),
            new TableUserProvisionStore(T("UserProvisions"), EnvPartitioner.Live));
    }

    [Fact]
    public async Task OwedCompensation_ConditionalRemoveAndReplace_LeaveANewerDebt()
    {
        var prefix = $"m{Guid.NewGuid():N}"[..17];
        var c = _svc.GetTableClient($"{prefix}OwedCompensations");
        c.CreateIfNotExists();
        await OwedCompensationStoreContract.ConditionalRemoveAndReplace_LeaveANewerDebt(
            new TableOwedCompensationStore(c, EnvPartitioner.Live));
    }

    /// <summary>
    /// A debt recorded between the retrier's read of the old one and its delete survives the delete, so the change
    /// log, which keeps one entry for a key, must not be left saying the key was deleted.
    /// </summary>
    [Fact]
    public async Task ARemoveThatLostToANewerDebt_LeavesTheChangeLogSayingItWasWritten()
    {
        var (store, direct, log, beforeDelete) = StoreWithChangeLog();
        var old = Debt("txn-1");
        await direct.RecordAsync(old);
        beforeDelete.Run = () => direct.RecordAsync(Debt("txn-2"));

        Assert.False(await store.RemoveIfUnchangedAsync(old));

        Assert.Equal("txn-2", Assert.Single(await store.ListAsync()).TransactionId);
        Assert.Equal(ChangeOp.Upsert, log.Op);
        Assert.DoesNotContain(ChangeOp.Delete, log.Ops);
    }

    [Fact]
    public async Task ARemoveOfADebtThatWentBeforeItsDelete_LogsNoDelete()
    {
        var (store, direct, log, beforeDelete) = StoreWithChangeLog();
        var old = Debt("txn-1");
        await direct.RecordAsync(old);
        beforeDelete.Run = () => direct.RemoveAsync(old.UserId, old.AppId);
        log.Ops.Clear();

        Assert.False(await store.RemoveIfUnchangedAsync(old));

        // The one delete is the other remover's own.
        Assert.Equal(ChangeOp.Delete, Assert.Single(log.Ops));
    }

    [Fact]
    public async Task ARemoveWhoseDeleteFailed_LogsNoDelete()
    {
        var (store, direct, log, beforeDelete) = StoreWithChangeLog();
        var old = Debt("txn-1");
        await direct.RecordAsync(old);
        beforeDelete.Run = () => throw new RequestFailedException(500, "the delete failed");

        var thrown = await Assert.ThrowsAsync<RequestFailedException>(() => store.RemoveIfUnchangedAsync(old));

        Assert.Equal(500, thrown.Status);
        Assert.Equal("txn-1", Assert.Single(await store.ListAsync()).TransactionId);
        Assert.DoesNotContain(ChangeOp.Delete, log.Ops);
    }

    /// <summary>
    /// The tombstone is written after the delete, so it can replace the entry of a debt recorded between the two.
    /// </summary>
    [Fact]
    public async Task ADebtRecordedBetweenTheDeleteAndItsTombstone_IsLoggedAsWritten()
    {
        var (store, direct, log, _) = StoreWithChangeLog();
        var old = Debt("txn-1");
        await direct.RecordAsync(old);
        log.BeforeDelete = () => direct.RecordAsync(Debt("txn-2"));

        Assert.True(await store.RemoveIfUnchangedAsync(old));

        Assert.Equal("txn-2", Assert.Single(await store.ListAsync()).TransactionId);
        Assert.Equal(ChangeOp.Upsert, log.Op);
    }

    private static OwedCompensation Debt(string transaction) => new()
    {
        UserId = "user-1", AppId = "app1", TransactionId = transaction,
        OwedSince = DateTimeOffset.UtcNow, NextAttemptAt = DateTimeOffset.UtcNow,
    };

    // Two stores over one table and one change log: the first runs a callback ahead of its delete request, the
    // second is for what another caller does meanwhile.
    private (TableOwedCompensationStore Store, TableOwedCompensationStore Direct, LastChange Log, BeforeFirstDelete BeforeDelete)
        StoreWithChangeLog()
    {
        var name = $"m{Guid.NewGuid():N}"[..17] + "OwedCompensations";
        var direct = _svc.GetTableClient(name);
        direct.CreateIfNotExists();
        var beforeDelete = new BeforeFirstDelete();
        var options = new TableClientOptions();
        options.AddPolicy(beforeDelete, HttpPipelinePosition.PerCall);
        var intercepted = new TableServiceClient(azurite.ConnectionString, options).GetTableClient(name);
        var log = new LastChange();
        return (new TableOwedCompensationStore(intercepted, EnvPartitioner.Live, log),
            new TableOwedCompensationStore(direct, EnvPartitioner.Live, log), log, beforeDelete);
    }

    private sealed class BeforeFirstDelete : HttpPipelinePolicy
    {
        public Func<Task>? Run { get; set; }

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            if (message.Request.Method == RequestMethod.Delete && Run is { } meanwhile)
            {
                Run = null;
                await meanwhile();
            }
            await ProcessNextAsync(message, pipeline);
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            throw new NotSupportedException();
    }

    private sealed class LastChange : IChangeWriter
    {
        public List<ChangeOp> Ops { get; } = [];
        public ChangeOp? Op => Ops.Count == 0 ? null : Ops[^1];
        public Func<Task>? BeforeDelete { get; set; }

        public async Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        {
            if (BeforeDelete is { } meanwhile)
            {
                BeforeDelete = null;
                await meanwhile();
            }
            Ops.Add(ChangeOp.Delete);
        }

        public Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        {
            Ops.Add(ChangeOp.Upsert);
            return Task.CompletedTask;
        }

        public Task WriteBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task WriteUpsertBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
