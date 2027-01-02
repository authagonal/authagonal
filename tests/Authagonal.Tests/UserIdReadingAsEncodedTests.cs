using Authagonal.AzureProvider;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// An id that reads as an encoded value, such as <c>a</c> U+241B <c>002Fb</c>, is one a table takes as it stands, so
/// rows an earlier version wrote for it sit under the id itself. The account and everything filed under it is still
/// reached, and goes with it.
/// </summary>
[Collection("Azurite")]
public class UserIdReadingAsEncodedTests(AzuriteFixture azurite)
{
    private const string Id = "a␛002Fb";
    private const string Email = "reads-as-encoded@example.com";
    private const string Org = "org-1";

    // Stands where the id goes while the rows are written; holds nothing a key encodes.
    private const string StandIn = "standinforanid";

    private readonly TableServiceClient _service = new(azurite.ConnectionString);
    private readonly string _prefix = $"re{Guid.NewGuid():N}"[..16];
    private readonly List<string> _tables = [];

    private TableClient Table(string name)
    {
        var table = _service.GetTableClient(_prefix + name);
        table.CreateIfNotExists();
        if (!_tables.Contains(name)) _tables.Add(name);
        return table;
    }

    private TableUserStore Users()
        => new(Table("Users"), Table("Emails"), Table("Logins"), Table("ExtIds"), Table("First"), Table("Last"),
            EnvPartitioner.Live);

    private TableMfaStore Mfa() => new(Table("Mfa"), Table("Challenges"), Table("WebAuthn"), EnvPartitioner.Live);

    private TableGrantStore Grants()
        => new(Table("Grants"), Table("BySubject"), Table("ByExpiry"), EnvPartitioner.Live,
            NullLogger<TableGrantStore>.Instance);

    private TableOrganizationMembershipStore Memberships()
        => new(Table("Members"), Table("UserOrgs"), EnvPartitioner.Live);

    private TableUserProvisionStore Provisions() => new(Table("Provisions"), EnvPartitioner.Live);

