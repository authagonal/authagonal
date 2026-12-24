using System.Net;
using System.Security.Claims;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Server;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Authagonal.Tests;

/// <summary>
/// The SAML request/replay rows and the server-side session rows are collected once their expiry has passed,
/// on a host built through the real registration on the Azure Table backend.
/// </summary>
[Collection("Azurite")]
public sealed class ExpirySweepCoverageTests(AzuriteFixture azurite)
{
    private const string Issuer = "https://sweep.test";

    private sealed class MetadataHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SamlTestHelper.BuildIdpMetadata()),
            });
    }

    /// <summary>An upstream IdP that rotates its refresh tokens: only the current one is still redeemable.</summary>
    private sealed class RotatingUpstream : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (status, body) = request.Method == HttpMethod.Get
                ? (HttpStatusCode.OK, """{"issuer":"https://up.test","authorization_endpoint":"https://up.test/authorize","token_endpoint":"https://up.test/token","jwks_uri":"https://up.test/jwks","keys":[]}""")
                : (await request.Content!.ReadAsStringAsync(ct)).Contains("refresh_token=rt-current")
                    ? (HttpStatusCode.OK, """{"access_token":"a","refresh_token":"rt-next"}""")
                    : (HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    private async Task<WebApplication> StartHostAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["Storage:ConnectionString"] = azurite.ConnectionString;
        builder.Configuration["Issuer"] = Issuer;
        builder.Configuration["Oidc:Issuer"] = Issuer;
        builder.Configuration["Auth:AllowInsecureHttp"] = "true";
        builder.Configuration["Authentication:AllowInsecureCookie"] = "true";
        builder.Services.AddAuthagonal(builder.Configuration);
        builder.Services.AddAuthagonalServerSideSessions(builder.Configuration);
        builder.Services.AddHttpClient("SamlMetadata")
            .ConfigurePrimaryHttpMessageHandler(() => new MetadataHandler());
        builder.Services.AddHttpClient("OidcDiscovery")
            .ConfigurePrimaryHttpMessageHandler(() => new RotatingUpstream());

        var app = builder.Build();
        app.UseAuthagonal();
        app.MapAuthagonalEndpoints();
        await app.StartAsync();
        return app;
    }

    private static async Task SweepAsync(WebApplication app)
    {
        foreach (var sweep in app.Services.GetServices<IHostedService>().OfType<TableExpirySweepService>())
            await sweep.SweepOnceAsync(CancellationToken.None);
    }

    private TableClient Table(string name) => new TableServiceClient(azurite.ConnectionString).GetTableClient(name);

    private static async Task<List<TableEntity>> RowsAsync(TableClient table, string filter)
    {
        var rows = new List<TableEntity>();
        await foreach (var row in table.QueryAsync<TableEntity>(filter: filter))
            rows.Add(row);
        return rows;
    }

    private static Task AgeAsync(TableClient table, TableEntity row, params string[] properties)
    {
        foreach (var property in properties)
            if (row.ContainsKey(property))
                row[property] = DateTimeOffset.UtcNow.AddDays(-2);
        return table.UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace);
    }

    private static async Task<bool> ExistsAsync(TableClient table, TableEntity row) =>
        (await table.GetEntityIfExistsAsync<TableEntity>(row.PartitionKey, row.RowKey)).HasValue;

    [Fact]
    public async Task SamlLoginRequestRows_AreSweptOnceExpired_AndLiveOnesKept()
    {
        await using var app = await StartHostAsync();
        var client = app.GetTestClient();

        var connectionId = $"sweep-{Guid.NewGuid():N}";
        await app.Services.GetRequiredService<ISamlProviderStore>().UpsertAsync(new SamlProviderConfig
        {
            ConnectionId = connectionId,
            ConnectionName = "Sweep IdP",
            EntityId = "https://idp.test",
            MetadataLocation = "https://idp.test/metadata",
        });

        var table = Table("SamlReplayCache");
        var filter = $"ConnectionId eq '{connectionId}'";

        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync($"/saml/{connectionId}/login")).StatusCode);
        var expired = Assert.Single(await RowsAsync(table, filter));
        await AgeAsync(table, expired, "CreatedAt", "ExpiresAt");

        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync($"/saml/{connectionId}/login")).StatusCode);
        var live = (await RowsAsync(table, filter)).Single(r => r.PartitionKey != expired.PartitionKey);

        // Control: a table the sweep already covers, through the same calls.
        var challenges = Table("MfaChallenges");
        var challenge = new TableEntity($"sweep-{Guid.NewGuid():N}", "challenge")
        {
            ["ExpiresAt"] = DateTimeOffset.UtcNow.AddDays(-2),
        };
        await challenges.AddEntityAsync(challenge);

        await SweepAsync(app);

        Assert.False(await ExistsAsync(challenges, challenge), "control: the expired MFA challenge row is swept");
        Assert.True(await ExistsAsync(table, live), "a request row still in its lifetime is kept");
        Assert.False(await ExistsAsync(table, expired), "the expired SAML request row is still in the table");
    }

    [Fact]
    public async Task SamlReplayIds_AreSweptOnlyOnceTheirRetentionHasPassed()
    {
        await using var app = await StartHostAsync();
        var cache = app.Services.GetRequiredService<ISamlReplayCache>();
        var table = Table("SamlReplayCache");

        var expiredId = $"a-{Guid.NewGuid():N}";
        var liveId = $"a-{Guid.NewGuid():N}";
        Assert.True(await cache.CheckAndStoreAssertionIdAsync(expiredId, DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.True(await cache.CheckAndStoreAssertionIdAsync(liveId, DateTimeOffset.UtcNow.AddHours(6)));

        var expired = (await table.GetEntityAsync<TableEntity>(expiredId, "assertion")).Value;
        await AgeAsync(table, expired, "CreatedAt", "ExpiresAt");

        // Recorded long ago but still inside its retention: age alone must not remove it.
        var live = (await table.GetEntityAsync<TableEntity>(liveId, "assertion")).Value;
        await AgeAsync(table, live, "CreatedAt");

        // A row written before the expiry was recorded states no retention, so it is left alone.
        var unstated = new TableEntity($"a-{Guid.NewGuid():N}", "assertion")
        {
            ["CreatedAt"] = DateTimeOffset.UtcNow.AddDays(-30),
        };
        await table.AddEntityAsync(unstated);

        await SweepAsync(app);

        Assert.True(await ExistsAsync(table, live), "an id still inside its retention is kept");
        Assert.False(await cache.CheckAndStoreAssertionIdAsync(liveId), "and is still recognised");
        Assert.True(await ExistsAsync(table, unstated), "a row with no stated expiry is kept");
        Assert.False(await ExistsAsync(table, expired), "the expired replay id is still in the table");
    }

    [Fact]
    public async Task ExpiredSessionRows_AreSwept_AndLiveOnesKept()
    {
        await using var app = await StartHostAsync();
        var tickets = app.Services.GetRequiredService<ITicketStore>();
        var sessions = Table("Sessions");
        var byUser = Table("SessionsByUser");

        var goneUser = $"sweep-{Guid.NewGuid():N}";
        var liveUser = $"sweep-{Guid.NewGuid():N}";
        var expiredKey = await tickets.StoreAsync(Ticket(goneUser));
        var liveKey = await tickets.StoreAsync(Ticket(liveUser));

        var upstream = app.Services.GetRequiredService<IUpstreamRefreshTokenStore>();
        await upstream.SetAsync(goneUser, "conn", "sid", "upstream-gone", DateTimeOffset.UtcNow.AddDays(7));
        await upstream.SetAsync(liveUser, "conn", "sid", "upstream-live", DateTimeOffset.UtcNow.AddDays(7));

        var expired = (await RowsAsync(sessions, $"RowKey eq '{expiredKey}'")).Single();
        var expiredIndex = (await RowsAsync(byUser, $"RowKey eq '{expiredKey}'")).Single();
        await AgeAsync(sessions, expired, "ExpiresUtc");
        await AgeAsync(byUser, expiredIndex, "ExpiresUtc");

        // An index row whose session row is already gone, and one that lags behind a live session.
        var orphan = new TableEntity(goneUser, Guid.NewGuid().ToString("N"))
        {
            ["ExpiresUtc"] = DateTimeOffset.UtcNow.AddDays(-2),
        };
        await byUser.AddEntityAsync(orphan);
        var liveIndex = (await RowsAsync(byUser, $"RowKey eq '{liveKey}'")).Single();
        await AgeAsync(byUser, liveIndex, "ExpiresUtc");

        await SweepAsync(app);

        Assert.Single(await RowsAsync(sessions, $"RowKey eq '{liveKey}'"));
        Assert.True(await ExistsAsync(byUser, liveIndex), "the index of a live session is kept");
        Assert.False(await ExistsAsync(sessions, expired), "the expired session row is still in the table");
        Assert.False(await ExistsAsync(byUser, expiredIndex), "the expired session's index row is still in the table");
        Assert.False(await ExistsAsync(byUser, orphan), "the orphaned index row is still in the table");
        Assert.Equal("upstream-gone", await upstream.GetAsync(goneUser, "conn", "sid"));
        Assert.Equal("upstream-live", await upstream.GetAsync(liveUser, "conn", "sid"));
    }

    /// <summary>
    /// A refresh token can outlive the web session it came from, and revalidating it still needs the upstream
    /// token last rotated into the shared store, not the older copy pinned on the grant.
    /// </summary>
    [Fact]
    public async Task ARefreshWithRevalidation_StillSucceedsAfterItsSessionIsSwept()
    {
        await using var app = await StartHostAsync();
        var userId = $"sweep-{Guid.NewGuid():N}";
        var connectionId = $"conn-{Guid.NewGuid():N}";
        await app.Services.GetRequiredService<IUserStore>().CreateAsync(new AuthUser
        {
            Id = userId,
            Email = $"{userId}@sweep.test",
            NormalizedEmail = $"{userId}@sweep.test".ToUpperInvariant(),
            EmailConfirmed = true,
            IsActive = true,
        });
        await app.Services.GetRequiredService<IOidcProviderStore>().UpsertAsync(new OidcProviderConfig
        {
            ConnectionId = connectionId,
            ConnectionName = "Sweep upstream",
            MetadataLocation = "https://up.test/.well-known/openid-configuration",
            ClientId = "cid",
            ClientSecret = "csecret",
            RevalidateOnRefresh = true,
        });

        var tickets = app.Services.GetRequiredService<ITicketStore>();
        var sessionKey = await tickets.StoreAsync(Ticket(userId, connectionId));
        var upstream = app.Services.GetRequiredService<IUpstreamRefreshTokenStore>();
        await upstream.SetAsync(userId, connectionId, "sid", "rt-current", DateTimeOffset.UtcNow.AddDays(7));

        var sessions = Table("Sessions");
        var expired = (await RowsAsync(sessions, $"RowKey eq '{sessionKey}'")).Single();
        await AgeAsync(sessions, expired, "ExpiresUtc");
        await SweepAsync(app);
        Assert.False(await ExistsAsync(sessions, expired), "the session row is swept");

        using var scope = app.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IOidcSubjectResolver>().ResolveRefreshAsync(
            new OidcSubject
            {
                SubjectId = userId,
                SessionId = "sid",
                UpstreamConnectionId = connectionId,
                UpstreamRefreshToken = "rt-pinned-earlier",
            },
            new OidcSubjectResolutionContext("client-1", ["openid"], []));

        Assert.IsType<OidcSubjectResult.Allowed>(result);
        Assert.Equal("rt-next", await upstream.GetAsync(userId, connectionId, "sid"));
    }

    private static AuthenticationTicket Ticket(string userId, string connectionId = "conn") =>
        new(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", userId), new Claim("upstream_connection_id", connectionId), new Claim("sid", "sid")],
                "cookie")),
            new AuthenticationProperties
            {
                ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8),
                IssuedUtc = DateTimeOffset.UtcNow,
            },
            CookieAuthenticationDefaults.AuthenticationScheme);
}

