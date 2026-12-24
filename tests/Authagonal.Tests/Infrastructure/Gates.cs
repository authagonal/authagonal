using System.Security.Cryptography;
using System.Text;
using Authagonal.Core.Services;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// Parks the first caller after <see cref="Arm"/> until <see cref="Release"/>, so a test can land another
/// writer between two steps of a store method.
/// </summary>
internal sealed class Gate
{
    private int _armed;
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Arm() => Volatile.Write(ref _armed, 1);
    public Task WaitUntilReachedAsync() => _reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
    public void Release() => _released.TrySetResult();

    public async Task ParkAsync()
    {
        if (Interlocked.Exchange(ref _armed, 0) != 1) return;
        _reached.TrySetResult();
        await _released.Task;
    }
}

/// <summary>A reversible stand-in cipher that parks in <c>ProtectAsync</c>.</summary>
internal sealed class GatedCipher : IFieldCipher
{
    public const string Prefix = "enc:";
    public Gate Gate { get; } = new();

    public async Task<string> ProtectAsync(string plaintext, CancellationToken ct = default)
    {
        await Gate.ParkAsync();
        return Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));
    }

    public Task<string> ResolveAsync(string stored, CancellationToken ct = default)
        => Task.FromResult(stored.StartsWith(Prefix, StringComparison.Ordinal)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(stored[Prefix.Length..])) : stored);
}

/// <summary>A deterministic stand-in blind-index tokenizer that parks before it answers.</summary>
internal sealed class GatedTokenizer : IIndexTokenizer
{
    public Gate Gate { get; } = new();

    private static string Token(string value) => "tok_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public async Task<string> TokenizeAsync(string value, CancellationToken ct = default)
    {
        await Gate.ParkAsync();
        return Token(value);
    }

    public async Task<IReadOnlyList<string>> TokenizeBatchAsync(IReadOnlyList<string> values, CancellationToken ct = default)
    {
        await Gate.ParkAsync();
        return values.Select(Token).ToList();
    }
}

/// <summary>Parks on the delete tombstone for <paramref name="table"/>, which stores write just before deleting.</summary>
internal sealed class GatedChangeWriter(string table) : IChangeWriter
{
    public Gate Gate { get; } = new();

    public async Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
    {
        if (tableName == table) await Gate.ParkAsync();
    }

    public Task WriteBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
        => Task.CompletedTask;
    public Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        => Task.CompletedTask;
    public Task WriteUpsertBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
        => Task.CompletedTask;
}

/// <summary>Runs a one-shot hook when a store records a change, which the stores do between their writes.
/// Events are <c>upsert:Table</c> and <c>delete:Table</c>.</summary>
internal sealed class HookChangeWriter : IChangeWriter
{
    private readonly Dictionary<string, Func<Task>> _hooks = [];

    public HookChangeWriter On(string change, Func<Task> hook)
    {
        _hooks[change] = hook;
        return this;
    }

    /// <summary>Parks the store at <paramref name="change"/> until the returned gate is released.</summary>
    public Gate ParkAt(string change)
    {
        var gate = new Gate();
        gate.Arm();
        On(change, gate.ParkAsync);
        return gate;
    }

    /// <summary>Fails at <paramref name="change"/> after letting it pass <paramref name="skip"/> times.</summary>
    public HookChangeWriter FailAt(string change, int skip = 0)
        => On(change, skip == 0
            ? () => throw new IOException($"injected failure at {change}")
            : () =>
            {
                FailAt(change, skip - 1);
                return Task.CompletedTask;
            });

    private Task RunAsync(string change) => _hooks.Remove(change, out var hook) ? hook() : Task.CompletedTask;

    public Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        => RunAsync($"delete:{tableName}");
    public Task WriteBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
        => Task.CompletedTask;
    public Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        => RunAsync($"upsert:{tableName}");
    public Task WriteUpsertBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
        => Task.CompletedTask;
}
