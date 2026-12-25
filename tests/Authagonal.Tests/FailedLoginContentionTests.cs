using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>Thirty failed sign-ins for one account arriving together, against each real store.</summary>
internal static class ContendedFailureScenario
{
    private const int Callers = 30;
    private static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);

    public static AuthUser NewUser() => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Email = $"{Guid.NewGuid():N}@example.com",
        NormalizedEmail = $"{Guid.NewGuid():N}@EXAMPLE.COM",
        PasswordHash = "hash",
        LockoutEnabled = true,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static Task<bool[]> FailTogetherAsync(IUserStore store, string userId, int maxAttempts)
        => Task.WhenAll(Enumerable.Range(0, Callers).Select(_ =>
            Task.Run(() => store.RecordFailedLoginAsync(userId, maxAttempts, Lockout))));

    public static async Task EveryFailureIsCountedAsync(IUserStore store, string userId)
    {
        var results = await FailTogetherAsync(store, userId, maxAttempts: 1000);

        var user = (await store.GetAsync(userId))!;
        Assert.Equal(Callers, user.AccessFailedCount);
        Assert.DoesNotContain(true, results);
        Assert.Null(user.LockoutEnd);
        Assert.Equal("hash", user.PasswordHash);
    }

    public static async Task TheThresholdIsReachedAsync(IUserStore store, string userId)
    {
        var results = await FailTogetherAsync(store, userId, maxAttempts: 7);

        // 30 failures against a threshold of 7: four lockouts, and two counted towards the next.
        var user = (await store.GetAsync(userId))!;
        Assert.Equal(4, results.Count(locked => locked));
        Assert.Equal(2, user.AccessFailedCount);
        Assert.NotNull(user.LockoutEnd);
        Assert.Equal("hash", user.PasswordHash);
    }
}

[Collection("Azurite")]
public sealed class TableFailedLoginContentionTests(AzuriteFixture azurite)
{
    private async Task<(TableUserStore Store, string UserId)> ArrangeAsync()
    {
        var service = new TableServiceClient(azurite.ConnectionString);
        var prefix = $"fc{Guid.NewGuid():N}"[..16];
        TableClient T(string name)
        {
            var table = service.GetTableClient($"{prefix}{name}");
            table.CreateIfNotExists();
            return table;
        }

        var store = new TableUserStore(T("Users"), T("Emails"), T("Logins"), T("ExtIds"), T("First"), T("Last"),
            EnvPartitioner.Live);
        var user = ContendedFailureScenario.NewUser();
        await store.CreateAsync(user);
        return (store, user.Id);
    }

    [Fact]
    public async Task EveryConcurrentFailureIsCounted()
    {
        var (store, userId) = await ArrangeAsync();
        await ContendedFailureScenario.EveryFailureIsCountedAsync(store, userId);
    }

    [Fact]
    public async Task TheThresholdIsReachedUnderContention()
    {
        var (store, userId) = await ArrangeAsync();
        await ContendedFailureScenario.TheThresholdIsReachedAsync(store, userId);
    }
}

public abstract class SqlFailedLoginContentionTestsBase : IAsyncLifetime
{
    private SqlDataSource _source = null!;

    protected abstract SqlDataSource CreateSource();

    public Task InitializeAsync()
    {
        _source = CreateSource();
        return Task.CompletedTask;
    }

    public virtual async Task DisposeAsync() => await _source.DisposeAsync();

    private async Task<(SqlUserStore Store, SqlTable Users, string UserId)> ArrangeAsync()
    {
        async Task<SqlTable> T(string name)
        {
            await _source.EnsureTableAsync(name);
            return new SqlTable(_source, name);
        }

        var users = await T("Users");
        var store = new SqlUserStore(users, await T("UserEmails"), await T("UserLogins"), await T("UserExternalIds"),
            await T("UserFirstNames"), await T("UserLastNames"), EnvPartitioner.Live);
        var user = ContendedFailureScenario.NewUser();
        await store.CreateAsync(user);
        return (store, users, user.Id);
    }

    [Fact]
    public async Task EveryConcurrentFailureIsCounted()
    {
        var (store, _, userId) = await ArrangeAsync();
        await ContendedFailureScenario.EveryFailureIsCountedAsync(store, userId);
    }

    [Fact]
    public async Task TheThresholdIsReachedUnderContention()
    {
        var (store, _, userId) = await ArrangeAsync();
        await ContendedFailureScenario.TheThresholdIsReachedAsync(store, userId);
    }

    [Fact]
    public async Task ARowWithoutTheLoginColumnsCountsEveryFailureToo()
    {
        var (store, users, userId) = await ArrangeAsync();
        var row = (await users.GetAsync(EnvPartitioner.Live.PK(userId), "profile"))!;
        foreach (var attribute in new[] { "failedCount", "lockEnabled", "lockoutEnd", "pwd", "pwdPending" })
            row.Attrs.Remove(attribute);
        await users.PutAsync(row);

        await ContendedFailureScenario.EveryFailureIsCountedAsync(store, userId);
    }
}

