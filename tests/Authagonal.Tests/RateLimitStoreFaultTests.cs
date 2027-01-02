using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Authagonal.AzureProvider;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// With <c>Auth:DurableRateLimiting</c> on, a counter store that throws or runs out of time leaves the
/// instance limiting by itself, under the same budgets.
/// </summary>
public sealed class RateLimitStoreFaultTests(ITestOutputHelper output)
{
    private sealed class SilentCounterStore : IRateLimitCounterStore
    {
        public async Task<long> IncrementAsync(string bucketKey, DateTimeOffset expiresAt, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    private static async Task<AuthagonalTestFactory> StartAsync(IRateLimitCounterStore store, int budget)
    {
        var factory = new AuthagonalTestFactory
        {
            RateLimitCounterStore = store,
            ConfigureAuthOptions = o => o.MaxLoginAttemptsPerIp = budget,
        };
        factory.Configuration["Auth:DurableRateLimiting"] = "true";
        await factory.SeedTestDataAsync();
        return factory;
    }

    private static async Task<List<HttpStatusCode>> SignInAsync(AuthagonalTestFactory factory, int attempts)
    {
        var client = factory.CreateClient();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < attempts; i++)
        {
            var response = await client.PostAsJsonAsync("/api/auth/login",
                new { email = "nobody@example.com", password = "wrong-password" });
            statuses.Add(response.StatusCode);
        }
        return statuses;
    }

