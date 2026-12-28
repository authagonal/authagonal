using Authagonal.Core.Clustering;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Services;

/// <summary>
/// Runs <see cref="OrganizationOperations.RevalidateDomainsAsync"/> on the leader every
/// <see cref="OrganizationDomainRecheckOptions.SweepIntervalMinutes"/>.
/// </summary>
internal sealed class OrganizationDomainRecheckService(
    IServiceScopeFactory scopeFactory,
    ILeaderElection election,
    IOptions<OrganizationDomainRecheckOptions> options,
    ILogger<OrganizationDomainRecheckService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    // Where the next run carries on when one stopped at its lookup limit. Lost on restart, which only means
    // starting from the first organisation again: what is due is recorded on each domain.
    private string? _cursor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation(
                "The scheduled re-check of verified organization domains is switched off "
                + "(Organizations:DomainRecheck:Enabled).");
            return;
        }

        var clock = timeProvider ?? TimeProvider.System;
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(options.Value.DelayMinutes), clock, stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.Value.SweepIntervalMinutes), clock);
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        if (!election.IsLeader) return;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var organizations = scope.ServiceProvider.GetRequiredService<OrganizationOperations>();
            var result = await organizations.RevalidateDomainsAsync(options.Value, _cursor, ct);
            _cursor = result.NextCursor;

            if (result.Lookups > 0)
            {
                logger.LogInformation(
                    "Organization domain re-check: {Lookups} looked up, {Missed} not finding their record, "
                    + "{Lapsed} lapsed, {Recovered} recovered, {Failed} not completed.",
                    result.Lookups, result.Missed, result.Lapsed, result.Recovered, result.Failed);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // A page that cannot be read would otherwise be where every later run starts, and the organisations
            // before it would not be checked again until a restart.
            _cursor = null;
            logger.LogError(ex, "The re-check of verified organization domains failed; it runs again later.");
        }
    }
}