/// <summary>The DynamoDB replay table carries a TTL, set no earlier than the row's own expiry.</summary>
[Collection("Dynamo")]
public sealed class DynamoSamlReplayExpiryTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task SamlReplayRows_CarryATtlNoEarlierThanTheirExpiry()
    {
        using var db = dynamo.CreateClient();
        var services = new ServiceCollection();
        services.AddDynamoStorage(db);
        await using var provider = services.BuildServiceProvider();
        var cache = provider.GetRequiredService<ISamlReplayCache>();

        var requestId = $"r-{Guid.NewGuid():N}";
        var assertionId = $"a-{Guid.NewGuid():N}";
        var retainUntil = DateTimeOffset.UtcNow.AddHours(6);
        var before = DateTimeOffset.UtcNow;
        await cache.StoreRequestAsync(requestId, "conn", returnUrl: null);
        Assert.True(await cache.CheckAndStoreAssertionIdAsync(assertionId, retainUntil));

        async Task<long?> TtlAsync(string pk, string sk)
        {
            var item = await db.GetItemAsync(new GetItemRequest
            {
                TableName = "SamlReplayCache",
                Key = new() { ["pk"] = new AttributeValue { S = pk }, ["sk"] = new AttributeValue { S = sk } },
                ConsistentRead = true,
            });
            Assert.NotNull(item.Item);
            return item.Item.TryGetValue("ttl", out var ttl) ? long.Parse(ttl.N) : null;
        }

        var requestTtl = await TtlAsync(requestId, "request");
        Assert.NotNull(requestTtl);
        Assert.True(requestTtl >= before.AddMinutes(10).ToUnixTimeSeconds());
        var assertionTtl = await TtlAsync(assertionId, "assertion");
        Assert.NotNull(assertionTtl);
        Assert.True(assertionTtl >= retainUntil.ToUnixTimeSeconds());

        var description = await db.DescribeTimeToLiveAsync(
            new DescribeTimeToLiveRequest { TableName = "SamlReplayCache" });
        Assert.Equal("ttl", description.TimeToLiveDescription.AttributeName);
    }
}