    [Fact]
    public async Task AHealthyStore_EnforcesTheBudget()
    {
        await using var factory = await StartAsync(new InMemoryRateLimitCounterStore(), budget: 3);

        var statuses = await SignInAsync(factory, 4);

        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses.Take(3));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[3]);
    }

    [Fact]
    public async Task AFailingStore_StillEnforcesTheBudget()
    {
        await using var factory = await StartAsync(new InMemoryRateLimitCounterStore { Fail = true }, budget: 3);

        var statuses = await SignInAsync(factory, 4);

        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses.Take(3));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[3]);
    }

    [Fact]
    public async Task AStoreThatDoesNotAnswerInTime_StillEnforcesTheBudget()
    {
        await using var factory = await StartAsync(new SilentCounterStore(), budget: 1);

        var statuses = await SignInAsync(factory, 2);

        Assert.NotEqual(HttpStatusCode.TooManyRequests, statuses[0]);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[1]);
    }

    /// <summary>
    /// A store that does not stop for its token is not waited for past the time allowed. SQLite is one: its
    /// calls run on the caller's thread and retry a locked database until the command times out.
    /// </summary>
    [Fact]
    public async Task ALockedSqliteDatabase_DoesNotHoldTheCheckPastItsTime()
    {
        var path = Path.Combine(Path.GetTempPath(), $"authagonal-locked-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path};Default Timeout=15;Pooling=False";
        try
        {
            await using var source = new SqlDataSource(new SqliteDialect(connectionString));
            await source.EnsureTableAsync("RateLimitCounters");
            var limiter = new DurableRateLimiter(
                new SqlRateLimitCounterStore(new SqlTable(source, "RateLimitCounters"), EnvPartitioner.Live),
                NullLogger<DurableRateLimiter>.Instance);
            await using var holder = new SqliteConnection(connectionString);
            await holder.OpenAsync();
            await using (var begin = holder.CreateCommand())
            {
                begin.CommandText = "BEGIN EXCLUSIVE";
                await begin.ExecuteNonQueryAsync();
            }

            var clock = Stopwatch.StartNew();
            var first = await limiter.IsRateLimitedAsync("locked", 1, TimeSpan.FromMinutes(10));
            var firstTook = clock.Elapsed;
            var second = await limiter.IsRateLimitedAsync("locked", 1, TimeSpan.FromMinutes(10));

            Assert.InRange(firstTook, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(6));
            // Counted in this instance, against the same budget.
            Assert.False(first);
            Assert.True(second);
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                try { File.Delete(file); }
                catch (IOException) { }
            }
        }
    }

    /// <summary>
    /// Each SQLite call blocks the thread that makes it, so a burst on a locked database must not be given a
    /// thread per check: the answers need threads too.
    /// </summary>
    [Fact]
    public async Task ABurstOnALockedSqliteDatabase_IsAnsweredInItsTime_AndTheLogSaysWhy()
    {
        var path = Path.Combine(Path.GetTempPath(), $"authagonal-locked-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path};Default Timeout=15;Pooling=False";
        try
        {
            await using var source = new SqlDataSource(new SqliteDialect(connectionString));
            await source.EnsureTableAsync("RateLimitCounters");
            var log = new CauseLogger();
            var limiter = new DurableRateLimiter(
                new SqlRateLimitCounterStore(new SqlTable(source, "RateLimitCounters"), EnvPartitioner.Live), log);
            await using var holder = new SqliteConnection(connectionString);
            await holder.OpenAsync();
            await using (var begin = holder.CreateCommand())
            {
                begin.CommandText = "BEGIN EXCLUSIVE";
                await begin.ExecuteNonQueryAsync();
            }

            var clock = Stopwatch.StartNew();
            var answers = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(
                () => limiter.IsRateLimitedAsync("burst", 25, TimeSpan.FromHours(1)))));
            var took = clock.Elapsed;

            Assert.True(took < TimeSpan.FromSeconds(8), $"50 checks took {took.TotalSeconds:F1} s");
            // All counted in this instance, against the same budget.
            Assert.Equal(25, answers.Count(limited => limited));
            Assert.Contains(log.Causes, cause => cause.Contains("database is locked", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                try { File.Delete(file); }
                catch (IOException) { }
            }
        }
    }

    /// <summary>
    /// A queue for SQLite's one writer is not a store that cannot be reached: with another writer on the database,
    /// every check is still counted in the store, and no outage is logged.
    /// </summary>
    [Theory]
    [InlineData(1, 5000, 10)] // keys, checks, budget of each
    [InlineData(100, 5000, 5)]
    public async Task ABurstOnASqliteDatabaseAnotherIsWriting_IsHeldToItsBudget(int keys, int checks, int budget)
    {
        var path = Path.Combine(Path.GetTempPath(), $"authagonal-busy-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path}";
        try
        {
            await using var source = new SqlDataSource(new SqliteDialect(connectionString));
            await source.EnsureTableAsync("RateLimitCounters");
            var logs = new RecordingLoggerProvider();
            using var loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
            var limiter = new DurableRateLimiter(
                new SqlRateLimitCounterStore(new SqlTable(source, "RateLimitCounters"), EnvPartitioner.Live),
                loggers.CreateLogger<DurableRateLimiter>());

            // Holds the write lock 5 to 50 ms at a time, and waits for it again as another instance would.
            await using var other = new SqliteConnection(connectionString + ";Pooling=False");
            await other.OpenAsync();
            await using (var pragma = other.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout=5000";
                await pragma.ExecuteNonQueryAsync();
            }

            using var holding = new ManualResetEventSlim();
            using var done = new CancellationTokenSource();
            var random = new Random(1);
            var writing = new Thread(() =>
            {
                while (!done.IsCancellationRequested)
                {
                    using (var transaction = other.BeginTransaction())
                    {
                        holding.Set();
                        Thread.Sleep(random.Next(5, 51));
                        transaction.Commit();
                    }

                    Thread.Sleep(10);
                }
            });
            writing.Start();
            holding.Wait();

            var clock = Stopwatch.StartNew();
            bool[] answers;
            try
            {
                answers = await Task.WhenAll(Enumerable.Range(0, checks).Select(i => Task.Run(
                    () => limiter.IsRateLimitedAsync($"burst{i % keys}", budget, TimeSpan.FromHours(1)))));
            }
            finally
            {
                done.Cancel();
                writing.Join();
            }

            output.WriteLine(
                $"{checks} checks on {keys} keys: {answers.Count(limited => !limited)} let through of {keys * budget} "
                + $"allowed, in {clock.Elapsed.TotalSeconds:F2} s");
            Assert.Equal(keys * budget, answers.Count(limited => !limited));
            Assert.DoesNotContain(logs.Messages, m => m.StartsWith("Durable rate limiter", StringComparison.Ordinal));
        }
        finally
        {
            using (var pooled = new SqliteConnection(connectionString))
                SqliteConnection.ClearPool(pooled);
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                try { File.Delete(file); }
                catch (IOException) { }
            }
        }
    }

    [Fact]
    public async Task ChecksQueuedForSqlite_AreCountedInTheirTurn_AndOneThatStoppedWaitingIsNotCounted()
    {
        // The writer is stopped where it is about to take the write lock until all three are queued, and the first
        // caller gives up there. Nothing waits on a clock: kept off by another connection's lock instead, the writer
        // gives up after 1.5 seconds, which a busy machine can spend between two lines of a test.
        using var queued = new ManualResetEventSlim();
        using var leaving = new CancellationTokenSource();
        await WithSqliteCounterAsync(async (store, _) =>
        {
            var expires = DateTimeOffset.UtcNow.AddHours(1);
            var gaveUp = store.IncrementAsync("queue", expires, leaving.Token);
            var second = store.IncrementAsync("queue", expires);
            var third = store.IncrementAsync("queue", expires);
            queued.Set();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gaveUp);
            Assert.Equal(1, await second);
            Assert.Equal(2, await third);
            Assert.Equal(3, await store.IncrementAsync("queue", expires));
        }, connectionString => new PausingDialect(connectionString, () =>
        {
            queued.Wait(TimeSpan.FromMinutes(1));
            leaving.Cancel();
        }));
    }

    [Fact]
    public async Task AfterSqliteStayedLocked_TheNextCheckIsCountedAgain()
    {
        await WithSqliteCounterAsync(async (store, other) =>
        {
            var expires = DateTimeOffset.UtcNow.AddHours(1);
            using (var writing = other.BeginTransaction())
            {
                var refused = await Assert.ThrowsAsync<SqliteException>(() => store.IncrementAsync("queue", expires));
                Assert.Contains("database is locked", refused.Message);
                writing.Commit();
            }

            Assert.Equal(1, await store.IncrementAsync("queue", expires));
        });
    }

    /// <summary>A counter store on a SQLite file of its own, and a second connection to hold its write lock with.</summary>
    private static async Task WithSqliteCounterAsync(
        Func<SqlRateLimitCounterStore, SqliteConnection, Task> body, Func<string, ISqlDialect>? dialect = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"authagonal-queue-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path};Pooling=False";
        try
        {
            await using var source = new SqlDataSource(
                dialect?.Invoke(connectionString) ?? new SqliteDialect(connectionString));
            await source.EnsureTableAsync("RateLimitCounters");
            await using var other = new SqliteConnection(connectionString);
            await other.OpenAsync();
            await body(new SqlRateLimitCounterStore(new SqlTable(source, "RateLimitCounters"), EnvPartitioner.Live), other);
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                try { File.Delete(file); }
                catch (IOException) { }
            }
        }
    }

    /// <summary>SQLite, with <paramref name="beforeLock"/> run by a connection about to begin a transaction.</summary>
    private sealed class PausingDialect(string connectionString, Action beforeLock) : ISqlDialect
    {
        private readonly SqliteDialect _sqlite = new(connectionString);

        public string Name => _sqlite.Name;
        public DbConnection CreateConnection() => new PausingConnection(connectionString, beforeLock);
        public Task PrepareAsync(DbConnection connection, CancellationToken ct) => _sqlite.PrepareAsync(connection, ct);
        public string TableRef(string table) => _sqlite.TableRef(table);
        public string AttrExpression(string attribute, string? alias = null) => _sqlite.AttrExpression(attribute, alias);
        public string AttrsWith(params (string Attribute, string Value)[] assignments) => _sqlite.AttrsWith(assignments);
        public string AttrsParameter => _sqlite.AttrsParameter;
        public IReadOnlyList<string> CreateTableStatements(string table) => _sqlite.CreateTableStatements(table);

        public Task VerifyTableAsync(DbConnection connection, string table, CancellationToken ct)
            => _sqlite.VerifyTableAsync(connection, table, ct);
    }

    private sealed class PausingConnection(string connectionString, Action beforeLock) : SqliteConnection(connectionString)
    {
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            beforeLock();
            return base.BeginDbTransaction(isolationLevel);
        }
    }

    /// <summary>Fails some seconds after it was asked, whatever its token says.</summary>
    private sealed class LateFailureStore : IRateLimitCounterStore
    {
        public async Task<long> IncrementAsync(string bucketKey, DateTimeOffset expiresAt, CancellationToken ct = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None);
            throw new InvalidOperationException("the store's own reason");
        }
    }

    [Fact]
    public async Task ACallGivenUpOn_HasItsFailureLogged()
    {
        var log = new CauseLogger();
        var limiter = new DurableRateLimiter(new LateFailureStore(), log);

        await limiter.IsRateLimitedAsync("late", 1, TimeSpan.FromMinutes(1));
        for (var i = 0; i < 100 && !log.Causes.Contains("the store's own reason"); i++)
            await Task.Delay(100);

        Assert.Contains("the store's own reason", log.Causes);
    }

    /// <summary>Keeps the message of each exception logged.</summary>
    private sealed class CauseLogger : ILogger<DurableRateLimiter>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _causes = new();

        public IReadOnlyCollection<string> Causes => _causes;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null) _causes.Enqueue(exception.GetBaseException().Message);
        }
    }

    [Fact]
    public async Task AnOutageIsLoggedOnceRatherThanPerRequest()
    {
        await using var factory = await StartAsync(new InMemoryRateLimitCounterStore { Fail = true }, budget: 100);

        await SignInAsync(factory, 3);

        Assert.Single(factory.LogSink.Messages, m => m.StartsWith("Durable rate limiter", StringComparison.Ordinal));
    }
}

