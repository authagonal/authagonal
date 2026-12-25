using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// The externalId binding a SCIM client made goes with the account it names, so that neither a later account
/// of the same id nor a later create with the same externalId finds it.
/// </summary>
public abstract class ExternalIdLifecycleScenarios : IAsyncLifetime
{
    protected const string ScimClient = "scim-client";

    protected abstract Task<IUserStore> StoreAsync();

    public virtual Task InitializeAsync() => Task.CompletedTask;
    public virtual Task DisposeAsync() => Task.CompletedTask;

    protected static AuthUser NewUser(string id, string? externalId = null)
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        return new AuthUser
        {
            Id = id, Email = email, NormalizedEmail = email.ToUpperInvariant(), FirstName = "Ada", LastName = "User",
            ExternalId = externalId, ScimProvisionedByClientId = externalId is null ? null : ScimClient,
            SecurityStamp = "stamp", CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    [Fact]
    public async Task DeletingAUser_RemovesItsExternalIdRow()
    {
        var store = await StoreAsync();
        var id = Guid.NewGuid().ToString("N");
        var externalId = $"ext-{id}";
        await store.CreateAsync(NewUser(id, externalId));
        await store.SetExternalIdAsync(id, ScimClient, externalId);

        await store.DeleteAsync(id);
        // A row left behind would name whoever is next created under the id.
        await store.CreateAsync(NewUser(id));

        Assert.Null(await store.FindByExternalIdAsync(ScimClient, externalId));
    }

    [Fact]
    public async Task AfterAnAdminDelete_AnAccountOfTheSameId_DoesNotHoldTheExternalId()
    {
        await using var factory = new AuthagonalTestFactory { UserStoreOverride = await StoreAsync() };
        using var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var admin = await factory.GetAdminTokenAsync(client);
        var (_, scim) = await factory.SeedScimClientAsync(ScimClient);
        var externalId = $"ext-{Guid.NewGuid():N}";

        var id = await CreateByScimAsync(client, scim, $"{Guid.NewGuid():N}@example.com", externalId);
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(client, admin, HttpMethod.Delete, $"/api/v1/profile/{id}")).StatusCode);
        var recreated = await SendAsync(client, admin, HttpMethod.Post, "/api/v1/profile/", new
        {
            userId = id, email = $"{Guid.NewGuid():N}@example.com", password = "Test1234!",
        });
        Assert.True(recreated.IsSuccessStatusCode, await recreated.Content.ReadAsStringAsync());

        var filtered = await SendAsync(client, scim, HttpMethod.Get, $"/scim/v2/Users?filter=externalId%20eq%20%22{externalId}%22");
        Assert.Equal(0, (await filtered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("totalResults").GetInt32());
        await CreateByScimAsync(client, scim, $"{Guid.NewGuid():N}@example.com", externalId);
    }

