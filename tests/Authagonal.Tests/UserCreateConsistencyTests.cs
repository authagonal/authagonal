using System.Net;
using System.Net.Http.Json;
using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

[Collection("Azurite")]
public class UserCreateConsistencyTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _service = new(azurite.ConnectionString);
    private readonly string _prefix = $"uc{Guid.NewGuid():N}"[..16];

    private TableClient Table(string name)
    {
        var table = _service.GetTableClient($"{_prefix}{name}");
        table.CreateIfNotExists();
        return table;
    }

    private TableUserStore NewStore(string? missingTable = null, IChangeWriter? changes = null)
    {
        TableClient T(string name) => name == missingTable
            ? _service.GetTableClient($"{_prefix}Missing")
            : Table(name);

        return new TableUserStore(T("Users"), T("Emails"), T("Logins"), T("ExtIds"), T("First"), T("Last"),
            EnvPartitioner.Live, tombstoneWriter: changes, userEmailDomainsTable: T("Domains"),
            userRolesTable: T("Roles"), userOrganizationsTable: T("Orgs"));
    }

    private async Task<List<(string PartitionKey, string RowKey)>> KeysAsync(string name)
    {
        var keys = new List<(string, string)>();
        await foreach (var row in Table(name).QueryAsync<TableEntity>())
            keys.Add((row.PartitionKey, row.RowKey));
        return keys;
    }

    private static AuthUser NewUser(string email, string firstName = "Ada", string lastName = "User", string role = "staff")
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            FirstName = firstName,
            LastName = lastName,
            Roles = [role],
            OrganizationId = "org-1",
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private static Task<HttpResponseMessage> RegisterAsync(HttpClient client, string email, string firstName)
        => client.PostAsJsonAsync("/api/auth/register",
            new { email, password = "Test1234!", firstName, lastName = "User" });

    [Theory]
    [InlineData("Ada")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a#b")]
    [InlineData("a?b")]
    [InlineData("a\u0001b")]
    public async Task Register_StoresTheUserAndLeavesTheAddressUsable(string firstName)
    {
        var store = NewStore();
        await using var factory = new AuthagonalTestFactory { UserStoreOverride = store };
        var client = factory.CreateClient();

        var email = $"u{Guid.NewGuid():N}@example.com";
        var first = await RegisterAsync(client, email, firstName);
        var second = await RegisterAsync(client, email, "Ada");

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (first.StatusCode, second.StatusCode));
        var found = await store.FindByEmailAsync(email);
        Assert.NotNull(found);
    }

    [Fact]
    public async Task OrdinaryValues_KeepTheSameKeys()
    {
        var store = NewStore();
        var user = NewUser("ada.o'hare+x@example.com", "Ada", "O'Hare", "staff-admin");
        await store.CreateAsync(user);

        Assert.Equal([("ADA.O'HARE+X@EXAMPLE.COM", "lookup")], await KeysAsync("Emails"));
        Assert.Equal([("AD", $"ADA|{user.Id}")], await KeysAsync("First"));
        Assert.Equal([("O'", $"O'HARE|{user.Id}")], await KeysAsync("Last"));
        Assert.Equal([("STAFF-ADMIN", user.Id)], await KeysAsync("Roles"));
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a\\b#c?d")]
    [InlineData("/x\u0001\u0085")]
    [InlineData("\u241Bz")]
    public async Task ValuesTheServiceRefusesInAKey_AreStoredFoundAndRemoved(string value)
    {
        var store = NewStore();
        var user = NewUser($"{value.Replace("\u0001", "").Replace("\u0085", "")}q@example.com", value, value, value);
        await store.CreateAsync(user);

        Assert.Equal(user.Id, (await store.FindByEmailAsync(user.Email))?.Id);
        Assert.Contains(await store.SearchAsync(value[..2]), u => u.Id == user.Id);
        Assert.Equal([user.Id], (await store.ListUsersInRoleAsync(value)).Select(u => u.Id));

        await store.SetExternalIdAsync(user.Id, "client", value);
        Assert.Equal(user.Id, (await store.FindByExternalIdAsync("client", value))?.Id);
        await store.AddLoginAsync(new ExternalLoginInfo { UserId = user.Id, Provider = "saml:x", ProviderKey = value });
        Assert.Equal(user.Id, (await store.FindLoginAsync("saml:x", value))?.UserId);

        await store.RemoveExternalIdAsync(user.Id, "client", value);
        await store.RemoveLoginAsync(user.Id, "saml:x", value);
        await store.DeleteAsync(user.Id);
        foreach (var table in new[] { "Users", "Emails", "First", "Last", "Roles", "Logins", "ExtIds", "Domains", "Orgs" })
            Assert.Empty(await KeysAsync(table));
    }

    [Fact]
    public async Task ANameChangeToAValueWithARefusedCharacter_IsIndexed()
    {
        var store = NewStore();
        var user = NewUser("rename@example.com");
        await store.CreateAsync(user);

        user.FirstName = "a/b";
        await store.UpdateAsync(user);

        Assert.Contains(await store.SearchAsync("a/"), u => u.Id == user.Id);
        Assert.Single(await KeysAsync("First"));
    }

    [Theory]
    [InlineData("Domains")]
    [InlineData("First")]
    [InlineData("Last")]
    [InlineData("Roles")]
    [InlineData("Orgs")]
    public async Task AFailedCreate_LeavesNoRows_AndTheAddressCanBeUsed(string missingTable)
    {
        var email = "retry@example.com";
        await Assert.ThrowsAnyAsync<Exception>(() => NewStore(missingTable).CreateAsync(NewUser(email)));

        foreach (var table in new[] { "Users", "Emails", "First", "Last", "Roles", "Domains", "Orgs" })
            if (table != missingTable)
                Assert.Empty(await KeysAsync(table));

        var second = NewUser(email);
        await NewStore().CreateAsync(second);
        Assert.Equal(second.Id, (await NewStore().FindByEmailAsync(email))?.Id);
    }

    [Fact]
    public async Task AFailedCreate_WhoseTombstoneFails_StillRemovesTheProfile()
    {
        var first = NewUser("retry@example.com");
        await Assert.ThrowsAnyAsync<Exception>(
            () => NewStore("Domains", new UsersTombstoneFails()).CreateAsync(first));

        Assert.Empty(await KeysAsync("Users"));
        var second = NewUser("retry@example.com");
        second.Id = first.Id;
        await NewStore().CreateAsync(second);
        Assert.Equal(first.Id, (await NewStore().FindByEmailAsync("retry@example.com"))?.Id);
    }

    [Fact]
    public async Task ACreateForATakenAddress_LeavesTheOwnersRowInPlace()
    {
        var store = NewStore();
        var owner = NewUser("taken@example.com");
        await store.CreateAsync(owner);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateAsync(NewUser("taken@example.com")));

        Assert.Equal(owner.Id, (await store.FindByEmailAsync("taken@example.com"))?.Id);
        Assert.Single(await KeysAsync("Users"));
    }
}

