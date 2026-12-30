using System.Net.Http.Headers;
using System.Net.Http.Json;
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
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// An administrator's activation of somebody a directory's add had left part way, on each shipped user and
/// membership store: what it records names the membership row by its creation time, which has to read back the
/// same. The row is given a time finer than a microsecond, which some stores' own timestamp types do not keep.
/// </summary>
internal static class ActivationStoreScenario
{
    private const string Acme = "org_acme";
    private const string Users = "/scim/v2/Users";
    private const string Email = "ada@acme.test";

    public static async Task DirectoryTurnsThemOnAfterALapse(
        IUserStore users, IOrganizationMembershipStore store, string way, string by)
    {
        var members = new FailingMembershipStore(store);
        await using var factory = new AuthagonalTestFactory
        {
            OverrideStores = services => services.AddSingleton(users),
        };
        factory.Configuration["Scim:DeactivateAccounts"] = "true";
        factory.AfterAuthagonalCore = services => services.AddSingleton<IOrganizationMembershipStore>(members);

        factory.CreateClient();
        await factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = Acme,
            Slug = "acme",
            DisplayName = "Acme",
            CreatedAt = DateTimeOffset.UtcNow,
            Domains = [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
        });
        var (_, token) = await factory.SeedScimClientAsync("directory", Acme, [], organizationScoped: true);
        var directory = factory.CreateClient();
        directory.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (way == "join")
            await users.CreateAsync(new AuthUser
            {
                Id = Guid.NewGuid().ToString("N"),
                Email = Email,
                NormalizedEmail = Email.ToUpperInvariant(),
                IsActive = true,
                OrganizationId = "org_other",
                SecurityStamp = "stamp",
                CreatedAt = DateTimeOffset.UtcNow,
            });

        // Stored and then thrown, and nothing can be put back.
        members.FailAfterNextWrite = true;
        var failed = await directory.PostAsJsonAsync(Users, new { userName = Email, externalId = "ext-1", active = true });
        Assert.Equal(503, (int)failed.StatusCode);
        members.Down = false;
        var id = (await users.FindByEmailAsync(Email))!.Id;
        var mark = Assert.Single((await users.GetAsync(id))!.CustomAttributes,
            a => a.Key.Contains("scim_pending_admission")).Key;

        using (var scope = factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OrganizationOperations>();
            if (by == "add")
            {
                var gone = await operations.RemoveMemberAsync(Acme, id, "admin", default);
                Assert.True(gone.Succeeded, gone.Error);
                var added = await operations.AddMemberAsync(Acme, id, null, MembershipStatus.Active, null, "admin", default);
                Assert.True(added.Succeeded, added.Error);
            }
            else
            {
                var on = await operations.UpdateMemberAsync(Acme, id, MembershipStatus.Active, null, "admin", default);
                Assert.True(on.Succeeded, on.Error);
            }
        }

        var row = (await store.GetAsync(Acme, id))!;
        Assert.Equal(7, row.CreatedAt.UtcTicks % 10);
        Assert.Equal($"administrator:{row.CreatedAt.UtcTicks}", (await users.GetAsync(id))!.CustomAttributes[mark]);

        var organization = (await factory.OrganizationStore.GetAsync(Acme))!;
        organization.Domains[0].LapsedAt = DateTimeOffset.UtcNow;
        await factory.OrganizationStore.UpsertAsync(organization);
        using (var scope = factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<SignInRuleService>().Invalidate();

        foreach (var active in new[] { "False", "True" })
        {
            var answer = await directory.PatchAsJsonAsync($"{Users}/{id}",
                new { Operations = new[] { new { op = "Replace", path = "active", value = active } } });
            Assert.True(answer.IsSuccessStatusCode, $"active={active}: {await answer.Content.ReadAsStringAsync()}");
        }
        Assert.Equal(MembershipStatus.Active, (await store.GetAsync(Acme, id))!.Status);
        Assert.Equal(row.CreatedAt.UtcTicks, (await store.GetAsync(Acme, id))!.CreatedAt.UtcTicks);
    }

    /// <summary>
    /// The store under test, which gives each new row a creation time with seven tenths of a microsecond, and can
    /// store one write, fail it, and then fail every write after it.
    /// </summary>
    private sealed class FailingMembershipStore(IOrganizationMembershipStore inner) : IOrganizationMembershipStore
    {
        public bool FailAfterNextWrite { get; set; }

        public bool Down { get; set; }

        private void Refuse()
        {
            if (Down)
                throw new IOException("the store is down");
        }

        private void Wrote()
        {
            if (!FailAfterNextWrite)
                return;
            (FailAfterNextWrite, Down) = (false, true);
            throw new IOException("the store is down");
        }

