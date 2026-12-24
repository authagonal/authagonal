using Authagonal.Core.Services;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>A configured provisioning app that could never be called is refused when the host starts.</summary>
public sealed class ProvisioningTimeoutCheckTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task ATryTimeoutThatIsNotPositive_IsRefusedAtStart(string seconds)
    {
        await using var factory = HostReadingAppsFromConfiguration(seconds);

        var refused = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());

        Assert.Contains($"ProvisioningApps:billing:TryTimeoutSeconds is {seconds}.", refused.Message);
    }

    [Theory]
    [InlineData("5")]
    [InlineData(null)]
    public async Task ATryTimeoutThatIsPositiveOrUnset_Starts(string? seconds)
    {
        await using var factory = HostReadingAppsFromConfiguration(seconds);

        _ = factory.CreateClient();
    }

    private static AuthagonalTestFactory HostReadingAppsFromConfiguration(string? seconds)
    {
        var factory = new AuthagonalTestFactory
        {
            ConfigureServices = services =>
                services.AddScoped<IProvisioningAppProvider, ConfigProvisioningAppProvider>(),
        };
        factory.Configuration["ProvisioningApps:billing:CallbackUrl"] = "https://billing.test/provisioning";
        factory.Configuration["ProvisioningApps:billing:TryTimeoutSeconds"] = seconds;
        return factory;
    }
}