public class SqlUserCreateConsistencyTests : IAsyncLifetime
{
    private readonly SqlDataSource _source = SqlTestSource.Sqlite();
    private IReadOnlyDictionary<string, SqlTable> _tables = null!;

    public async Task InitializeAsync()
        => _tables = await _source.EnsureTablesAsync([
            "Users", "UserEmails", "UserLogins", "UserExternalIds", "UserFirstNames", "UserLastNames",
            "UserEmailDomains",
        ]);

    public async Task DisposeAsync() => await _source.DisposeAsync();

    private SqlUserStore Store(string? missing = null, IChangeWriter? changes = null)
    {
        SqlTable T(string name) => name == missing ? new SqlTable(_source, "NotProvisioned") : _tables[name];
        return new SqlUserStore(T("Users"), T("UserEmails"), T("UserLogins"), T("UserExternalIds"),
            T("UserFirstNames"), T("UserLastNames"), EnvPartitioner.Live, changes, T("UserEmailDomains"));
    }

    private static AuthUser NewUser() => new()
    {
        Id = Guid.NewGuid().ToString("N"), Email = "retry@example.com", NormalizedEmail = "RETRY@EXAMPLE.COM",
        FirstName = "Ada", LastName = "User", CreatedAt = DateTimeOffset.UtcNow,
    };

    [Theory]
    [InlineData("UserEmailDomains")]
    [InlineData("UserFirstNames")]
    [InlineData("UserLastNames")]
    public async Task AFailedCreate_LeavesNoRows_AndTheAddressCanBeUsed(string missingTable)
    {
        var first = NewUser();
        await Assert.ThrowsAnyAsync<Exception>(() => Store(missingTable).CreateAsync(first));
        Assert.Null(await Store().GetAsync(first.Id));
        foreach (var table in new[] { "Users", "UserEmails", "UserEmailDomains", "UserFirstNames", "UserLastNames" })
            if (table != missingTable)
                Assert.Empty(await _tables[table].QueryAsync(new SqlKeyFilter()).ToListAsync());

        var second = NewUser();
        await Store().CreateAsync(second);
        Assert.Equal(second.Id, (await Store().FindByEmailAsync("retry@example.com"))?.Id);
    }

    // The last-name rows are the last a create writes, so only a failure once they are written leaves any behind.
    [Fact]
    public async Task ACreateThatFailsAfterTheLastNameRows_RemovesThemToo()
    {
        var first = NewUser();
        await Assert.ThrowsAsync<IOException>(() => Store(changes: new LastNamesUpsertFails()).CreateAsync(first));
        Assert.Null(await Store().GetAsync(first.Id));
        foreach (var table in new[] { "Users", "UserEmails", "UserEmailDomains", "UserFirstNames", "UserLastNames" })
            Assert.Empty(await _tables[table].QueryAsync(new SqlKeyFilter()).ToListAsync());
    }