        private static void Refine(OrganizationMembership row) =>
            row.CreatedAt = new DateTimeOffset(row.CreatedAt.UtcTicks / 10 * 10 + 7, TimeSpan.Zero);

        public Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, userId, ct);

        public Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default) =>
            inner.ListByUserAsync(userId, ct);

        public Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default) =>
            inner.ListByOrganizationAsync(organizationId, ct);

        public async Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default)
        {
            Refuse();
            await inner.UpsertAsync(membership, ct);
            Wrote();
        }

        public async Task<bool> ReplaceIfUnchangedAsync(
            OrganizationMembership? expected, OrganizationMembership membership, CancellationToken ct = default)
        {
            Refuse();
            if (expected is null)
                Refine(membership);
            var written = await inner.ReplaceIfUnchangedAsync(expected, membership, ct);
            Wrote();
            return written;
        }

        public Task<bool> SetGroupRolesAsync(
            string organizationId, string userId, IReadOnlyList<string> groupRoles, DateTimeOffset updatedAt,
            CancellationToken ct = default) =>
            inner.SetGroupRolesAsync(organizationId, userId, groupRoles, updatedAt, ct);

        public Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default)
        {
            Refuse();
            return inner.DeleteAsync(organizationId, userId, ct);
        }
    }

    public static TheoryData<string, string> Ways => new()
    {
        { "create", "add" }, { "create", "set-active" }, { "join", "add" }, { "join", "set-active" },
    };
}

[Collection("Azurite")]
public sealed class OrganizationActivationAzureStoreTests(AzuriteFixture azurite)
{
    [Theory]
    [MemberData(nameof(ActivationStoreScenario.Ways), MemberType = typeof(ActivationStoreScenario))]
    public async Task AFailedAddAnAdministratorFinished_IsTurnedOnAfterALapse(string way, string by)
    {
        await using var sources = new UserStoreSources();
        var prefix = $"act{Guid.NewGuid():N}"[..16];
        var store = new TableOrganizationMembershipStore(
            AzureStores.Table(azurite.ConnectionString, prefix + "Members"),
            AzureStores.Table(azurite.ConnectionString, prefix + "Memberships"),
            EnvPartitioner.Live);

        await ActivationStoreScenario.DirectoryTurnsThemOnAfterALapse(
            await sources.AzureAsync(azurite), store, way, by);
    }
}

public abstract class OrganizationActivationSqlStoreTestsBase
{
    protected abstract SqlDataSource CreateSource();

    [Theory]
    [MemberData(nameof(ActivationStoreScenario.Ways), MemberType = typeof(ActivationStoreScenario))]
    public async Task AFailedAddAnAdministratorFinished_IsTurnedOnAfterALapse(string way, string by)
    {
        await using var sources = new UserStoreSources();
        var source = CreateSource();
        var users = await sources.SqlAsync(source);
        var tables = await source.EnsureTablesAsync(["OrganizationMembers", "UserMemberships"]);
        var store = new SqlOrganizationMembershipStore(
            tables["OrganizationMembers"], tables["UserMemberships"], EnvPartitioner.Live);

        await ActivationStoreScenario.DirectoryTurnsThemOnAfterALapse(users, store, way, by);
    }
}

public sealed class OrganizationActivationSqliteStoreTests : OrganizationActivationSqlStoreTestsBase
{
    protected override SqlDataSource CreateSource() => SqlTestSource.Sqlite();
}

[Collection("Postgres")]
public sealed class OrganizationActivationPostgresStoreTests(PostgresFixture postgres) : OrganizationActivationSqlStoreTestsBase
{
    protected override SqlDataSource CreateSource() => SqlTestSource.Postgres(postgres.ConnectionString);
}

[Collection("Dynamo")]
public sealed class OrganizationActivationDynamoStoreTests(DynamoFixture dynamo)
{
    [Theory]
    [MemberData(nameof(ActivationStoreScenario.Ways), MemberType = typeof(ActivationStoreScenario))]
    public async Task AFailedAddAnAdministratorFinished_IsTurnedOnAfterALapse(string way, string by)
    {
        await using var sources = new UserStoreSources();
        var db = dynamo.CreateClient();
        var prefix = $"act{Guid.NewGuid():N}"[..16];

        async Task<DynamoTable> TableAsync(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        var store = new DynamoOrganizationMembershipStore(
            await TableAsync("Members"), await TableAsync("Memberships"), EnvPartitioner.Live);

        await ActivationStoreScenario.DirectoryTurnsThemOnAfterALapse(
            await sources.DynamoAsync(dynamo), store, way, by);
    }
}
