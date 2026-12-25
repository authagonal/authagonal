using Microsoft.Extensions.Logging.Abstractions;
using Authagonal.Server.Services;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A removal notes on the account what it takes off, wherever the store has room for the note: an account whose
/// custom attributes are nearly as large as the store takes still gets its organization back when added again.
/// </summary>
public abstract class OrganizationNoteRoomScenarios : IAsyncLifetime
{
    private const string Org = "org-a";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _admin = null!;

    protected IUserStore Accounts => _factory.Services.GetRequiredService<IUserStore>();

    /// <summary>A size, as JSON, that the store takes with room left for a removal's notes.</summary>
    protected virtual int NearlyFull => 31_900;

    /// <summary>A size the store takes that leaves no room for a note.</summary>
    protected virtual int Full => 32_700;

    /// <summary>Puts the store under test into the host, before it starts.</summary>
    protected virtual Task UseStoresAsync(AuthagonalTestFactory factory) => Task.CompletedTask;

    public virtual async Task InitializeAsync()
    {
        await UseStoresAsync(_factory);
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = Org, Slug = Org, DisplayName = Org, Enabled = true, CreatedAt = DateTimeOffset.UtcNow,
        });
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(client));
    }

    public virtual async Task DisposeAsync() => await _factory.DisposeAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAddBack_RestoresTheOrganization_OfAnAccountWithNearlyFullAttributes(bool nonAscii)
    {
        var userId = await MemberAsync(NearlyFull, nonAscii);

        await RemoveAsync(userId);
        Assert.Null((await Accounts.GetAsync(userId))!.OrganizationId);
        await AddAsync(userId);

        Assert.Equal(Org, (await Accounts.GetAsync(userId))!.OrganizationId);
    }

    [Fact]
    public async Task WithNoRoomForTheNote_TheRemovalStillHappens_AndAnAddBackRestoresNothing()
    {
        var userId = await MemberAsync(Full, nonAscii: false);

        await RemoveAsync(userId);
        var removed = (await Accounts.GetAsync(userId))!;
        Assert.Null(removed.OrganizationId);
        Assert.Equal(["filler"], removed.CustomAttributes.Keys);
        await AddAsync(userId);

        Assert.Null((await Accounts.GetAsync(userId))!.OrganizationId);
    }

    // A member whose custom attributes take exactly this many characters as JSON, as a store writes it.
    private async Task<string> MemberAsync(int size, bool nonAscii)
    {
        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = "full@example.com",
            NormalizedEmail = "FULL@EXAMPLE.COM",
            EmailConfirmed = true,
            OrganizationId = Org,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await Accounts.CreateAsync(user);
        await AddAsync(user.Id);

        var member = (await Accounts.GetAsync(user.Id))!;
        member.CustomAttributes = new() { ["filler"] = "" };
        var need = size - Size(member);
        // Each of these is written as a six-character escape.
        member.CustomAttributes["filler"] = nonAscii
            ? new string('é', need / 6) + new string('x', need % 6)
            : new string('x', need);
        Assert.Equal(size, Size(member));
        await Accounts.UpdateAsync(member);
        return user.Id;
    }

    private static int Size(AuthUser user) => JsonSerializer.Serialize(user.CustomAttributes).Length;

    private async Task AddAsync(string userId)
    {
        var response = await _admin.PostAsJsonAsync($"/api/v1/organizations/{Org}/members", new { userId });
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    private async Task RemoveAsync(string userId)
    {
        var response = await _admin.DeleteAsync($"/api/v1/organizations/{Org}/members/{userId}");
        Assert.True(response.StatusCode == HttpStatusCode.NoContent,
            $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }
}

public sealed class OrganizationNoteRoomTests : OrganizationNoteRoomScenarios;

public abstract class SqlOrganizationNoteRoomScenarios : OrganizationNoteRoomScenarios
{
    private SqlDataSource _source = null!;

    protected abstract SqlDataSource Source();

    protected override async Task UseStoresAsync(AuthagonalTestFactory factory)
    {
        _source = Source();
        var prefix = $"Nr{Guid.NewGuid():N}"[..12];
        var tables = await _source.EnsureTablesAsync(
            [.. new[] { "Users", "Emails", "Logins", "ExtIds" }.Select(name => prefix + name)]);
        factory.UserStoreOverride = new SqlUserStore(tables[prefix + "Users"], tables[prefix + "Emails"],
            tables[prefix + "Logins"], tables[prefix + "ExtIds"], null, null, EnvPartitioner.Live);
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _source.DisposeAsync();
    }
}

public sealed class SqliteOrganizationNoteRoomTests : SqlOrganizationNoteRoomScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Sqlite();
}