    protected static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string token, HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    protected static async Task<string> CreateByScimAsync(
        HttpClient client, string token, string userName, string externalId)
    {
        var response = await SendAsync(client, token, HttpMethod.Post, "/scim/v2/Users", new { userName, externalId });
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    // ── the order a replace or a patch writes in ────────────────────────────────

    private sealed record Host(
        AuthagonalTestFactory Factory, HttpClient Client, string Scim, IUserStore Store, StoreFaults Faults)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Host> HostAsync()
    {
        var store = await StoreAsync();
        var (wrapped, faults) = StoreFaults.Wrap(store);
        var factory = new AuthagonalTestFactory { UserStoreOverride = wrapped };
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var (_, scim) = await factory.SeedScimClientAsync(ScimClient);
        return new Host(factory, client, scim, store, faults);
    }

    private static Task<HttpResponseMessage> ChangeExternalIdAsync(
        Host host, bool patch, string id, string userName, string externalId)
        => patch
            ? SendAsync(host.Client, host.Scim, HttpMethod.Patch, $"/scim/v2/Users/{id}", new
            {
                schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" },
                Operations = new[] { new { op = "replace", path = "externalId", value = externalId } },
            })
            : SendAsync(host.Client, host.Scim, HttpMethod.Put, $"/scim/v2/Users/{id}", new { userName, externalId });

    private static async Task<List<string>> FilterByExternalIdAsync(Host host, string externalId)
    {
        var response = await SendAsync(host.Client, host.Scim, HttpMethod.Get,
            $"/scim/v2/Users?filter=externalId%20eq%20%22{externalId}%22");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("Resources").EnumerateArray().Select(r => r.GetProperty("id").GetString()!).ToList();
    }

    private static string NewName() => $"{Guid.NewGuid():N}@example.com";
    private static string NewExternalId() => $"ext-{Guid.NewGuid():N}";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeAnswered404_LeavesNoExternalIdRow(bool patch)
    {
        await using var host = await HostAsync();
        var (userName, before, after) = (NewName(), NewExternalId(), NewExternalId());
        var id = await CreateByScimAsync(host.Client, host.Scim, userName, before);
        host.Faults.BeforeUpdate = () => host.Store.DeleteAsync(id);

        var response = await ChangeExternalIdAsync(host, patch, id, userName, after);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await host.Store.CreateAsync(NewUser(id));
        Assert.Null(await host.Store.FindByExternalIdAsync(ScimClient, after));
        Assert.Null(await host.Store.FindByExternalIdAsync(ScimClient, before));
        await CreateByScimAsync(host.Client, host.Scim, NewName(), after);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeStoppedBeforeTheNewRow_IsFinishedByTheSameRequestAgain(bool patch)
    {
        await using var host = await HostAsync();
        var (userName, before, after) = (NewName(), NewExternalId(), NewExternalId());
        var id = await CreateByScimAsync(host.Client, host.Scim, userName, before);
        host.Faults.Fail = nameof(IUserStore.SetExternalIdAsync);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            (await ChangeExternalIdAsync(host, patch, id, userName, after)).EnsureSuccessStatusCode());

        var again = await ChangeExternalIdAsync(host, patch, id, userName, after);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal([id], await FilterByExternalIdAsync(host, after));
    }

    // ── a create that stopped between the record and its row ────────────────────

    private static async Task<string> CreateStoppedBeforeTheRowAsync(Host host, string userName, string externalId)
    {
        host.Faults.Fail = nameof(IUserStore.SetExternalIdAsync);
        await Assert.ThrowsAnyAsync<Exception>(async () => (await SendAsync(
            host.Client, host.Scim, HttpMethod.Post, "/scim/v2/Users", new { userName, externalId })).EnsureSuccessStatusCode());
        var id = (await host.Store.FindByEmailAsync(userName))!.Id;
        Assert.Empty(await FilterByExternalIdAsync(host, externalId));
        return id;
    }

    [Fact]
    public async Task ACreateStoppedBeforeTheRow_IsFinishedByTheSamePostAgain()
    {
        await using var host = await HostAsync();
        var (userName, externalId, other) = (NewName(), NewExternalId(), NewExternalId());
        var id = await CreateStoppedBeforeTheRowAsync(host, userName, externalId);

        // Under another externalId it is not the same request: nothing is indexed for it.
        foreach (var sent in new[] { other, externalId })
        {
            var again = await SendAsync(
                host.Client, host.Scim, HttpMethod.Post, "/scim/v2/Users", new { userName, externalId = sent });
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        }

        Assert.Empty(await FilterByExternalIdAsync(host, other));
        Assert.Equal([id], await FilterByExternalIdAsync(host, externalId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACreateStoppedBeforeTheRow_IsFinishedByAnUpdate(bool patch)
    {
        await using var host = await HostAsync();
        var (userName, externalId) = (NewName(), NewExternalId());
        var id = await CreateStoppedBeforeTheRowAsync(host, userName, externalId);

        var update = await ChangeExternalIdAsync(host, patch, id, userName, externalId);

        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal([id], await FilterByExternalIdAsync(host, externalId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeStoppedBeforeTheOldRowIsRemoved_LeavesTheOldExternalIdFree(bool patch)
    {
        await using var host = await HostAsync();
        var (userName, before, after) = (NewName(), NewExternalId(), NewExternalId());
        var id = await CreateByScimAsync(host.Client, host.Scim, userName, before);
        host.Faults.Fail = nameof(IUserStore.RemoveExternalIdAsync);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            (await ChangeExternalIdAsync(host, patch, id, userName, after)).EnsureSuccessStatusCode());
        var again = await ChangeExternalIdAsync(host, patch, id, userName, after);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);

        Assert.Empty(await FilterByExternalIdAsync(host, before));
        Assert.Equal([id], await FilterByExternalIdAsync(host, after));
        var other = await CreateByScimAsync(host.Client, host.Scim, NewName(), before);
        Assert.Equal([other], await FilterByExternalIdAsync(host, before));
    }

    [Fact]
    public async Task ARowNamingAnAccountThatIsGone_DoesNotStopALaterCreate()
    {
        await using var host = await HostAsync();
        var externalId = NewExternalId();
        await host.Store.SetExternalIdAsync($"gone-{Guid.NewGuid():N}", ScimClient, externalId);

        var id = await CreateByScimAsync(host.Client, host.Scim, NewName(), externalId);

        Assert.Equal([id], await FilterByExternalIdAsync(host, externalId));
    }

    [Fact]
    public async Task ADeleteStoppedBeforeTheRowIsRemoved_DoesNotStopALaterCreate()
    {
        await using var host = await HostAsync();
        var externalId = NewExternalId();
        var id = await CreateByScimAsync(host.Client, host.Scim, NewName(), externalId);
        host.Faults.Fail = nameof(IUserStore.RemoveExternalIdAsync);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            (await SendAsync(host.Client, host.Scim, HttpMethod.Delete, $"/scim/v2/Users/{id}")).EnsureSuccessStatusCode());

        var next = await CreateByScimAsync(host.Client, host.Scim, NewName(), externalId);

        Assert.Equal([next], await FilterByExternalIdAsync(host, externalId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExternalIdTakenWhileTheChangeWasBeingWritten_IsAConflict_AndNothingChanges(bool patch)
    {
        await using var host = await HostAsync();
        var (userName, before, wanted) = (NewName(), NewExternalId(), NewExternalId());
        var id = await CreateByScimAsync(host.Client, host.Scim, userName, before);
        await SeedGrantAsync(host, id);
        var earlier = (await host.Store.GetAsync(id))!;
        var other = NewUser(Guid.NewGuid().ToString("N"), wanted);
        host.Faults.BeforeUpdate = async () =>
        {
            await host.Store.CreateAsync(other);
            await host.Store.SetExternalIdAsync(other.Id, ScimClient, wanted);
        };

        var response = await ChangeEverythingAsync(host, patch, id, $"moved-{userName}", wanted);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var account = (await host.Store.GetAsync(id))!;
        Assert.Equal(
            (before, earlier.Email, earlier.FirstName, earlier.LastName, earlier.Locale, true),
            (account.ExternalId, account.Email, account.FirstName, account.LastName, account.Locale, account.IsActive));
        Assert.Equal(id, (await host.Store.FindByEmailAsync(userName))?.Id);
        Assert.Null(await host.Store.FindByEmailAsync($"moved-{userName}"));
        Assert.Equal([id], await FilterByExternalIdAsync(host, before));
        Assert.NotEmpty(await host.Factory.GrantStore.GetBySubjectAsync(id));
        Assert.DoesNotContain(host.Factory.AuthHook.UserUpdates, u => u.UserId == id);
        Assert.DoesNotContain(host.Factory.AuditLog.Entries,
            e => e.EntityId == id && e.Action is "scim.user_replaced" or "scim.user_patched");
    }

    // Documented limit (docs/scim.md): the change cannot be taken back once its old address is somebody else's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeThatCannotBePutBack_Stands_AndTheSameRequestAgainFinishesIt(bool patch)
    {
        await using var host = await HostAsync();
        var (userName, before, wanted) = (NewName(), NewExternalId(), NewExternalId());
        var id = await CreateByScimAsync(host.Client, host.Scim, userName, before);
        await SeedGrantAsync(host, id);
        var other = NewUser(Guid.NewGuid().ToString("N"), wanted);
        var holder = NewUser(Guid.NewGuid().ToString("N"), null);
        holder.Email = userName;
        holder.NormalizedEmail = userName.ToUpperInvariant();
        host.Faults.BeforeUpdate = async () =>
        {
            await host.Store.CreateAsync(other);
            await host.Store.SetExternalIdAsync(other.Id, ScimClient, wanted);
            host.Faults.BeforeUpdate = async () => await host.Store.CreateAsync(holder);
        };

        var first = await ChangeEverythingAsync(host, patch, id, $"moved-{userName}", wanted);

        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        var account = (await host.Store.GetAsync(id))!;
        Assert.Equal((wanted, $"moved-{userName}", false), (account.ExternalId, account.Email, account.IsActive));
        Assert.Equal([other.Id], await FilterByExternalIdAsync(host, wanted));
        Assert.Empty(await FilterByExternalIdAsync(host, before));
        Assert.NotEmpty(await host.Factory.GrantStore.GetBySubjectAsync(id));
        Assert.DoesNotContain(host.Factory.AuthHook.UserUpdates, u => u.UserId == id);

        var again = await ChangeEverythingAsync(host, patch, id, $"moved-{userName}", wanted);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Empty(await host.Factory.GrantStore.GetBySubjectAsync(id));
        Assert.Contains(host.Factory.AuthHook.UserUpdates, u => u.UserId == id);
        Assert.Equal([other.Id], await FilterByExternalIdAsync(host, wanted));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARowAnotherTookForAnExternalIdTheChangeLeavesAlone_DoesNotRefuseIt(bool patch)
    {
        await using var host = await HostAsync();
        var (userName, externalId) = (NewName(), NewExternalId());
        var id = await CreateByScimAsync(host.Client, host.Scim, userName, externalId);
        await SeedGrantAsync(host, id);
        await host.Store.RemoveExternalIdAsync(id, ScimClient, externalId);
        var other = NewUser(Guid.NewGuid().ToString("N"), externalId);
        host.Faults.BeforeUpdate = async () =>
        {
            await host.Store.CreateAsync(other);
            await host.Store.SetExternalIdAsync(other.Id, ScimClient, externalId);
        };

        var response = await ChangeEverythingAsync(host, patch, id, $"moved-{userName}", externalId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var account = (await host.Store.GetAsync(id))!;
        Assert.Equal(($"moved-{userName}", "Changed", false), (account.Email, account.FirstName, account.IsActive));
        Assert.Empty(await host.Factory.GrantStore.GetBySubjectAsync(id));
        Assert.Contains(host.Factory.AuthHook.UserUpdates, u => u.UserId == id);
        Assert.Contains(host.Factory.AuditLog.Entries,
            e => e.EntityId == id && e.Action is "scim.user_replaced" or "scim.user_patched");
        Assert.Equal([other.Id], await FilterByExternalIdAsync(host, externalId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeactivationStoppedBeforeTheNewRow_IsFinishedByTheSameRequestAgain(bool patch)
    {
        await using var host = await HostAsync();
        var (userName, before, after) = (NewName(), NewExternalId(), NewExternalId());
        var id = await CreateByScimAsync(host.Client, host.Scim, userName, before);
        await SeedGrantAsync(host, id);
        host.Faults.Fail = nameof(IUserStore.SetExternalIdAsync);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            (await ChangeEverythingAsync(host, patch, id, userName, after)).EnsureSuccessStatusCode());

        var again = await ChangeEverythingAsync(host, patch, id, userName, after);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal([id], await FilterByExternalIdAsync(host, after));
        Assert.Empty(await host.Factory.GrantStore.GetBySubjectAsync(id));
        Assert.Contains(host.Factory.AuthHook.UserUpdates, u => u.UserId == id);
    }

    // What a replace or patch that stopped before it could put the record back leaves behind.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAccountLeftNamingAnExternalIdAnotherHolds_CanStillBeChanged(bool patch)
    {
        await using var host = await HostAsync();
        var (userName, before, held) = (NewName(), NewExternalId(), NewExternalId());
        var id = await CreateByScimAsync(host.Client, host.Scim, userName, before);
        var other = await CreateByScimAsync(host.Client, host.Scim, NewName(), held);
        var account = (await host.Store.GetAsync(id))!;
        account.ExternalId = held;
        await host.Store.UpdateAsync(account);

        var response = patch
            ? await SendAsync(host.Client, host.Scim, HttpMethod.Patch, $"/scim/v2/Users/{id}", new
            {
                schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" },
                Operations = new[] { new { op = "replace", path = "active", value = false } },
            })
            : await SendAsync(host.Client, host.Scim, HttpMethod.Put, $"/scim/v2/Users/{id}",
                new { userName, externalId = held, active = false });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.False((await host.Store.GetAsync(id))!.IsActive);
        Assert.Equal([other], await FilterByExternalIdAsync(host, held));
    }

    // Something other than SCIM, a migration rerun for one, writes the account's externalId and not the row.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFilterWhereTheRowAndTheAccountDisagree_FindsNothing_UntilAWriteCarriesTheValue(bool patch)
    {
        await using var host = await HostAsync();
        var (userName, before, after) = (NewName(), NewExternalId(), NewExternalId());
        var id = await CreateByScimAsync(host.Client, host.Scim, userName, before);
        var account = (await host.Store.GetAsync(id))!;
        account.ExternalId = after;
        await host.Store.UpdateAsync(account);

        Assert.Empty(await FilterByExternalIdAsync(host, before));
        Assert.Empty(await FilterByExternalIdAsync(host, after));

        var response = patch
            ? await SendAsync(host.Client, host.Scim, HttpMethod.Patch, $"/scim/v2/Users/{id}", new
            {
                schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" },
                Operations = new[] { new { op = "replace", path = "name.givenName", value = "Ada" } },
            })
            : await SendAsync(host.Client, host.Scim, HttpMethod.Put, $"/scim/v2/Users/{id}",
                new { userName, externalId = after });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal([id], await FilterByExternalIdAsync(host, after));
    }

    private static Task SeedGrantAsync(Host host, string userId)
        => host.Factory.GrantStore.StoreAsync(new PersistedGrant
        {
            Key = $"rt:{Guid.NewGuid():N}",
            Type = "refresh_token",
            SubjectId = userId,
            ClientId = AuthagonalTestFactory.TestClientId,
            Data = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        });

    /// <summary>A change of address, name, language and externalId that also deactivates.</summary>
    private static Task<HttpResponseMessage> ChangeEverythingAsync(
        Host host, bool patch, string id, string userName, string externalId)
        => patch
            ? SendAsync(host.Client, host.Scim, HttpMethod.Patch, $"/scim/v2/Users/{id}", new
            {
                schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" },
                Operations = new object[]
                {
                    new { op = "replace", path = "userName", value = userName },
                    new { op = "replace", path = "name.givenName", value = "Changed" },
                    new { op = "replace", path = "preferredLanguage", value = "fr" },
                    new { op = "replace", path = "externalId", value = externalId },
                    new { op = "replace", path = "active", value = false },
                },
            })
            : SendAsync(host.Client, host.Scim, HttpMethod.Put, $"/scim/v2/Users/{id}", new
            {
                userName, externalId, active = false, preferredLanguage = "fr",
                name = new { givenName = "Changed" },
            });
}

/// <summary>A user store that fails one call by name, or runs something just before the next update.</summary>
public class StoreFaults : System.Reflection.DispatchProxy
{
    private IUserStore _inner = null!;

    public string? Fail { get; set; }
    public Func<Task>? BeforeUpdate { get; set; }

    public static (IUserStore Store, StoreFaults Faults) Wrap(IUserStore inner)
    {
        var proxy = Create<IUserStore, StoreFaults>();
        var faults = (StoreFaults)(object)proxy;
        faults._inner = inner;
        return (proxy, faults);
    }

    protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
    {
        if (method!.Name == Fail)
        {
            Fail = null;
            return Task.FromException(new IOException("The store did not answer."));
        }

        if (method.Name == nameof(IUserStore.UpdateAsync) && BeforeUpdate is { } queued)
        {
            BeforeUpdate = null;
            return ThenAsync(queued, () => (Task)method.Invoke(_inner, args)!);
        }

        return method.Invoke(_inner, args);
    }

    private static async Task ThenAsync(Func<Task> first, Func<Task> then)
    {
        await first();
        await then();
    }
}

public abstract class SqlExternalIdLifecycleScenarios : ExternalIdLifecycleScenarios
{
    private SqlDataSource _source = null!;

    protected abstract SqlDataSource Source();

    public override Task InitializeAsync()
    {
        _source = Source();
        return Task.CompletedTask;
    }

    public override async Task DisposeAsync() => await _source.DisposeAsync();

    protected override async Task<IUserStore> StoreAsync()
    {
        var t = await _source.EnsureTablesAsync([
            "Users", "UserEmails", "UserLogins", "UserExternalIds", "UserFirstNames", "UserLastNames"]);
        return new SqlUserStore(t["Users"], t["UserEmails"], t["UserLogins"], t["UserExternalIds"],
            t["UserFirstNames"], t["UserLastNames"], EnvPartitioner.Live);
    }
}

public sealed class SqliteExternalIdLifecycleTests : SqlExternalIdLifecycleScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Sqlite();
}

[Collection("Postgres")]
public sealed class PostgresExternalIdLifecycleTests(PostgresFixture postgres) : SqlExternalIdLifecycleScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Postgres(postgres.ConnectionString);
}

[Collection("Dynamo")]
public sealed class DynamoExternalIdLifecycleTests(DynamoFixture dynamo) : ExternalIdLifecycleScenarios
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"xl{Guid.NewGuid():N}"[..16];

    protected override async Task<IUserStore> StoreAsync()
    {
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
            return new DynamoTable(_db, $"{_prefix}{name}");
        }

        return new DynamoUserStore(await T("Users"), await T("Emails"), await T("Logins"), await T("ExtIds"),
            null, null, EnvPartitioner.Live);
    }
}

[Collection("Azurite")]
public sealed class AzureExternalIdLifecycleTests(AzuriteFixture azurite) : ExternalIdLifecycleScenarios
{
    private readonly string _prefix = $"xl{Guid.NewGuid():N}"[..16];

    protected override Task<IUserStore> StoreAsync()
        => Task.FromResult<IUserStore>(AzureStores.UserStore(azurite.ConnectionString, _prefix));
}

