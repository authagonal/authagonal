using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The user fields a migration carries across (<c>PasswordChangeRequired</c>, <c>PhoneNumberConfirmed</c>)
/// are kept by the Azure user table as columns of the profile entity, against real Table semantics
/// (Azurite).
/// </summary>
[Collection("Azurite")]
public class AzureUserStoreMigratedFieldsTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private TableUserStore NewStore(string prefix, out TableClient users)
    {
        TableClient T(string name)
        {
            var c = _svc.GetTableClient($"{prefix}{name}");
            c.CreateIfNotExists();
            return c;
        }
        users = T("Users");
        return new TableUserStore(users, T("Emails"), T("Logins"), T("ExtIds"), null, null, EnvPartitioner.Live);
    }

    private static AuthUser User(string id, string email) => new()
    {
        Id = id,
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        PasswordHash = "hash",
        SecurityStamp = "stamp",
        FirstName = "Flo",
        IsActive = true,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task User_RoundTripsPasswordChangeRequiredAndPhoneNumberConfirmed()
    {
        var store = NewStore($"m{Guid.NewGuid():N}", out _);
        var user = User("pc1", "flags@example.com");
        user.PasswordChangeRequired = true;
        user.PhoneNumberConfirmed = true;
        await store.CreateAsync(user);

        var read = await store.GetAsync("pc1");
        Assert.NotNull(read);
        Assert.True(read!.PasswordChangeRequired);
        Assert.True(read.PhoneNumberConfirmed);

        read.PasswordChangeRequired = false;
        read.PhoneNumberConfirmed = false;
        await store.UpdateAsync(read);

        var cleared = await store.GetAsync("pc1");
        Assert.NotNull(cleared);
        Assert.False(cleared!.PasswordChangeRequired);
        Assert.False(cleared.PhoneNumberConfirmed);
        Assert.Equal("Flo", cleared.FirstName);
    }

    /// <summary>A profile row written before the two columns existed reads both as false.</summary>
    [Fact]
    public async Task A_row_written_before_the_columns_existed_reads_both_false()
    {
        var store = NewStore($"m{Guid.NewGuid():N}", out var users);
        await store.CreateAsync(User("old1", "old@example.com"));

        var row = (await users.GetEntityAsync<TableEntity>("old1", ProfileRowKey)).Value;
        row.Remove("PasswordChangeRequired");
        row.Remove("PhoneNumberConfirmed");
        await users.UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace);

        var read = await store.GetAsync("old1");
        Assert.NotNull(read);
        Assert.False(read!.PasswordChangeRequired);
        Assert.False(read.PhoneNumberConfirmed);
    }

    private const string ProfileRowKey = Authagonal.AzureProvider.Entities.UserEntity.ProfileRowKey;
}