/// <summary>One log line when an outage starts and one when it ends.</summary>
public sealed class DurableRateLimiterOutageLogTests
{
    [Fact]
    public async Task EachOutageIsReportedOnceAtItsStartAndOnceAtItsEnd()
    {
        var store = new InMemoryRateLimitCounterStore();
        var logs = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var limiter = new DurableRateLimiter(store, factory.CreateLogger<DurableRateLimiter>())
        {
            OutageQuietPeriod = TimeSpan.Zero,
        };
        Task CallAsync() => limiter.IsRateLimitedAsync("k", 100, TimeSpan.FromMinutes(1));

        for (var outage = 0; outage < 2; outage++)
        {
            store.Fail = true;
            await CallAsync();
            await CallAsync();
            store.Fail = false;
            await CallAsync();
            await CallAsync();
        }

        Assert.Equal(2, logs.Messages.Count(m => m.Contains("could not reach its store", StringComparison.Ordinal)));
        Assert.Equal(2, logs.Messages.Count(m => m.Contains("answering again", StringComparison.Ordinal)));
        Assert.Equal(4, logs.Messages.Count);
    }

    /// <summary>A store that fails only some calls is one outage, not one per failure.</summary>
    [Fact]
    public async Task AFlappingStoreDoesNotLogOnEveryFailure()
    {
        var store = new InMemoryRateLimitCounterStore();
        var logs = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var limiter = new DurableRateLimiter(store, factory.CreateLogger<DurableRateLimiter>());

        for (var i = 0; i < 10; i++)
        {
            store.Fail = i % 2 == 0;
            await limiter.IsRateLimitedAsync("k", 100, TimeSpan.FromMinutes(1));
        }

        Assert.Single(logs.Messages);
    }
}

