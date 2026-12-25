using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Reflection;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Clustering;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AzureProvider.Clustering;
using Authagonal.Core.Clustering;
using Authagonal.SqlProvider.Clustering;
using Authagonal.SqlProvider.Sql;
using Authagonal.Tests.Infrastructure;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>The store refuses a bus's polls while <see cref="Failing"/>, and counts them.</summary>
public sealed class PollFault
{
    public volatile bool Failing = true;
    private int _refused;

    public int Refused => Volatile.Read(ref _refused);

    public bool Refuse()
    {
        if (!Failing) return false;
        Interlocked.Increment(ref _refused);
        return true;
    }
}

/// <summary>A clock that moves only when told to.</summary>
internal sealed class ManualClock : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

/// <summary>
/// A poll that keeps failing is logged at Error once, then about once a minute with the number of failures since the
/// last line, and at Information when it recovers. The same promise for every bus.
/// </summary>
internal static class PollFailureScenario
{
    public static async Task RunAsync<TBus>(TBus bus, MessageLog<TBus> log, ManualClock clock, PollFault fault)
        where TBus : IClusterEventBus, IHostedService
    {
        using var subscription = bus.Subscribe("poll-topic", (_, _) => Task.CompletedTask);
        await bus.StartAsync(CancellationToken.None);
        try
        {
            await PollsAsync(fault, 8);
            var first = Assert.Single(log.Messages(LogLevel.Error));
            Assert.Contains("poll-topic", first);

            clock.Advance(TimeSpan.FromSeconds(61));
            await PollsAsync(fault, 8);
            var errors = log.Messages(LogLevel.Error);
            Assert.Equal(2, errors.Count);
            Assert.Matches(@"\b([7-9]|\d{2,}) failed poll", errors[1]);
            Assert.Empty(log.Messages(LogLevel.Information));

            fault.Failing = false;
            await UntilAsync(() => log.Messages(LogLevel.Information).Count > 0);
            await Task.Delay(500);
            Assert.Contains("poll-topic", Assert.Single(log.Messages(LogLevel.Information)));
            Assert.Equal(2, log.Messages(LogLevel.Error).Count);

            // A new outage is reported at once, without waiting out the minute.
            fault.Failing = true;
            await PollsAsync(fault, 8);
            Assert.Equal(3, log.Messages(LogLevel.Error).Count);
        }
        finally
        {
            await bus.StopAsync(CancellationToken.None);
        }
    }

    private static Task PollsAsync(PollFault fault, int more)
    {
        var target = fault.Refused + more;
        return UntilAsync(() => fault.Refused >= target);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met within timeout");
            await Task.Delay(20);
        }
    }
}

[Collection("Azurite")]
public sealed class TableBusPollFailureLoggingTests(AzuriteFixture azurite)
{
    private sealed class RefuseQueries(PollFault fault) : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.Method == HttpMethod.Get
            && request.RequestUri!.AbsolutePath.EndsWith("()", StringComparison.Ordinal)
            && fault.Refuse()
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    RequestMessage = request,
                    Content = new StringContent(""),
                })
                : base.SendAsync(request, ct);
    }

    [Fact]
    public async Task APollThatKeepsFailing_IsLoggedOnceAMinute_AndItsRecovery()
    {
        var fault = new PollFault();
        var options = new TableClientOptions { Transport = new HttpClientTransport(new HttpClient(new RefuseQueries(fault))) };
        options.Retry.MaxRetries = 0;
        var table = new TableServiceClient(azurite.ConnectionString, options)
            .GetTableClient($"clusterevents{Guid.NewGuid():N}");
        var log = new MessageLog<TableClusterEventBus>();
        var clock = new ManualClock();
        var bus = new TableClusterEventBus(table, TimeSpan.FromMilliseconds(50), log) { Clock = clock };

        await PollFailureScenario.RunAsync(bus, log, clock, fault);
    }
}

[Collection("Dynamo")]
public sealed class DynamoBusPollFailureLoggingTests(DynamoFixture dynamo)
{
    public class RefuseQueries : DispatchProxy
    {
        public IAmazonDynamoDB Inner = null!;
        public PollFault Fault = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IAmazonDynamoDB.QueryAsync) && Fault.Refuse()
                ? Task.FromException<QueryResponse>(new AmazonDynamoDBException("simulated refusal"))
                : targetMethod.Invoke(Inner, args);
    }

    [Fact]
    public async Task APollThatKeepsFailing_IsLoggedOnceAMinute_AndItsRecovery()
    {
        var real = dynamo.CreateClient();
        await DynamoTableProvisioner.EnsureTableAsync(real, "clBusPollLog");
        var fault = new PollFault();
        var db = DispatchProxy.Create<IAmazonDynamoDB, RefuseQueries>();
        var proxy = (RefuseQueries)(object)db;
        proxy.Inner = real;
        proxy.Fault = fault;
        var log = new MessageLog<DynamoClusterEventBus>();
        var clock = new ManualClock();
        var bus = new DynamoClusterEventBus(new DynamoTable(db, "clBusPollLog"), TimeSpan.FromMilliseconds(50), log)
        {
            Clock = clock,
        };

        await PollFailureScenario.RunAsync(bus, log, clock, fault);
    }
}

