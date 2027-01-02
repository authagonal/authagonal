using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Services;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// The grace-window retry cannot resurrect a refresh grant that was consumed or revoked underneath it.
/// </summary>
/// <remarks>
/// <c>ReissueFromSuccessorAsync</c> reads the successor grant, guarded on <c>!ConsumedAt.HasValue</c>, appends
/// the access-token jti it just minted, and persisted with <c>StoreAsync</c> — an unconditional full-row
/// upsert on every provider. The instance written carries <c>ConsumedAt = null</c>, and on DynamoDB and SQL the
/// write also DROPS the top-level <c>consumedAt</c> guard attribute that <c>TryMarkConsumedAsync</c> conditions
/// on.
/// <para>
/// So any consume or delete landing between the read and the write was silently undone: a revoked grant came
/// back, and rotation-replay detection stopped seeing the marker it depends on. This is the
/// read-modify-blind-write shape already eliminated for the device-poll timestamp, for
/// <c>RecordSuccessfulLoginAsync</c>, and for the profile-revert compensation.
/// </para>
/// </remarks>
public sealed class GraceWindowConcurrencyTests
{
    private static PersistedGrant Refresh(string key) => new()
    {
        Key = key,
        Type = "refresh_token",
        SubjectId = "user-1",
        ClientId = "client-1",
        Data = """{"scopes":["openid"]}""",
        CreatedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
    };

    /// <summary>A consumed grant does not come back to life.</summary>
    [Fact]
    public async Task AConsumedGrantIsNotResurrected()
    {
        var store = new InMemoryGrantStore();
        await store.StoreAsync(Refresh("rt-1"));

        // The legitimate client's next rotation consumes it.
        var consuming = Refresh("rt-1");
        consuming.Data = """{"scopes":["openid"],"successorKey":"rt-2"}""";
        Assert.True(await store.TryMarkConsumedAsync(consuming));

        // The grace-window retry, working from its earlier read, tries to amend the same row.
        var amended = Refresh("rt-1");
        amended.Data = """{"scopes":["openid"],"accessTokens":[{"jti":"at-9"}]}""";

        Assert.False(await store.TryUpdateDataIfUnconsumedAsync(amended));

        // The consumed marker survives — it is what replay detection reads.
        var stored = await store.GetAsync("rt-1");
        Assert.NotNull(stored!.ConsumedAt);
        Assert.Contains("successorKey", stored.Data);
        Assert.DoesNotContain("at-9", stored.Data);
    }

    /// <summary>A revoked (deleted) grant is not recreated.</summary>
    /// <remarks>
    /// The upsert would have re-inserted the row, so a logout or an admin revocation racing a retry left a
    /// live refresh grant behind for a session that had been ended.
    /// </remarks>
    [Fact]
    public async Task ARevokedGrantIsNotRecreated()
    {
        var store = new InMemoryGrantStore();
        await store.StoreAsync(Refresh("rt-3"));

        await store.RemoveAsync("rt-3");

        Assert.False(await store.TryUpdateDataIfUnconsumedAsync(Refresh("rt-3")));
        Assert.Null(await store.GetAsync("rt-3"));
    }

    /// <summary>The control: a live, un-consumed grant is amended.</summary>
    /// <remarks>
    /// Without this, a primitive that refused everything would satisfy both tests above — and the append is
    /// what lets revoking a refresh token reach the access token issued on a retry, which the grace path's own
    /// comment says is the point of the write.
    /// </remarks>
    [Fact]
    public async Task ALiveGrantIsAmended()
    {
        var store = new InMemoryGrantStore();
        await store.StoreAsync(Refresh("rt-4"));

        var amended = Refresh("rt-4");
        amended.Data = """{"scopes":["openid"],"accessTokens":[{"jti":"at-7"}]}""";

        Assert.True(await store.TryUpdateDataIfUnconsumedAsync(amended));

        var stored = await store.GetAsync("rt-4");
        Assert.Contains("at-7", stored!.Data);
        Assert.Null(stored.ConsumedAt);
    }

    /// <summary>
    /// A concurrent consume and a concurrent amend cannot both win.
    /// </summary>
    /// <remarks>
    /// The property the durable stores get from an ETag / condition expression, asserted here against the
    /// double so the contract is stated somewhere a change to any provider has to keep.
    /// </remarks>
    [Fact]
    public async Task AConsumeAndAnAmendCannotBothWin()
    {
        var store = new InMemoryGrantStore();
        await store.StoreAsync(Refresh("rt-5"));

        var consume = Task.Run(() => store.TryMarkConsumedAsync(Refresh("rt-5")));
        var amend = Task.Run(() => store.TryUpdateDataIfUnconsumedAsync(Refresh("rt-5")));

        var results = await Task.WhenAll(consume, amend);

        // The consume always eventually wins or loses cleanly; what must never happen is the amend
        // succeeding AFTER a consume, because that is what cleared the marker.
        var stored = await store.GetAsync("rt-5");
        if (results[0])
            Assert.NotNull(stored!.ConsumedAt);
    }

