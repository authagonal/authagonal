using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>
/// A table has one TTL attribute. One already set to something the stores do not write is left as it is and
/// reported, and so is a table whose setting cannot be read or changed. Each of these has a container of its
/// own because they change a table's settings.
/// </summary>
public sealed class DynamoTtlAttributeTests : IAsyncLifetime
{
    private static readonly string[] Expiring =
    [
        "OidcStateStore", "MfaChallenges", "RevokedTokens", "UpstreamRefreshTokens", "SamlReplayCache",
        "RateLimitCounters",
    ];

    private readonly DynamoFixture dynamo = new();

    public Task InitializeAsync() => dynamo.InitializeAsync();

    public Task DisposeAsync() => dynamo.DisposeAsync();

    /// <summary>Gets between the client and the endpoint, by the name of the operation.</summary>
    private sealed class Intercept(
        string operation,
        Func<HttpRequestMessage, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>> answer)
        : Amazon.Runtime.HttpClientFactory
    {
        public override bool UseSDKHttpClientCaching(Amazon.Runtime.IClientConfig clientConfig) => false;

        public override HttpClient CreateHttpClient(Amazon.Runtime.IClientConfig clientConfig) => new(new Handler(this));

        private sealed class Handler(Intercept owner) : DelegatingHandler(new HttpClientHandler())
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                request.Headers.GetValues("X-Amz-Target").Single().EndsWith("." + owner.Operation, StringComparison.Ordinal)
                    ? owner.Answer(request, () => base.SendAsync(request, ct))
                    : base.SendAsync(request, ct);
        }

        private string Operation => operation;

        private Func<HttpRequestMessage, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>> Answer => answer;
    }

    /// <summary>The refusal DynamoDB gives credentials without the permission.</summary>
    private static Intercept Denying(string operation) => new(operation, (_, _) => Task.FromResult(
        new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                "{\"__type\":\"com.amazon.coral.service#AccessDeniedException\","
                + $"\"Message\":\"not authorized to perform: dynamodb:{operation}\"}}",
                System.Text.Encoding.UTF8, "application/x-amz-json-1.0"),
        }));

    /// <summary>Registers the stores, starts the host's services and returns what was logged by then.</summary>
    private static async Task<IReadOnlyCollection<string>> StartAsync(Amazon.DynamoDBv2.IAmazonDynamoDB db)
    {
        var logs = new RecordingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(logs));

        services.AddDynamoStorage(db);
        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToList();
        Assert.DoesNotContain(logs.Messages, m => m.Contains("time-to-live"));
        foreach (var service in hosted)
            await service.StartAsync(default);

        return logs.Messages.Where(m => m.Contains("time-to-live")).ToList();
    }

    [Theory]
    [InlineData("DescribeTimeToLive")]
    [InlineData("UpdateTimeToLive")]
    public async Task APermissionThatIsMissing_IsWarnedAboutAtStartup(string operation)
    {
        var warnings = await StartAsync(dynamo.CreateClient(Denying(operation)));

        Assert.Equal(Expiring.Length, warnings.Count);
        foreach (var table in Expiring)
        {
            Assert.Contains(
                $"DynamoDB table {table}: time-to-live could not be read or turned on (not authorized to perform: "
                + $"dynamodb:{operation}). It has to be on the attribute '{DynamoTableProvisioner.TtlAttribute}', and "
                + "unless it already is, expired rows are therefore kept.",
                warnings);
        }
    }

    [Fact]
    public async Task AnUpdateLostToAnotherPodStartingAtTheSameTime_IsNotWarnedAbout()
    {
        var other = dynamo.CreateClient();
        var refused = 0;
        // The other pod turns TTL on between this one's read and its update.
        var db = dynamo.CreateClient(new Intercept("UpdateTimeToLive", async (request, send) =>
        {
            await request.Content!.LoadIntoBufferAsync();
            using var body = System.Text.Json.JsonDocument.Parse(await request.Content.ReadAsStringAsync());
            await other.UpdateTimeToLiveAsync(new UpdateTimeToLiveRequest
            {
                TableName = body.RootElement.GetProperty("TableName").GetString(),
                TimeToLiveSpecification = new TimeToLiveSpecification
                {
                    AttributeName = DynamoTableProvisioner.TtlAttribute,
                    Enabled = true,
                },
            });
            var response = await send();
            if (!response.IsSuccessStatusCode) refused++;
            return response;
        }));

        var warnings = await StartAsync(db);

        Assert.Equal(Expiring.Length, refused);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task ARefusedUpdateWhoseSecondReadFails_IsWarnedAbout_AndTheHostStarts()
    {
        var other = dynamo.CreateClient();
        var read = new HashSet<string>();
        var db = dynamo.CreateClient(new Intercept("DescribeTimeToLive", async (request, send) =>
        {
            await request.Content!.LoadIntoBufferAsync();
            using var body = System.Text.Json.JsonDocument.Parse(await request.Content.ReadAsStringAsync());
            var table = body.RootElement.GetProperty("TableName").GetString()!;
            if (!read.Add(table)) throw new HttpRequestException("connection reset");

            var response = await send();
            // Turned on after the first read, so that DynamoDB refuses the update.
            await other.UpdateTimeToLiveAsync(new UpdateTimeToLiveRequest
            {
                TableName = table,
                TimeToLiveSpecification = new TimeToLiveSpecification
                {
                    AttributeName = DynamoTableProvisioner.TtlAttribute,
                    Enabled = true,
                },
            });
            return response;
        }));

        var warnings = await StartAsync(db);

        Assert.Equal(Expiring.Length, warnings.Count);
        Assert.All(warnings, w => Assert.Contains("already enabled", w));
    }

    [Fact]
    public async Task TtlOnAnotherAttribute_IsWarnedAboutAtStartup()
    {
        const string table = "OidcStateStore";
        var db = dynamo.CreateClient();
        await DynamoTableProvisioner.EnsureTableAsync(db, table);
        await db.UpdateTimeToLiveAsync(new UpdateTimeToLiveRequest
        {
            TableName = table,
            TimeToLiveSpecification = new TimeToLiveSpecification { AttributeName = "expiresAt", Enabled = true },
        });
        var logs = new RecordingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(logs));

        services.AddDynamoStorage(db);
        await using var provider = services.BuildServiceProvider();
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StartAsync(default);

        var warning = Assert.Single(logs.Messages, m => m.Contains("expiresAt"));
        Assert.Contains(table, warning);
        Assert.Contains($"'{DynamoTableProvisioner.TtlAttribute}'", warning);
    }
}
