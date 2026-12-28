using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Time.Testing;
using Xunit.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// The jitter puts about half the gaps between two checks above the interval, so a grace period no longer than the
/// interval must not take those for checks that stopped: the count would start again and the lapse come much later.
/// </summary>
public sealed class OrganizationDomainRecheckGapTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1, 24)]
    [InlineData(7, 168)]
    public async Task EveryRemovedRecordLapses_WithinTheGracePeriodPlusTwoIntervals(int graceDays, int intervalHours)
    {
        const int claims = 300;
        var store = new WritableOrganizationStore();
        await store.UpsertAsync(HealthyMonth.Seed(claims));
        var clock = new FakeTimeProvider(HealthyMonth.Start);
        var operations = HealthyMonth.Operations(store, new FakeTxtResolver(), clock);
        var options = new OrganizationDomainRecheckOptions { GraceDays = graceDays, IntervalHours = intervalHours };
        var bound = TimeSpan.FromDays(graceDays) + 2 * TimeSpan.FromHours(intervalHours);

        // Swept hourly for three times as long as the bound allows.
        for (var at = TimeSpan.Zero; at <= 3 * bound; at += TimeSpan.FromHours(1))
        {
            await operations.RevalidateDomainsAsync(options, null, default);
            clock.Advance(TimeSpan.FromHours(1));
        }

        var checkedClaims = (await store.GetAsync(HealthyMonth.Id))!.Domains;
        var restarted = checkedClaims.Count(d => d.FirstMissedAt != HealthyMonth.Start);
        var lapsed = checkedClaims.Where(d => d.LapsedAt is not null).ToList();
        var slowest = lapsed.Count == 0 ? TimeSpan.Zero : lapsed.Max(d => d.LapsedAt!.Value - HealthyMonth.Start);
        output.WriteLine(
            $"grace {graceDays}d, every {intervalHours}h: {lapsed.Count} of {claims} lapsed, the slowest "
            + $"{slowest.TotalHours:F0}h after the first miss, bound {bound.TotalHours:F0}h, {restarted} restarted");

        Assert.Equal(0, restarted);
        Assert.Equal(claims, lapsed.Count);
        Assert.True(slowest <= bound, $"slowest {slowest}, bound {bound}");
    }
}