    /// <summary>Two retries of one rotated token at once are both served, and both are tracked.</summary>
    /// <remarks>
    /// The one that records its access token second finds the successor changed since it read it. That is not
    /// the successor being consumed or revoked, so it must not reach replay handling, which would end every
    /// session the user has at the client.
    /// </remarks>
    [Fact]
    public async Task TwoGraceRetriesAtOnce_BothSucceedAndNoSessionIsEnded()
    {
        await using var chain = await RotatedChain.CreateAsync();
        TokenResponse? inside = null;
        chain.Grants.AfterNextRead(chain.Successor, async () => inside = await chain.RefreshAsync(chain.Rotated));

        var outside = await chain.RefreshAsync(chain.Rotated);

        Assert.Equal(chain.Successor, inside!.RefreshToken);
        Assert.Equal(chain.Successor, outside.RefreshToken);
        var tracked = await ReusedRefreshTokenWriteTests.TrackedJtisAsync(chain.Factory.GrantStore, chain.Successor);
        Assert.Contains(ReusedRefreshTokenWriteTests.Jti(inside.AccessToken), tracked);
        Assert.Contains(ReusedRefreshTokenWriteTests.Jti(outside.AccessToken), tracked);
        await chain.RefreshAsync(chain.Successor);
        await chain.RefreshAsync(chain.OtherSession);
    }

    /// <summary>
    /// A successor consumed or removed while the retry is being served still refuses it, as replay.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASuccessorEndedDuringAGraceRetry_IsRefused(bool removed)
    {
        await using var chain = await RotatedChain.CreateAsync();
        chain.Grants.AfterNextRead(chain.Successor, () => removed
            ? chain.Factory.GrantStore.RemoveAsync(chain.Successor)
            : chain.Factory.GrantStore.ConsumeAsync(chain.Successor));

        var refused = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => chain.RefreshAsync(chain.Rotated));

