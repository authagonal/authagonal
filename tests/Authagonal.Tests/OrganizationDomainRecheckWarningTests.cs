using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Authagonal.Tests;

/// <summary>A miss the organization's row has no room for is warned about by the domain it was about.</summary>
public sealed class OrganizationDomainRecheckWarningTests
{
    [Fact]
    public async Task AMissTheRowHasNoRoomFor_NamesItsDomain_UpToTenInARun_ThenCountsTheRest()
    {
        var inner = new WritableOrganizationStore();
        await inner.UpsertAsync(HealthyMonth.Seed(13));
        var log = new Warnings();
        var operations = new OrganizationOperations(
            new NoRoom(inner), new WritableOrganizationMembershipStore(), new InMemoryUserStore(),
            new RecordingAuditLogger(), new FakeTxtResolver(), log, timeProvider: new FakeTimeProvider(HealthyMonth.Start));

        var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(13, result.Failed);
        // The stamp is refused too, and says so in a warning of its own.
        var warnings = log.Messages.Where(m => m.Contains("no room in the store to record that")).ToList();
        Assert.Equal(11, warnings.Count);
        for (var i = 0; i < 10; i++)
        {
            Assert.Contains(HealthyMonth.Name(i), warnings[i]);
            Assert.Contains("does not lapse", warnings[i]);
        }

        Assert.Contains(" 3 more", warnings[10]);
        Assert.All(warnings, warning =>
        {
            Assert.Contains(HealthyMonth.Id, warning);
            Assert.Contains("Remove domains", warning);
            Assert.DoesNotContain("metadata", warning, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("branding", warning, StringComparison.OrdinalIgnoreCase);
        });
    }

    /// <summary>Refuses every change as one that would not fit.</summary>
    private sealed class NoRoom(WritableOrganizationStore inner) : IOrganizationStore
    {
        public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, ct);

        public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
            inner.GetBySlugAsync(slug, ct);

        public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task UpsertAsync(Organization organization, CancellationToken ct = default) =>
            throw new StoreItemTooLargeException("no room");

        public async Task<bool> TryUpdateAsync(
            string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
        {
            var copy = JsonSerializer.Deserialize<Organization>(
                JsonSerializer.Serialize(await inner.GetAsync(organizationId, ct)))!;
            return change(copy) ? throw new StoreItemTooLargeException("too large") : false;
        }

        public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, ct);
    }

    private sealed class Warnings : ILogger<OrganizationOperations>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Messages.Add(formatter(state, exception));
        }
    }
}
