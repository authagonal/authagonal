using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Tests;

/// <summary>
/// The reads that working out a member's group roles depends on are made straight after the writes they have to
/// see, so DynamoDB is asked for them strongly consistently. DynamoDB Local answers every read that way, so
/// this reads what is asked for; nothing is sent.
/// </summary>
public sealed class DynamoGroupRoleReadTests
{
    private sealed class Asked(AmazonWebServiceRequest request) : Exception
    {
        public AmazonWebServiceRequest Request { get; } = request;
    }

    private static readonly EnvPartitioner Env = EnvPartitioner.Live;

    private static AmazonDynamoDBClient Client()
    {
        var client = new AmazonDynamoDBClient(
            new BasicAWSCredentials("local", "local"), new AmazonDynamoDBConfig { ServiceURL = "http://localhost:1" });
        client.BeforeRequestEvent += (_, e) => throw new Asked(((WebServiceRequestEventArgs)e).Request);
        return client;
    }

    private static async Task<bool?> ConsistentAsync(Func<IAmazonDynamoDB, Task> read)
    {
        using var client = Client();
        return (await Assert.ThrowsAsync<Asked>(() => read(client))).Request switch
        {
            GetItemRequest get => get.ConsistentRead,
            QueryRequest query => query.ConsistentRead,
            ScanRequest scan => scan.ConsistentRead,
            var other => throw new InvalidOperationException(other.GetType().Name),
        };
    }

    private static DynamoOrganizationMembershipStore Members(IAmazonDynamoDB db) =>
        new(new DynamoTable(db, "m"), new DynamoTable(db, "u"), Env);

    private static DynamoScimGroupStore Groups(IAmazonDynamoDB db) =>
        new(new DynamoTable(db, "g"), new DynamoTable(db, "e"), Env);

    [Fact]
    public async Task AMembership_IsReadConsistently_AloneAndByOrganisation()
    {
        Assert.True(await ConsistentAsync(db => Members(db).GetAsync("o", "u")));
        Assert.True(await ConsistentAsync(db => Members(db).ListByOrganizationAsync("o")));
    }

    /// <summary>A failed SCIM create deletes the account only if this list is empty, so it must hold the newest row.</summary>
    [Fact]
    public async Task AUsersMemberships_AreListedConsistently() =>
        Assert.True(await ConsistentAsync(db => Members(db).ListByUserAsync("u")));

    [Fact]
    public async Task Groups_AreReadConsistently()
    {
        Assert.True(await ConsistentAsync(db => Groups(db).GetGroupsByUserIdAsync("u")));
        Assert.True(await ConsistentAsync(db => Groups(db).ListAsync("organization:o", 1, 10)));
    }

    /// <summary>The sign-in rules are rebuilt from this list straight after a rule is saved.</summary>
    [Fact]
    public async Task Organisations_AreListedConsistently() =>
        Assert.True(await ConsistentAsync(async db =>
        {
            var organizations = new DynamoOrganizationStore(new DynamoTable(db, "o"), new DynamoTable(db, "s"), Env);
            await organizations.ListAsync();
        }));
}