/// <summary>
/// An Azure counter that cannot be written inside the limiter's time, because the table is slow or because
/// other callers keep writing the same row, is counted in the instance that received the request, under the
/// same budget.
/// </summary>
[Collection("Azurite")]
public sealed class AzureRateLimitSlowContentionTests(AzuriteFixture azurite)
{
    /// <summary>Takes its time over every round trip.</summary>
    private sealed class SlowRoundTrips(TimeSpan each) : HttpPipelinePolicy
    {
        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            await Task.Delay(each, message.CancellationToken);
            await ProcessNextAsync(message, pipeline);
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            ProcessNext(message, pipeline);
    }

    /// <summary>Takes its time over every conditional write and, when asked, lets another writer in first.</summary>
    private sealed class SlowWrites(TableClient rival, bool contend) : HttpPipelinePolicy
    {
        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            if (message.Request.Method == RequestMethod.Put)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), message.CancellationToken);
                if (contend)
                {
                    // Rewrites every row as it stands, which moves its ETag on.
                    await foreach (var row in rival.QueryAsync<TableEntity>())
                        await rival.UpdateEntityAsync(row, ETag.All, TableUpdateMode.Replace);
                }
            }
            await ProcessNextAsync(message, pipeline);
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            ProcessNext(message, pipeline);
    }

    private (TableRateLimitCounterStore Store, TableClient Plain) NewStore(Func<TableClient, HttpPipelinePolicy> policy)
    {
        var name = $"ratelimit{Guid.NewGuid():N}"[..20];
        var plain = new TableClient(azurite.ConnectionString, name);
        plain.CreateIfNotExists();
        var options = new TableClientOptions();
        options.AddPolicy(policy(plain), HttpPipelinePosition.PerCall);
        return (new TableRateLimitCounterStore(new TableClient(azurite.ConnectionString, name, options),
            EnvPartitioner.Live), plain);
    }

    private static DurableRateLimiter Limiter(IRateLimitCounterStore store) =>
        new(store, NullLogger<DurableRateLimiter>.Instance);

    private static Task<bool[]> ConcurrentlyAsync(DurableRateLimiter limiter, int callers, int budget) =>
        Task.WhenAll(Enumerable.Range(0, callers).Select(_ =>
            limiter.IsRateLimitedAsync("scim|client-1", budget, TimeSpan.FromHours(1))));

    /// <summary>A limiter and its table, the bucket already holding one hit.</summary>
    private async Task<DurableRateLimiter> ContendedAsync()
    {
        var (store, plain) = NewStore(rival => new SlowWrites(rival, contend: true));
        await Limiter(new TableRateLimitCounterStore(plain, EnvPartitioner.Live))
            .IsRateLimitedAsync("k", 100, TimeSpan.FromHours(1));
        return Limiter(store);
    }

    [Fact]
    public async Task CallersInsideTheBudgetOfASlowStore_AreNotRefused()
    {
        var (store, _) = NewStore(_ => new SlowRoundTrips(TimeSpan.FromMilliseconds(100)));

        var refused = await ConcurrentlyAsync(Limiter(store), callers: 20, budget: 200);

        Assert.Equal(0, refused.Count(x => x));
    }

    [Fact]
    public async Task CallersPastTheBudgetOfASlowStore_AreStillRefused()
    {
        var (store, _) = NewStore(_ => new SlowRoundTrips(TimeSpan.FromMilliseconds(100)));

        var refused = await ConcurrentlyAsync(Limiter(store), callers: 30, budget: 5);

        // At most the budget from the store and the budget again from the instance, and never uncounted.
        Assert.InRange(refused.Count(x => !x), 1, 10);
    }

    [Fact]
    public async Task ACounterStillContendedWhenTimeRunsOut_IsCountedByTheInstance()
    {
        var limiter = await ContendedAsync();

        Assert.False(await limiter.IsRateLimitedAsync("k", 1, TimeSpan.FromHours(1)));
        Assert.True(await limiter.IsRateLimitedAsync("k", 1, TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task ACallerThatLeavesWhileTheCounterIsContended_IsNotAnsweredAsRefused()
    {
        var limiter = await ContendedAsync();
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            limiter.IsRateLimitedAsync("k", 100, TimeSpan.FromHours(1), caller.Token));
    }

    [Fact]
    public async Task ACounterStillContendedWhenTimeRunsOut_IsReportedAsOutOfTime()
    {
        var (store, plain) = NewStore(rival => new SlowWrites(rival, contend: true));
        await new TableRateLimitCounterStore(plain, EnvPartitioner.Live)
            .IncrementAsync("hot", DateTimeOffset.UtcNow.AddMinutes(5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var error = await Record.ExceptionAsync(() =>
            store.IncrementAsync("hot", DateTimeOffset.UtcNow.AddMinutes(5), timeout.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    /// <summary>Slowness with nobody else writing is not contention.</summary>
    [Fact]
    public async Task ASlowCounterNobodyElseIsWriting_IsNotReportedAsContention()
    {
        var (store, plain) = NewStore(rival => new SlowWrites(rival, contend: false));
        await new TableRateLimitCounterStore(plain, EnvPartitioner.Live)
            .IncrementAsync("hot", DateTimeOffset.UtcNow.AddMinutes(5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var error = await Record.ExceptionAsync(() =>
            store.IncrementAsync("hot", DateTimeOffset.UtcNow.AddMinutes(5), timeout.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }
}