    [Fact]
    public async Task AFailedCreate_WhoseTombstoneFails_StillRemovesTheProfile()
    {
        var first = NewUser();
        await Assert.ThrowsAnyAsync<Exception>(
            () => Store("UserEmailDomains", new UsersTombstoneFails()).CreateAsync(first));

        Assert.Null(await Store().GetAsync(first.Id));
        var second = NewUser();
        second.Id = first.Id;
        await Store().CreateAsync(second);
        Assert.Equal(first.Id, (await Store().FindByEmailAsync("retry@example.com"))?.Id);
    }
}

[Collection("Dynamo")]
public class DynamoUserCreateConsistencyTests(DynamoFixture dynamo)
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"uc{Guid.NewGuid():N}"[..16];

    private async Task<DynamoUserStore> Store(string? missing = null, IChangeWriter? changes = null)
    {
        async Task<DynamoTable> T(string name)
        {
            if (name == missing) return new DynamoTable(_db, $"{_prefix}NotProvisioned");
            await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
            return new DynamoTable(_db, $"{_prefix}{name}");
        }

        return new DynamoUserStore(await T("Users"), await T("Emails"), await T("Logins"), await T("ExtIds"),
            await T("FirstNames"), await T("LastNames"), EnvPartitioner.Live,
            tombstones: changes, userEmailDomains: await T("EmailDomains"));
    }

    private static AuthUser NewUser() => new()
    {
        Id = Guid.NewGuid().ToString("N"), Email = "retry@example.com", NormalizedEmail = "RETRY@EXAMPLE.COM",
        FirstName = "Ada", LastName = "User", CreatedAt = DateTimeOffset.UtcNow,
    };

    [Theory]
    [InlineData("EmailDomains")]
    [InlineData("FirstNames")]
    [InlineData("LastNames")]
    public async Task AFailedCreate_LeavesNoRows_AndTheAddressCanBeUsed(string missingTable)
    {
        var first = NewUser();
        var broken = await Store(missingTable);
        await Assert.ThrowsAnyAsync<Exception>(() => broken.CreateAsync(first));
        var store = await Store();
        Assert.Null(await store.GetAsync(first.Id));
        foreach (var table in new[] { "Users", "Emails", "EmailDomains", "FirstNames", "LastNames" })
            if (table != missingTable)
                Assert.Empty(await new DynamoTable(_db, $"{_prefix}{table}").ScanAsync().ToListAsync());

        var second = NewUser();
        await store.CreateAsync(second);
        Assert.Equal(second.Id, (await store.FindByEmailAsync("retry@example.com"))?.Id);
    }

    // The last-name rows are the last a create writes, so only a failure once they are written leaves any behind.
    [Fact]
    public async Task ACreateThatFailsAfterTheLastNameRows_RemovesThemToo()
    {
        var first = NewUser();
        var broken = await Store(changes: new LastNamesUpsertFails());
        await Assert.ThrowsAsync<IOException>(() => broken.CreateAsync(first));
        Assert.Null(await (await Store()).GetAsync(first.Id));
        foreach (var table in new[] { "Users", "Emails", "EmailDomains", "FirstNames", "LastNames" })
            Assert.Empty(await new DynamoTable(_db, $"{_prefix}{table}").ScanAsync().ToListAsync());
    }

    [Fact]
    public async Task AFailedCreate_WhoseTombstoneFails_StillRemovesTheProfile()
    {
        var first = NewUser();
        var broken = await Store("EmailDomains", new UsersTombstoneFails());
        await Assert.ThrowsAnyAsync<Exception>(() => broken.CreateAsync(first));

        var store = await Store();
        Assert.Null(await store.GetAsync(first.Id));
        var second = NewUser();
        second.Id = first.Id;
        await store.CreateAsync(second);
        Assert.Equal(first.Id, (await store.FindByEmailAsync("retry@example.com"))?.Id);
    }
}

/// <summary>A change log that cannot record a profile's deletion.</summary>
internal sealed class UsersTombstoneFails : IChangeWriter
{
    public Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        => tableName == "Users" ? Task.FromException(new IOException("change log unavailable")) : Task.CompletedTask;

    public Task WriteBatchAsync(
        string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task WriteUpsertBatchAsync(
        string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
        => Task.CompletedTask;
}

/// <summary>A change log that cannot record a write to the last-name index, which is logged once the row is there.</summary>
internal sealed class LastNamesUpsertFails : IChangeWriter
{
    private static Task Upsert(string tableName) => tableName == "UserLastNames"
        ? Task.FromException(new IOException("change log unavailable"))
        : Task.CompletedTask;

    public Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task WriteBatchAsync(
        string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        => Upsert(tableName);

    public Task WriteUpsertBatchAsync(
        string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
        => Upsert(tableName);
}