public sealed class SqlBusPollFailureLoggingTests
{
    private sealed class RefuseConnections(ISqlDialect inner, PollFault fault) : ISqlDialect
    {
        public volatile bool Armed;

        public Task PrepareAsync(DbConnection connection, CancellationToken ct) =>
            Armed && fault.Refuse()
                ? Task.FromException(new TimeoutException("simulated driver timeout"))
                : inner.PrepareAsync(connection, ct);

        public string Name => inner.Name;
        public DbConnection CreateConnection() => inner.CreateConnection();
        public string TableRef(string table) => inner.TableRef(table);
        public string AttrExpression(string attribute, string? alias = null) => inner.AttrExpression(attribute, alias);
        public string AttrsParameter => inner.AttrsParameter;
        public string AttrsWith(params (string Attribute, string Value)[] assignments) => inner.AttrsWith(assignments);
        public IReadOnlyList<string> CreateTableStatements(string table) => inner.CreateTableStatements(table);
        public Task VerifyTableAsync(DbConnection connection, string table, CancellationToken ct) =>
            inner.VerifyTableAsync(connection, table, ct);
    }

    [Fact]
    public async Task APollThatKeepsFailing_IsLoggedOnceAMinute_AndItsRecovery()
    {
        await using var real = SqlTestSource.Sqlite();
        var fault = new PollFault();
        var dialect = new RefuseConnections(real.Dialect, fault);
        await using var source = new SqlDataSource(dialect);
        await source.EnsureTableAsync("ClusterEventsPollLog");
        dialect.Armed = true;
        var log = new MessageLog<SqlClusterEventBus>();
        var clock = new ManualClock();
        await using var bus = new SqlClusterEventBus(
            new SqlTable(source, "ClusterEventsPollLog"), TimeSpan.FromMilliseconds(50), log) { Clock = clock };

        await PollFailureScenario.RunAsync(bus, log, clock, fault);
    }
}

/// <summary>A table or container create that keeps failing is logged the way a failing poll is.</summary>
[Collection("Azurite")]
public sealed class ClusterStorageCreateFailureLoggingTests(AzuriteFixture azurite)
{
    private sealed class RefuseCreates(PollFault fault, HttpStatusCode status = HttpStatusCode.Forbidden)
        : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            IsCreate(request) && fault.Refuse()
                ? Task.FromResult(new HttpResponseMessage(status)
                {
                    RequestMessage = request,
                    Content = new StringContent(""),
                })
                : base.SendAsync(request, ct);

