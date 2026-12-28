using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>The re-check of verified domains, where something goes wrong around it.</summary>
public sealed class OrganizationRecheckFollowUpTests
{
    private const string Domain = "acme.com";

    [Fact]
    public async Task CancellingALookup_ThrowsAsACancellation()
    {
        await using var server = new DnsTxtResolverOutcomeTests.FakeNameServer(null, [], []);
        var resolver = DnsTxtResolverOutcomeTests.Resolver(server);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolver.ResolveTxtAsync("name.test", stop.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhereTheStoreCannotSayWhetherTheCheckWasWritten_TheLogDoesNotSayItWasNot(bool throws)
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(new Organization
        {
            Id = "org-a", Slug = "org-a", DisplayName = "Acme",
            Domains = [new() { Domain = Domain, VerificationToken = "tok", VerifiedAt = DateTimeOffset.UtcNow.AddDays(-30) }],
        });
        var log = new Lines();
        var operations = new OrganizationOperations(
            new UnreadableAfterTheWrite(inner, throws), new WritableOrganizationMembershipStore(), new InMemoryUserStore(),
            new RecordingAuditLogger(), new FakeTxtResolver(), log);

        var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(1, result.Failed);
        var warning = Assert.Single(log.Warnings);
        Assert.Contains("may have been recorded", warning);
        Assert.DoesNotContain("the domain is unchanged", warning);
    }

    [Fact]
    public async Task ALapseIsInForceOnThisNodeAtOnce()
    {
        await using var factory = new AuthagonalTestFactory();
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var now = DateTimeOffset.UtcNow;
        await factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = "org-acme", Slug = "acme", DisplayName = "Acme", CreatedAt = now,
            Domains =
            [
                new()
                {
                    Domain = Domain, VerificationToken = "tok", CreatedAt = now.AddDays(-60), VerifiedAt = now.AddDays(-60),
                    FirstMissedAt = now.AddDays(-8), LastMissedAt = now.AddDays(-2), MissedChecks = 5,
                },
            ],
        });
        var (_, token) = await factory.SeedScimClientAsync("directory-acme", "org-acme", organizationScoped: true);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // Takes the snapshot that would go on saying the domain admits.
        var before = await client.PostAsJsonAsync("/scim/v2/Users", new { userName = "one@" + Domain });
        Assert.Equal(HttpStatusCode.Created, before.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var run = await scope.ServiceProvider.GetRequiredService<OrganizationOperations>()
                .RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);
            Assert.Equal(1, run.Lapsed);
        }

        var after = await client.PostAsJsonAsync("/scim/v2/Users", new { userName = "two@" + Domain });
        Assert.Equal(HttpStatusCode.BadRequest, after.StatusCode);
    }

    // A claim recorded as proven with no token, then withdrawn because another organisation proved the domain.
    [Fact]
    public async Task AWithdrawnClaimCanStillBeProvenByDns()
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(new Organization
        {
            Id = "org-a", Slug = "org-a", DisplayName = "Acme",
            Domains = [new() { Domain = Domain, VerificationToken = "tok" }],
        });
        var store = new RivalProvesItMeanwhile(inner);
        var operations = new OrganizationOperations(
            store, new WritableOrganizationMembershipStore(), new InMemoryUserStore(),
            new RecordingAuditLogger(), new FakeTxtResolver(), new Lines());

        var result = await operations.AddDomainAsync("org-a", Domain, "admin", default, verified: true);

        Assert.False(result.Succeeded);
        var claim = (await inner.GetAsync("org-a"))!.Domains.Single();
        Assert.Null(claim.VerifiedAt);
        Assert.NotEmpty(claim.VerificationToken);
    }

    private sealed class Lines : ILogger<OrganizationOperations>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    /// <summary>A store that takes the re-check's write, then answers false or throws, and cannot be read after.</summary>
    private sealed class UnreadableAfterTheWrite(IOrganizationStore inner, bool throws) : IOrganizationStore
    {
        private bool _down;

        public async Task<bool> TryUpdateAsync(
            string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
        {
            await inner.TryUpdateAsync(organizationId, change, ct);
            _down = true;
            return throws ? throw new TimeoutException("write") : false;
        }

        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            _down ? throw new TimeoutException("read") : inner.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            inner.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) =>
            inner.UpsertAsync(organization, ct);

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, ct);
    }

    private sealed class RivalProvesItMeanwhile(IOrganizationStore inner) : IOrganizationStore
    {
        private bool _done;

        public async Task UpsertAsync(Organization organization, CancellationToken ct = default)
        {
            await inner.UpsertAsync(organization, ct);
            if (_done) return;
            _done = true;
            await inner.UpsertAsync(new Organization
            {
                Id = "org-b", Slug = "org-b", DisplayName = "Beta",
                Domains = [new() { Domain = Domain, VerificationToken = "", VerifiedAt = DateTimeOffset.UtcNow }],
            }, ct);
        }

        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            inner.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, ct);
    }
}

