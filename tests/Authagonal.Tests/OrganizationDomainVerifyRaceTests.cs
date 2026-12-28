using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// What is changed while <c>verify</c> is at work stands: it writes into the organization as it is stored by then,
/// and only for the claim whose record it looked up.
/// </summary>
public sealed class OrganizationDomainVerifyRaceTests
{
    private const string Domain = "acme.com";

    private readonly CopyingStore _orgs = new();
    private readonly Resolver _dns = new();

    private OrganizationOperations Operations() => new(
        _orgs, new WritableOrganizationMembershipStore(), new InMemoryUserStore(), new RecordingAuditLogger(),
        _dns, NullLogger<OrganizationOperations>.Instance);

    private Task SeedAsync(string token = "", DateTimeOffset? verifiedAt = null) => _orgs.UpsertAsync(new Organization
    {
        Id = "org-a",
        Slug = "org-a",
        DisplayName = "Acme",
        Domains = [new OrganizationDomain { Domain = Domain, VerificationToken = token, VerifiedAt = verifiedAt }],
    });

    private async Task EditAsync(Action<Organization> edit)
    {
        var org = (await _orgs.GetAsync("org-a"))!;
        edit(org);
        await _orgs.UpsertAsync(org);
    }

    private Task<OperationResult<OrganizationDomainDto>> VerifyAsync() =>
        Operations().VerifyDomainAsync("org-a", Domain, "admin", default);

    [Fact]
    public async Task ADisableMadeWhileTheHoldersAreListed_Stands()
    {
        await SeedAsync();
        _orgs.WhileListing = () => EditAsync(o => o.Enabled = false);

        var result = await VerifyAsync();

        Assert.Equal("verification_failed", result.Error);
        var stored = (await _orgs.GetAsync("org-a"))!;
        Assert.False(stored.Enabled);
        Assert.NotEqual("", stored.Domains.Single().VerificationToken);
    }

    [Fact]
    public async Task ADomainRemovedWhileTheHoldersAreListed_StaysRemoved()
    {
        await SeedAsync();
        _orgs.WhileListing = () => EditAsync(o => o.Domains.Clear());

        var result = await VerifyAsync();

        Assert.Equal("domain_not_found", result.Error);
        Assert.Empty((await _orgs.GetAsync("org-a"))!.Domains);
    }

    [Fact]
    public async Task AnOrganizationDeletedWhileTheHoldersAreListed_StaysDeleted()
    {
        await SeedAsync();
        _orgs.WhileListing = () => _orgs.DeleteAsync("org-a");

        var result = await VerifyAsync();

        Assert.Equal("organization_not_found", result.Error);
        Assert.Null(await _orgs.GetAsync("org-a"));
    }

    [Fact]
    public async Task ATokenStoredMeanwhile_IsTheOneLookedUp()
    {
        await SeedAsync();
        _orgs.WhileListing = () => EditAsync(o => o.Domains.Single().VerificationToken = "stored");
        _dns.Answer = OrganizationDomainRecord.Value("stored");

        var result = await VerifyAsync();

        Assert.True(result.Succeeded, result.Error);
        var claim = (await _orgs.GetAsync("org-a"))!.Domains.Single();
        Assert.Equal("stored", claim.VerificationToken);
        Assert.NotNull(claim.VerifiedAt);
    }

    [Fact]
    public async Task AClaimRemovedAndAddedAgainDuringTheLookup_IsNotVerifiedByTheOldRecord()
    {
        await SeedAsync(token: "old");
        _dns.Answer = OrganizationDomainRecord.Value("old");
        _dns.WhileLookingUp = () => EditAsync(o => o.Domains.Single().VerificationToken = "new");

        var result = await VerifyAsync();

        Assert.Equal("verification_failed", result.Error);
        Assert.Contains(OrganizationDomainRecord.Value("new"), result.Message);
        var claim = (await _orgs.GetAsync("org-a"))!.Domains.Single();
        Assert.Null(claim.VerifiedAt);
        Assert.Null(claim.LastConfirmedAt);
    }

    [Fact]
    public async Task AddingAsVerified_ADisableMadeWhileTheHoldersAreListed_Stands()
    {
        await SeedAsync(token: "tok");
        _orgs.WhileListing = () => EditAsync(o => o.Enabled = false);

        var result = await Operations().AddDomainAsync("org-a", Domain, "admin", default, verified: true);

        Assert.True(result.Succeeded, result.Error);
        var stored = (await _orgs.GetAsync("org-a"))!;
        Assert.False(stored.Enabled);
        Assert.NotNull(stored.Domains.Single().VerifiedAt);
        Assert.Equal("", stored.Domains.Single().VerificationToken);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("deleted")]
    public async Task AnEditLandingBetweenTheResultsReadAndItsWrite_Stands(string edit)
    {
        await SeedAsync(token: "tok");
        _dns.Answer = OrganizationDomainRecord.Value("tok");
        // Armed by the lookup, so that the write it lands in is the one that records the result.
        _dns.WhileLookingUp = () =>
        {
            _orgs.BetweenReadAndWrite = edit == "deleted"
                ? () => _orgs.DeleteAsync("org-a")
                : () => EditAsync(o => o.Enabled = false);
            return Task.CompletedTask;
        };

        var result = await VerifyAsync();

        Assert.Null(_orgs.BetweenReadAndWrite);
        var stored = await _orgs.GetAsync("org-a");
        if (edit == "deleted")
        {
            Assert.Null(stored);
            Assert.Equal("organization_not_found", result.Error);
            return;
        }

        Assert.False(stored!.Enabled);
        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(stored.Domains.Single().VerifiedAt);
    }