        private static bool IsCreate(HttpRequestMessage r) =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/Tables", StringComparison.Ordinal)
            || r.Method == HttpMethod.Put && r.RequestUri!.Query == "?restype=container";
    }

    private static List<string> About<T>(MessageLog<T> log, LogLevel level, string what) =>
        [.. log.Messages(level).Where(m => m.Contains(what, StringComparison.Ordinal))];

    [Fact]
    public async Task ATableCreateThatKeepsFailing_IsLoggedOnceAMinute_AndItsRecovery()
    {
        var fault = new PollFault();
        var options = new TableClientOptions { Transport = new HttpClientTransport(new HttpClient(new RefuseCreates(fault))) };
        options.Retry.MaxRetries = 0;
        var name = $"clusterevents{Guid.NewGuid():N}";
        var table = new TableServiceClient(azurite.ConnectionString, options).GetTableClient(name);
        var log = new MessageLog<TableClusterEventBus>();
        var clock = new ManualClock();
        var bus = new TableClusterEventBus(table, TimeSpan.FromMilliseconds(50), log) { Clock = clock };
        using var subscription = bus.Subscribe("create-topic", (_, _) => Task.CompletedTask);

        async Task UntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Condition not met within timeout");
                await Task.Delay(20);
            }
        }
        Task AttemptsAsync(int more)
        {
            var target = fault.Refused + more;
            return UntilAsync(() => fault.Refused >= target);
        }

        await bus.StartAsync(CancellationToken.None);
        try
        {
            await AttemptsAsync(8);
            Assert.Single(About(log, LogLevel.Warning, "table"));

            clock.Advance(TimeSpan.FromSeconds(61));
            await AttemptsAsync(8);
            var warnings = About(log, LogLevel.Warning, "table");
            Assert.Equal(2, warnings.Count);
            Assert.Matches(@"\b([7-9]|\d{2,}) failed attempt", warnings[1]);
            Assert.Empty(About(log, LogLevel.Information, "table"));

            fault.Failing = false;
            await UntilAsync(() => About(log, LogLevel.Information, "table").Count > 0);
            await Task.Delay(500);
            Assert.Single(About(log, LogLevel.Information, "table"));

            // A new outage is reported at once.
            fault.Failing = true;
            await new TableServiceClient(azurite.ConnectionString).DeleteTableAsync(name);
            await AttemptsAsync(8);
            Assert.Equal(3, About(log, LogLevel.Warning, "table").Count);
        }
        finally
        {
            await bus.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task ACreateRefusedForATableThatExists_IsLoggedOnce_AndEventsFlow(HttpStatusCode status)
    {
        var name = $"clusterevents{Guid.NewGuid():N}";
        await new TableServiceClient(azurite.ConnectionString).CreateTableAsync(name);
        var fault = new PollFault();
        var options = new TableClientOptions
        {
            Transport = new HttpClientTransport(new HttpClient(new RefuseCreates(fault, status))),
        };
        options.Retry.MaxRetries = 0;
        var table = new TableServiceClient(azurite.ConnectionString, options).GetTableClient(name);
        var log = new MessageLog<TableClusterEventBus>();
        var clock = new ManualClock();
        var bus = new TableClusterEventBus(table, TimeSpan.FromMilliseconds(50), log) { Clock = clock };
        var delivered = 0;
        using var subscription = bus.Subscribe("create-topic", (_, _) =>
        {
            Interlocked.Increment(ref delivered);
            return Task.CompletedTask;
        });

        await bus.StartAsync(CancellationToken.None);
        try
        {
            for (var minute = 1; minute <= 3; minute++)
            {
                await bus.PublishAsync("create-topic", new byte[] { 1 });
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (Volatile.Read(ref delivered) < minute)
                {
                    Assert.True(DateTime.UtcNow < deadline, "the event was not delivered");
                    await Task.Delay(20);
                }

                clock.Advance(TimeSpan.FromSeconds(61));
            }
        }
        finally
        {
            await bus.StopAsync(CancellationToken.None);
        }

        Assert.Single(About(log, LogLevel.Warning, "table"));
        // The poll loop and the first publish may both be refused before either has asked whether the table is there.
        Assert.InRange(fault.Refused, 1, 2);
    }

    private BlobLeaseProvider LeaseProvider(string container, PollFault fault, MessageLog<BlobLeaseProvider> log,
        ManualClock clock)
    {
        var options = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04)
        {
            Transport = new HttpClientTransport(new HttpClient(new RefuseCreates(fault))),
        };
        options.Retry.MaxRetries = 0;
        return new BlobLeaseProvider(new BlobServiceClient(azurite.ConnectionString, options), container, log)
        {
            Clock = clock,
        };
    }

    private static Task<bool> AcquireAsync(BlobLeaseProvider provider) =>
        provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15));

    [Fact]
    public async Task AContainerCreateThatKeepsFailing_IsLoggedOnceAMinute_AndItsRecovery()
    {
        var fault = new PollFault();
        var log = new MessageLog<BlobLeaseProvider>();
        var clock = new ManualClock();
        var name = $"lease{Guid.NewGuid():N}";
        var provider = LeaseProvider(name, fault, log, clock);

        // One line for the create and one for the lease it could not take.
        for (var i = 0; i < 8; i++) Assert.False(await AcquireAsync(provider));
        Assert.Equal(2, log.Messages(LogLevel.Warning).Count);

        clock.Advance(TimeSpan.FromSeconds(61));
        for (var i = 0; i < 8; i++) Assert.False(await AcquireAsync(provider));
        var warnings = log.Messages(LogLevel.Warning);
        Assert.Equal(4, warnings.Count);
        Assert.All(warnings.Skip(2), line => Assert.Contains("8 failed attempt", line));
        Assert.Empty(log.Messages(LogLevel.Information));

        fault.Failing = false;
        for (var i = 0; i < 3; i++) Assert.True(await AcquireAsync(provider));
        Assert.Equal(2, log.Messages(LogLevel.Information).Count);

        // A new outage is reported at once.
        fault.Failing = true;
        await new BlobServiceClient(azurite.ConnectionString).DeleteBlobContainerAsync(name);
        for (var i = 0; i < 8; i++) Assert.False(await AcquireAsync(provider));
        Assert.Equal(6, log.Messages(LogLevel.Warning).Count);
    }

    [Fact]
    public async Task ACreateRefusedForAContainerThatExists_IsLoggedOnce_AndTheLeaseIsHeld()
    {
        var name = $"lease{Guid.NewGuid():N}";
        await new BlobServiceClient(azurite.ConnectionString).CreateBlobContainerAsync(name);
        var log = new MessageLog<BlobLeaseProvider>();
        var clock = new ManualClock();
        var fault = new PollFault();
        var provider = LeaseProvider(name, fault, log, clock);

        for (var minute = 0; minute < 3; minute++)
        {
            for (var i = 0; i < 4; i++) Assert.True(await AcquireAsync(provider));
            clock.Advance(TimeSpan.FromSeconds(61));
        }

        Assert.Single(log.Messages(LogLevel.Warning));
        Assert.Equal(1, fault.Refused);
    }
}