[Collection("Azurite")]
public sealed class AzureOrganizationUnreadableRowTests(AzuriteFixture azurite)
{
    [Theory]
    [InlineData("CreatedAt", 5)]
    [InlineData("CreatedAt", true)]
    [InlineData("UpdatedAt", 2.5)]
    public async Task ARowWithANumberOrABooleanForADate_IsLeftOutOfAPage(string column, object value)
    {
        var prefix = $"ur{Guid.NewGuid():N}"[..16];
        var table = AzureStores.Table(azurite.ConnectionString, prefix + "Orgs");
        var logs = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        var store = new TableOrganizationStore(
            table, AzureStores.Table(azurite.ConnectionString, prefix + "Slugs"), EnvPartitioner.Live,
            logger: factory.CreateLogger<TableOrganizationStore>());
        foreach (var id in new[] { "org-a", "org-b", "org-c" })
            await store.UpsertAsync(new Organization { Id = id, Slug = id, DisplayName = id, CreatedAt = DateTimeOffset.UtcNow });
        await table.UpdateEntityAsync(
            new TableEntity("org", "org-b") { [column] = value }, Azure.ETag.All, TableUpdateMode.Merge);

        var page = await store.ListPageAsync(null, 10);

        Assert.Equal(["org-a", "org-c"], page.Items.Select(o => o.Id));
        Assert.Contains(logs.Messages, m => m.Contains("org-b"));
    }

    [Fact]
    public async Task TheRegisteredStore_LogsARowItLeavesOut()
    {
        var services = new ServiceCollection();
        var logs = new RecordingLoggerProvider();
        services.AddLogging(b => b.AddProvider(logs));
        Authagonal.AzureProvider.ServiceCollectionExtensions.AddTableStorage(services, azurite.ConnectionString);
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IOrganizationStore>();
        var table = AzureStores.Table(azurite.ConnectionString, "Organizations");
        var id = "org-unreadable-" + Guid.NewGuid().ToString("N");
        await table.AddEntityAsync(new TableEntity("org", id)
        {
            ["Slug"] = id, ["DisplayName"] = id, ["DomainsJson"] = "{",
        });
        try
        {
            await store.ListPageAsync(null, 200);

            Assert.Contains(logs.Messages, m => m.Contains(id));
        }
        finally
        {
            await table.DeleteEntityAsync("org", id);
        }
    }
}

[Collection("Dynamo")]
public sealed class DynamoOrganizationUnreadableRowTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task TheRegisteredStore_LogsARowItLeavesOut()
    {
        IAmazonDynamoDB db = dynamo.CreateClient();
        await DynamoTableProvisioner.EnsureTableAsync(db, "Organizations");
        var services = new ServiceCollection();
        var logs = new RecordingLoggerProvider();
        services.AddLogging(b => b.AddProvider(logs));
        Authagonal.AwsProvider.ServiceCollectionExtensions.AddDynamoStorage(services, db);
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IOrganizationStore>();
        var id = "org-unreadable-" + Guid.NewGuid().ToString("N");
        var key = new Dictionary<string, AttributeValue> { ["pk"] = new() { S = "org" }, ["sk"] = new() { S = id } };
        await db.PutItemAsync("Organizations", new(key) { ["data"] = new() { S = "{" } });
        try
        {
            await store.ListPageAsync(null, 200);

            Assert.Contains(logs.Messages, m => m.Contains(id));
        }
        finally
        {
            await db.DeleteItemAsync("Organizations", key);
        }
    }
}