        Assert.Contains("replay detected", refused.Message);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => chain.RefreshAsync(chain.OtherSession));
    }

    /// <summary>
    /// A write the store keeps reporting lost on a live successor fails the retry, and ends nothing.
    /// </summary>
    /// <remarks>
    /// The retry is not served, since its access token is recorded on no grant and revocation could not reach
    /// it. It is not replay either: the successor is neither consumed nor removed.
    /// </remarks>
    [Fact]
    public async Task WhenTheConditionalWriteKeepsLosingTheRetryFailsWithoutEndingSessions()
    {
        await using var chain = await RotatedChain.CreateAsync();
        chain.Grants.ConditionalUpdatesToLose = int.MaxValue;

        await Assert.ThrowsAnyAsync<TimeoutException>(() => chain.RefreshAsync(chain.Rotated));

        chain.Grants.ConditionalUpdatesToLose = 0;
        await chain.RefreshAsync(chain.Successor);
        await chain.RefreshAsync(chain.OtherSession);
    }

    /// <summary>
    /// A sign-in-rule refusal on a grace-window retry refuses the retry and revokes nothing: the grant family
    /// survives and refreshes again once the rule is put back (D-6, AC-13).
    /// </summary>
    [Fact]
    public async Task ARuleRefusalOnAGraceRetryRefusesItWithoutRevokingTheFamily()
    {
        await using var factory = new AuthagonalTestFactory
        {
            ConfigureAuthOptions = o => o.RefreshTokenReuseGraceSeconds = 30,
        };
        await factory.SeedTestDataAsync();
        var user = await factory.SeedTestUserAsync("alice@acme.test");

        var organization = new Organization
        {
            Id = "org-acme",
            Slug = "org-acme",
            DisplayName = "Acme",
            Domains = [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
            SignInRules = new OrganizationSignInRules { Methods = ["password"], TenantPins = [], HostedDomainPins = [] },
        };
        await factory.OrganizationStore.UpsertAsync(organization);

        using var scope = factory.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<IProtocolTokenService>();
        var resolver = scope.ServiceProvider.GetRequiredService<UserStoreOidcSubjectResolver>();
        var rules = scope.ServiceProvider.GetRequiredService<SignInRuleService>();
        var client = (await factory.Services.GetRequiredService<IClientStore>()
            .GetAsync(AuthagonalTestFactory.TestClientId))!;
        var subject = await resolver.BuildSubjectAsync(user, client);

        var handle = await tokens.CreateRefreshTokenAsync(subject, client, ["openid", "offline_access"]);
        var first = await tokens.HandleRefreshTokenAsync(handle, AuthagonalTestFactory.TestClientId);
        Assert.NotNull(first.RefreshToken);

        // The rule no longer leaves password out.
        organization.SignInRules = new OrganizationSignInRules { Methods = ["some-connection"], TenantPins = [], HostedDomainPins = [] };
        await factory.OrganizationStore.UpsertAsync(organization);
        rules.Invalidate();
        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => tokens.HandleRefreshTokenAsync(handle, AuthagonalTestFactory.TestClientId));

        // Nothing was revoked: the successor is still live, and with the rule back it refreshes again.
        organization.SignInRules = new OrganizationSignInRules { Methods = ["password"], TenantPins = [], HostedDomainPins = [] };
        await factory.OrganizationStore.UpsertAsync(organization);
        rules.Invalidate();
        var next = await tokens.HandleRefreshTokenAsync(first.RefreshToken!, AuthagonalTestFactory.TestClientId);
        Assert.NotNull(next.RefreshToken);
    }

    /// <summary>
    /// A rejection that is not a sign-in rule's (a deactivated account here) falls through to replay handling on
    /// a grace-window retry, as in v0.32.0: the family and its access tokens are revoked.
    /// </summary>
    [Fact]
    public async Task ADeactivatedUsersGraceRetryRevokesTheFamilyAndItsAccessTokens()
    {
        await using var factory = new AuthagonalTestFactory
        {
            ConfigureAuthOptions = o => o.RefreshTokenReuseGraceSeconds = 30,
        };
        await factory.SeedTestDataAsync();
        var user = await factory.SeedTestUserAsync();

        using var scope = factory.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<IProtocolTokenService>();
        var resolver = scope.ServiceProvider.GetRequiredService<UserStoreOidcSubjectResolver>();
        var users = scope.ServiceProvider.GetRequiredService<IUserStore>();
        var client = (await factory.Services.GetRequiredService<IClientStore>()
            .GetAsync(AuthagonalTestFactory.TestClientId))!;
        var subject = await resolver.BuildSubjectAsync(user, client);

        var handle = await tokens.CreateRefreshTokenAsync(subject, client, ["openid", "offline_access"]);
        var first = await tokens.HandleRefreshTokenAsync(handle, AuthagonalTestFactory.TestClientId);
        var jti = new JsonWebToken(first.AccessToken).Id;
        Assert.False(await factory.RevokedTokenStore.IsRevokedAsync(jti));

        user.IsActive = false;
        await users.UpdateAsync(user);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => tokens.HandleRefreshTokenAsync(handle, AuthagonalTestFactory.TestClientId));

        Assert.True(await factory.RevokedTokenStore.IsRevokedAsync(jti));

        // The successor is gone too: reactivating the account does not bring the family back.
        user.IsActive = true;
        await users.UpdateAsync(user);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => tokens.HandleRefreshTokenAsync(first.RefreshToken!, AuthagonalTestFactory.TestClientId));
    }

    /// <summary>
    /// A retry whose grant is left no scope the subject's roles allow is refused as an ordinary refresh of it would
    /// be, and ends nothing.
    /// </summary>
    [Fact]
    public async Task AGraceRetryLeftNoScopeByTheRoleGate_IsRefused_AndEndsNothing()
    {
        await using var factory = new AuthagonalTestFactory
        {
            ConfigureAuthOptions = o => o.RefreshTokenReuseGraceSeconds = 30,
        };
        await factory.SeedTestDataAsync();
        var user = await factory.SeedTestUserAsync();
        user.Roles = ["staff"];
        await factory.UserStore.UpdateAsync(user);
        await factory.ScopeStore.CreateAsync(new Scope { Name = "staff-admin", AllowedRoles = ["staff"] });
        var client = (await factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.AllowedScopes.Add("staff-admin");
        await factory.ClientStore.UpsertAsync(client);

        using var scope = factory.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<IProtocolTokenService>();
        var resolver = scope.ServiceProvider.GetRequiredService<UserStoreOidcSubjectResolver>();
        var subject = await resolver.BuildSubjectAsync(user, client);

        var handle = await tokens.CreateRefreshTokenAsync(subject, client, ["staff-admin"]);
        var otherSignIn = await tokens.CreateRefreshTokenAsync(subject, client, ["staff-admin"]);
        var first = await tokens.HandleRefreshTokenAsync(handle, AuthagonalTestFactory.TestClientId);

        user.Roles = [];
        await factory.UserStore.UpdateAsync(user);
        var refused = await Assert.ThrowsAsync<TokenRefusedException>(
            () => tokens.HandleRefreshTokenAsync(handle, AuthagonalTestFactory.TestClientId));

        Assert.Equal("The subject is no longer entitled to any of this grant's scopes", refused.Message);

        // Nothing was revoked: with the role back, both the retried chain and the other sign-in refresh.
        user.Roles = ["staff"];
        await factory.UserStore.UpdateAsync(user);
        await tokens.HandleRefreshTokenAsync(first.RefreshToken!, AuthagonalTestFactory.TestClientId);
        await tokens.HandleRefreshTokenAsync(otherSignIn, AuthagonalTestFactory.TestClientId);
    }

    [Fact]
    public async Task ARetryWhoseSuccessorNoLongerDeserialisesWhenReadAgain_IsRefused()
    {
        await using var chain = await RotatedChain.CreateAsync();
        chain.Grants.ConditionalUpdatesToLose = 1;
        chain.Grants.WhenWriteLost = () => chain.Grants.SpoilDataAsync(chain.Successor);

        var refused = await Assert.ThrowsAsync<TokenRefusedException>(() => chain.RefreshAsync(chain.Rotated));

        Assert.Equal("Failed to deserialize successor refresh token data", refused.Message);
    }

    /// <summary>
    /// One refresh token rotated once with the grace window on, beside a second session of the same user.
    /// </summary>
    /// <remarks>
    /// Driven through <c>IProtocolTokenService</c> rather than over HTTP, as the sibling grace-window tests
    /// are: the grace window has to be turned on (<c>AuthOptions.RefreshTokenReuseGraceSeconds</c> defaults to
    /// 0), and a test through /connect/token that leaves it off never enters the grace path at all.
    /// </remarks>
    private sealed class RotatedChain : IAsyncDisposable
    {
        private IServiceScope _scope = null!;

        public AuthagonalTestFactory Factory { get; private set; } = null!;
        public InterleavingGrantStore Grants { get; private set; } = null!;
        public string Rotated { get; private set; } = null!;
        public string Successor { get; private set; } = null!;
        public string OtherSession { get; private set; } = null!;

        public static async Task<RotatedChain> CreateAsync()
        {
            var chain = new RotatedChain();
            chain.Factory = new AuthagonalTestFactory
            {
                ConfigureAuthOptions = o => o.RefreshTokenReuseGraceSeconds = 30,
                GrantStoreDecorator = inner => chain.Grants = new InterleavingGrantStore(inner),
            };
            await chain.Factory.SeedTestDataAsync();
            var user = await chain.Factory.SeedTestUserAsync();

            chain._scope = chain.Factory.Services.CreateScope();
            var resolver = chain._scope.ServiceProvider.GetRequiredService<UserStoreOidcSubjectResolver>();
            var client = (await chain.Factory.Services.GetRequiredService<IClientStore>()
                .GetAsync(AuthagonalTestFactory.TestClientId))!;
            var subject = await resolver.BuildSubjectAsync(user, client);

            chain.Rotated = await chain.Tokens.CreateRefreshTokenAsync(subject, client, ["openid", "offline_access"]);
            chain.OtherSession = await chain.Tokens.CreateRefreshTokenAsync(subject, client, ["openid", "offline_access"]);
            chain.Successor = (await chain.RefreshAsync(chain.Rotated)).RefreshToken!;
            return chain;
        }

        private IProtocolTokenService Tokens => _scope.ServiceProvider.GetRequiredService<IProtocolTokenService>();

        public Task<TokenResponse> RefreshAsync(string refreshToken) =>
            Tokens.HandleRefreshTokenAsync(refreshToken, AuthagonalTestFactory.TestClientId);

        public async ValueTask DisposeAsync()
        {
            _scope.Dispose();
            await Factory.DisposeAsync();
        }
    }

    /// <summary>An empty handle is refused, as every other write on this store refuses it.</summary>
    /// <remarks>
    /// Grants read back from storage carry no Key, so re-storing one without setting it lands in the
    /// SHA-256("") partition on the real stores. The double throws to make that impossible to miss, and this
    /// primitive has to throw for the same reason.
    /// </remarks>
    [Fact]
    public async Task AnEmptyHandleIsRefused()
    {
        var store = new InMemoryGrantStore();
        var keyless = Refresh("rt-6");
        keyless.Key = "";

        await Assert.ThrowsAsync<ArgumentException>(() => store.TryUpdateDataIfUnconsumedAsync(keyless));
    }
}