    private static AuthUser NewUser(string id, string email) => new()
    {
        Id = id, Email = email, NormalizedEmail = email.ToUpperInvariant(), FirstName = "Grace", LastName = "Hopper",
        CreatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>The account and what is filed under it, keyed as an earlier version keyed them: by the id itself.</summary>
    private async Task SeedAsync()
    {
        var user = NewUser(StandIn, Email);
        user.ExternalId = "ext-1";
        await Users().CreateAsync(user);
        await Users().SetExternalIdAsync(StandIn, "scim-client", "ext-1");
        await Users().AddLoginAsync(new ExternalLoginInfo { UserId = StandIn, Provider = "oidc", ProviderKey = "up-1" });
        await Mfa().CreateCredentialAsync(new MfaCredential { Id = "c1", UserId = StandIn, Type = MfaCredentialType.Totp });
        await Grants().StoreAsync(new PersistedGrant
        {
            Key = "grant-1", Type = "refresh_token", ClientId = "client", Data = "{}", SubjectId = StandIn,
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        await Memberships().UpsertAsync(new OrganizationMembership { OrganizationId = Org, UserId = StandIn });
        await Provisions().StoreAsync(new UserProvision { UserId = StandIn, AppId = "app" });

        foreach (var name in _tables)
        {
            var table = Table(name);
            var rows = new List<TableEntity>();
            await foreach (var row in table.QueryAsync<TableEntity>()) rows.Add(row);
            foreach (var row in rows)
            {
                var moved = new TableEntity(
                    row.PartitionKey.Replace(StandIn, Id, StringComparison.Ordinal),
                    row.RowKey.Replace(StandIn, Id, StringComparison.Ordinal));
                foreach (var (column, value) in row)
                    if (column is not ("odata.etag" or "PartitionKey" or "RowKey" or "Timestamp"))
                        moved[column] = value is string text ? text.Replace(StandIn, Id, StringComparison.Ordinal) : value;

                await table.UpsertEntityAsync(moved, TableUpdateMode.Replace);
                if (moved.PartitionKey != row.PartitionKey || moved.RowKey != row.RowKey)
                    await table.DeleteEntityAsync(row.PartitionKey, row.RowKey);
            }
        }
    }

    private async Task<List<string>> RowsAsync()
    {
        var rows = new List<string>();
        foreach (var name in _tables)
            await foreach (var row in Table(name).QueryAsync<TableEntity>())
                rows.Add($"{name}: {row.PartitionKey} / {row.RowKey}");
        return rows;
    }

    [Fact]
    public async Task TheAccount_IsFoundByIdAddressAndSearch_WithWhatIsFiledUnderIt()
    {
        await SeedAsync();

        Assert.Equal(Id, (await Users().GetAsync(Id))?.Id);
        Assert.Equal(Id, (await Users().FindByEmailAsync(Email))?.Id);
        foreach (var query in new[] { Id, Email, "Grace", "Hopper" })
            Assert.Equal(Id, Assert.Single(await Users().SearchAsync(query)).Id);
        Assert.Equal(Id, (await Users().FindByExternalIdAsync("scim-client", "ext-1"))?.Id);
        Assert.Equal(Id, (await Users().FindLoginAsync("oidc", "up-1"))?.UserId);
        Assert.Single(await Users().GetLoginsAsync(Id));
        Assert.Equal(Id, Assert.Single(await Mfa().GetCredentialsAsync(Id)).UserId);
        Assert.Equal(Id, Assert.Single(await Grants().GetBySubjectAsync(Id)).SubjectId);
        Assert.NotNull(await Memberships().GetAsync(Org, Id));
        Assert.Single(await Memberships().ListByUserAsync(Id));
        Assert.Single(await Provisions().GetByUserAsync(Id));
    }

    [Fact]
    public async Task ASecondAccountWithItsAddress_IsRefused()
    {
        await SeedAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Users().CreateAsync(NewUser(Guid.NewGuid().ToString("N"), Email)));
        Assert.Equal(Id, (await Users().FindByEmailAsync(Email))?.Id);
    }

    [Fact]
    public async Task DeletingIt_LeavesNoRow()
    {
        await SeedAsync();

        await Mfa().DeleteAllCredentialsAsync(Id);
        await Grants().RemoveAllBySubjectAsync(Id);
        await Memberships().DeleteAsync(Org, Id);
        await Provisions().RemoveAllByUserAsync(Id);
        // The store does not know which clients named it, so their rows are removed by name, as a directory's delete does.
        await Users().RemoveExternalIdAsync(Id, "scim-client", "ext-1");
        await Users().DeleteAsync(Id);

        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task AnIdTheTableRefuses_TheIdReadingLikeItsEncoding_AndItsKey_AreThreeAccounts()
    {
        string[] ids = ["a/b", Id, TableKey.ForUserId("a/b")];
        for (var i = 0; i < ids.Length; i++)
            await Users().CreateAsync(NewUser(ids[i], $"{i}@example.com"));

        for (var i = 0; i < ids.Length; i++)
        {
            Assert.Equal($"{i}@example.com", (await Users().GetAsync(ids[i]))?.Email);
            Assert.Equal(ids[i], (await Users().FindByEmailAsync($"{i}@example.com"))?.Id);
        }

        var listed = new List<string>();
        await foreach (var id in Users().EnumerateUserIdsAsync()) listed.Add(id);
        Assert.Equal(ids.Order(StringComparer.Ordinal), listed.Order(StringComparer.Ordinal));

        await Users().DeleteAsync("a/b");
        Assert.Null(await Users().GetAsync("a/b"));
        Assert.Equal(Id, (await Users().GetAsync(ids[1]))?.Id);
        Assert.Equal(ids[2], (await Users().GetAsync(ids[2]))?.Id);
    }
}
