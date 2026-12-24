using Authagonal.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// Refuses to start on a configured provisioning app whose <c>TryTimeoutSeconds</c> is not a positive number: no
/// call to it could be made, so every sign-up and sign-in that provisions into it would fail instead.
/// </summary>
/// <remarks>
/// Only apps read from configuration. Those made through the admin API are kept between 5 and 300 seconds there.
/// The provider is resolved inside a scope, and one that cannot be resolved at start (a tenant-scoped host's) costs
/// the check and nothing else, as with <see cref="LegacySecretHashWarning"/>.
/// </remarks>
internal sealed class ProvisioningTimeoutCheck(
    IServiceProvider services,
    ILogger<ProvisioningTimeoutCheck> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        IReadOnlyList<ProvisioningApp> apps;
        try
        {
            using var scope = services.CreateScope();
            if (scope.ServiceProvider.GetService<IProvisioningAppProvider>() is not ConfigProvisioningAppProvider provider)
                return;
            apps = await provider.GetAppsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not check the provisioning apps' timeouts at startup");
            return;
        }

        var refused = apps.Where(a => a.TryTimeoutSeconds is <= 0).ToList();
        if (refused.Count == 0) return;

        throw new InvalidOperationException(
            string.Join(" ", refused.Select(a =>
                $"ProvisioningApps:{a.AppId}:TryTimeoutSeconds is {a.TryTimeoutSeconds}.")) +
            " It must be a positive number of seconds; remove it for the default of " +
            $"{ProvisioningCallbacks.DefaultTryTimeoutSeconds}.");
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