    [Fact]
    public async Task AClaimAddedAgainAsVerifiedDuringTheLookup_IsAnsweredAsVerified()
    {
        await SeedAsync(token: "old");
        _dns.Answer = OrganizationDomainRecord.Value("old");
        _dns.WhileLookingUp = () => EditAsync(o =>
        {
            var claim = o.Domains.Single();
            claim.VerificationToken = "";
            claim.VerifiedAt = DateTimeOffset.UtcNow;
        });

        var result = await VerifyAsync();

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Value!.Verified);
        Assert.Equal("", result.Value.RecordValue);
    }

    [Fact]
    public async Task ALapseLiftedByTheReCheckDuringTheLookup_IsAnsweredAsVerified_WithNothingMoreWritten()
    {
        await SeedAsync(token: "tok", verifiedAt: DateTimeOffset.UtcNow.AddDays(-30));
        await EditAsync(o => o.Domains.Single().LapsedAt = DateTimeOffset.UtcNow.AddDays(-1));
        _dns.Answer = OrganizationDomainRecord.Value("tok");
        // The lapse is lifted while this request looks the record up, and the row then takes no more.
        _dns.WhileLookingUp = async () =>
        {
            await EditAsync(o => o.Domains.Single().LapsedAt = null);
            _orgs.Full = true;
        };

        var result = await VerifyAsync();

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(result.Value!.LapsedAt);
        Assert.Null((await _orgs.GetAsync("org-a"))!.Domains.Single().LastConfirmedAt);
    }

    private sealed class Resolver : ITxtResolver
    {
        public string? Answer { get; set; }
        public Func<Task>? WhileLookingUp { get; set; }

        public async Task<IReadOnlyList<string>> ResolveTxtAsync(string name, CancellationToken ct = default)
        {
            if (WhileLookingUp is { } edit) await edit();
            return Answer is null ? [] : [Answer];
        }
    }

    // As a durable store does, hands out copies: an edit made to what was read is not stored until written.
    private sealed class CopyingStore : IOrganizationStore
    {
        private readonly WritableOrganizationStore _inner = new();

        /// <summary>Run once, during the next listing.</summary>
        public Func<Task>? WhileListing { get; set; }

        /// <summary>
        /// Run once, after the next read a write could go on and before that write: a <see cref="GetAsync"/>, or the
        /// read <see cref="TryUpdateAsync"/> makes for itself.
        /// </summary>
        public Func<Task>? BetweenReadAndWrite { get; set; }

        /// <summary>When set, every write is refused as too large.</summary>
        public bool Full { get; set; }

        private Func<Task>? Take()
        {
            var edit = BetweenReadAndWrite;
            BetweenReadAndWrite = null;
            return edit;
        }

        private static Organization Copy(Organization organization) =>
            JsonSerializer.Deserialize<Organization>(JsonSerializer.Serialize(organization))!;

        public async Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default)
        {
            var read = await _inner.GetAsync(organizationId, ct) is { } organization ? Copy(organization) : null;
            if (Take() is { } edit) await edit();
            return read;
        }

        public async Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            await _inner.GetBySlugAsync(slug, ct) is { } organization ? Copy(organization) : null;

        public async Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default)
        {
            IReadOnlyList<Organization> listed = [.. (await _inner.ListAsync(ct)).Select(Copy)];
            if (WhileListing is { } edit)
            {
                WhileListing = null;
                await edit();
            }

            return listed;
        }

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) =>
            Full ? throw new StoreItemTooLargeException("no room") : _inner.UpsertAsync(Copy(organization), ct);

        public Task<bool> TryUpdateAsync(
            string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
        {
            if (Full)
                return _inner.TryUpdateAsync(organizationId, organization =>
                    change(organization) ? throw new StoreItemTooLargeException("no room") : false, ct);
            if (Take() is not { } edit) return _inner.TryUpdateAsync(organizationId, change, ct);
            return _inner.TryUpdateAsync(organizationId, organization =>
            {
                var changed = change(organization);
                edit().GetAwaiter().GetResult();
                return changed;
            }, ct);
        }

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            _inner.DeleteAsync(organizationId, ct);
    }
}