public sealed class SqliteFailedLoginContentionTests : SqlFailedLoginContentionTestsBase
{
    // A file, as a deployment has: the shared in-memory database locks whole tables and refuses
    // concurrent writers instead of queueing them.
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"authagonal-contention-{Guid.NewGuid():N}.db");

    protected override SqlDataSource CreateSource() => new(new SqliteDialect($"Data Source={_path}"));

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            File.Delete(file);
    }
}

[Collection("Postgres")]
public sealed class PostgresFailedLoginContentionTests(PostgresFixture postgres) : SqlFailedLoginContentionTestsBase
{
    protected override SqlDataSource CreateSource() => SqlTestSource.Postgres(postgres.ConnectionString);
}

[Collection("Dynamo")]
public sealed class DynamoFailedLoginContentionTests(DynamoFixture dynamo)
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"fc{Guid.NewGuid():N}"[..16];

    private async Task<(DynamoUserStore Store, DynamoTable Users, string UserId)> ArrangeAsync()
    {
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
            return new DynamoTable(_db, $"{_prefix}{name}");
        }

        var users = await T("Users");
        var store = new DynamoUserStore(users, await T("Emails"), await T("Logins"), await T("ExtIds"),
            await T("FirstNames"), await T("LastNames"), EnvPartitioner.Live);
        var user = ContendedFailureScenario.NewUser();
        await store.CreateAsync(user);
        return (store, users, user.Id);
    }

    [Fact]
    public async Task EveryConcurrentFailureIsCounted()
    {
        var (store, _, userId) = await ArrangeAsync();
        await ContendedFailureScenario.EveryFailureIsCountedAsync(store, userId);
    }

    [Fact]
    public async Task TheThresholdIsReachedUnderContention()
    {
        var (store, _, userId) = await ArrangeAsync();
        await ContendedFailureScenario.TheThresholdIsReachedAsync(store, userId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // what a successful sign-in leaves on such a row: a count and nothing else
    public async Task ARowWithoutTheLoginColumnsCountsEveryFailureToo(bool signedInSince)
    {
        var (store, users, userId) = await ArrangeAsync();
        var item = (await users.GetAsync(EnvPartitioner.Live.PK(userId), "profile"))!;
        foreach (var attribute in new[] { "failedCount", "lockEnabled", "lockoutEnd", "pwd", "pwdPending" })
            item.Remove(attribute);
        await users.PutAsync(item);
        if (signedInSince) await store.RecordSuccessfulLoginAsync(userId);

        await ContendedFailureScenario.EveryFailureIsCountedAsync(store, userId);
    }
}

/// <summary>A user store that reports every failed login as one it could not write.</summary>
public class UncountingUserStore : DispatchProxy
{
    private IUserStore _inner = null!;

    public List<CancellationToken> Tokens { get; } = [];

    public static (IUserStore Store, UncountingUserStore Recorder) Over(IUserStore inner)
    {
        var store = Create<IUserStore, UncountingUserStore>();
        var recorder = (UncountingUserStore)(object)store;
        recorder._inner = inner;
        return (store, recorder);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name != nameof(IUserStore.RecordFailedLoginAsync))
            return targetMethod.Invoke(_inner, args);

        Tokens.Add((CancellationToken)args![3]!);
        return Task.FromException<bool>(new FailedLoginNotRecordedException((string)args[0]!, 1));
    }
}

public sealed class UncountedFailedLoginTests : IAsyncDisposable
{
    private const string Email = "test@example.com";
    private const string Password = "Test1234!";

    private readonly AuthagonalTestFactory _factory = new();
    private readonly UncountingUserStore _recorder;

    public UncountedFailedLoginTests()
    {
        var (store, recorder) = UncountingUserStore.Over(_factory.UserStore);
        _factory.UserStoreOverride = store;
        _recorder = recorder;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private void AssertLoggedAndNotTiedToTheRequest(AuthUser user)
    {
        Assert.Contains(_factory.LogSink.Messages, m => m.Contains(user.Id) && m.Contains("was not counted"));
        Assert.False(Assert.Single(_recorder.Tokens).CanBeCanceled);
    }

    [Fact]
    public async Task AWrongPassword_GetsTheUsualAnswer_AndTheGapIsLogged()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync(Email, Password);
        using var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = "wrong" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_credentials", body.GetProperty("error").GetString());
        AssertLoggedAndNotTiedToTheRequest(user);
    }

    [Fact]
    public async Task AWrongSecondFactor_GetsTheUsualAnswer_AndTheGapIsLogged()
    {
        await _factory.SeedTestDataAsync();
        var user = await _factory.SeedTestUserAsync(Email, Password);
        user.MfaEnabled = true;
        await _factory.UserStore.UpdateAsync(user);
        await _factory.MfaStore.CreateCredentialAsync(new MfaCredential
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Type = MfaCredentialType.Totp,
            Name = "Authenticator app",
            SecretProtected = Convert.ToBase64String(_factory.Services.GetRequiredService<TotpService>().GenerateSecret()),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        using var client = _factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        var challengeId = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeId").GetString();

        var response = await client.PostAsJsonAsync("/api/auth/mfa/verify",
            new { challengeId, method = "totp", code = "000000x" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        AssertLoggedAndNotTiedToTheRequest(user);
    }
}
