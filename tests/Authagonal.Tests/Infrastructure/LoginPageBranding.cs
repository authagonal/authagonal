using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// Which app a login page would be branded as, so a test of a link or a landing can follow it to what the
/// person sees rather than stop at its query.
/// </summary>
public static class LoginPageBranding
{
    /// <summary>The app name of every host in these tests, and of the page of a client with no set.</summary>
    public const string TenantAppName = "Acme";

    /// <summary>The app name in the set <see cref="NameClientAsync"/> gives a client.</summary>
    public const string SetAppName = "Reader";

    /// <summary>Makes sure of a client called <paramref name="clientId"/>, naming a set or none.</summary>
    public static async Task NameClientAsync(this AuthagonalTestFactory factory, string clientId, bool withSet)
    {
        await factory.BrandingSetStore.UpdateAsync(new BrandingSet
        {
            Name = "reader-set",
            BrandingJson = $$"""{"appName":"{{SetAppName}}","emailBg":"#000001","emailHeaderColor":"#000002"}""",
        });

        var client = await factory.ClientStore.GetAsync(clientId) ?? new OAuthClient { ClientId = clientId, ClientName = clientId };
        client.BrandingSet = withSet ? "reader-set" : null;
        await factory.ClientStore.UpsertAsync(client);
    }

    /// <summary>The app name on the login page at <paramref name="url"/>, a path or a whole URL of this host.</summary>
    public static async Task<string?> AppNameAtAsync(this AuthagonalTestFactory factory, string url)
    {
        var page = new Uri(new Uri(AuthagonalTestFactory.TestIssuer), url);
        Assert.StartsWith("/login", page.AbsolutePath);

        using var scope = factory.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Host = new HostString(page.Authority);
        context.Request.Path = page.AbsolutePath;
        context.Request.QueryString = new QueryString(page.Query);

        var payload = await scope.ServiceProvider.GetRequiredService<LoginBootPayloadBuilder>()
            .BuildAsync(context.Request, new() { ["appName"] = TenantAppName }, turnstileSiteKey: null, CancellationToken.None);
        return payload.Branding["appName"]?.GetValue<string>();
    }

    /// <summary>
    /// The query of <paramref name="url"/>, in its order, decoded: what a test compares whole, so that a value
    /// nobody expected fails it too.
    /// </summary>
    public static (string Name, string Value)[] QueryOf(string url)
    {
        var at = url.IndexOf('?');
        return at < 0
            ? []
            : url[(at + 1)..].Split('&').Select(p => p.Split('=', 2))
                .Select(p => (p[0], Uri.UnescapeDataString(p[1].Replace('+', ' ')))).ToArray();
    }
}