[Collection("Postgres")]
public sealed class PostgresOrganizationNoteRoomTests(PostgresFixture postgres) : SqlOrganizationNoteRoomScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Postgres(postgres.ConnectionString);
}

[Collection("Dynamo")]
public sealed class DynamoOrganizationNoteRoomTests(DynamoFixture dynamo) : OrganizationNoteRoomScenarios
{
    protected override async Task UseStoresAsync(AuthagonalTestFactory factory)
    {
        var db = dynamo.CreateClient();
        var prefix = $"nr{Guid.NewGuid():N}"[..16];
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        factory.UserStoreOverride = new DynamoUserStore(await T("Users"), await T("Emails"), await T("Logins"),
            await T("ExtIds"), null, null, EnvPartitioner.Live);
    }
}

[Collection("Azurite")]
public sealed class AzureOrganizationNoteRoomTests(AzuriteFixture azurite) : OrganizationNoteRoomScenarios
{
    protected override Task UseStoresAsync(AuthagonalTestFactory factory)
    {
        factory.UserStoreOverride = AzureStores.UserStore(azurite.ConnectionString, $"nr{Guid.NewGuid():N}"[..16]);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Azure Table with a field cipher: what is stored is longer than what it protects, so there is less room.
/// </summary>
[Collection("Azurite")]
public sealed class CipheredAzureOrganizationNoteRoomTests(AzuriteFixture azurite) : OrganizationNoteRoomScenarios
{
    protected override int NearlyFull => 23_500;

    // Stored, this is just inside the 32,768 characters a property holds; with a note it would not be.
    protected override int Full => 24_450;

    protected override Task UseStoresAsync(AuthagonalTestFactory factory)
    {
        factory.UserStoreOverride = AzureStores.UserStore(
            azurite.ConnectionString, $"nc{Guid.NewGuid():N}"[..16], new SealingCipher());
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AnAccountBeingCreated_IsNotedOnlyWhereTheCipherLeavesRoom()
    {
        // Built by a first sign-in and not yet read from the store, so nothing has said what room there is.
        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = "new@example.com",
            NormalizedEmail = "NEW@EXAMPLE.COM",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        user.CustomAttributes["filler"] = new string('x', Full - JsonSerializer.Serialize(
            new Dictionary<string, string> { ["filler"] = "" }).Length);

        FederatedAdoptionReset.RememberCreated(user, NullLogger.Instance);
        await Accounts.CreateAsync(user);

        Assert.Equal(["filler"], (await Accounts.GetAsync(user.Id))!.CustomAttributes.Keys);
    }

    // Lengthens as an authenticated cipher that answers in base64 does: a nonce and a tag, then four characters
    // for every three bytes.
    private sealed class SealingCipher : IFieldCipher
    {
        private const string Sealed = "vault:v1:";

        public Task<string> ProtectAsync(string plaintext, CancellationToken ct = default) =>
            Task.FromResult(Sealed + Convert.ToBase64String([.. new byte[12], .. Encoding.UTF8.GetBytes(plaintext), .. new byte[16]]));

        public Task<string> ResolveAsync(string stored, CancellationToken ct = default) =>
            Task.FromResult(stored.StartsWith(Sealed, StringComparison.Ordinal)
                ? Encoding.UTF8.GetString(Convert.FromBase64String(stored[Sealed.Length..])[12..^16])
                : stored);
    }
}
