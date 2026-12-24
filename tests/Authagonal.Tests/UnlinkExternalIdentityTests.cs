using System.Net;
using System.Net.Http.Headers;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// <c>DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}</c> removes the one link the path names.
/// </summary>
/// <remarks>
/// Kestrel puts the request target as sent in <see cref="IHttpRequestFeature.RawTarget"/>; TestServer leaves it
/// empty. So the client names the target in a header and a startup filter puts it where Kestrel would.
/// </remarks>
public sealed class UnlinkExternalIdentityTests : IAsyncLifetime
{
    private const string RawTargetHeader = "X-Test-Raw-Target";

    private sealed class RawTargetAsSent : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, rest) =>
            {
                if (context.Request.Headers.TryGetValue(RawTargetHeader, out var target))
                    context.Features.Get<IHttpRequestFeature>()!.RawTarget = target.ToString();
                return rest(context);
            });
            next(app);
        };
    }

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private bool _listingFails;

    public async Task InitializeAsync()
    {
        _factory.OverrideStores = services =>
        {
            services.AddSingleton<IStartupFilter, RawTargetAsSent>();
            // As a store does when one of the user's links no longer decrypts: listing them fails as a whole.
            services.AddSingleton(Intercept<IUserStore>.Around(_factory.UserStore, (method, _, call) =>
                _listingFails && method.Name == nameof(IUserStore.GetLoginsAsync)
                    ? Task.FromException<IReadOnlyList<ExternalLoginInfo>>(new InvalidOperationException("cannot decrypt"))
                    : call()));
        };
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private static string PathTo(string userId, string provider, string subject) =>
        $"/api/v1/profile/{userId}/identities/{Uri.EscapeDataString(provider)}/{Uri.EscapeDataString(subject)}";

    private async Task<HttpResponseMessage> UnlinkAsync(string path, string? rawTarget)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, path);
        if (rawTarget is not null)
            request.Headers.Add(RawTargetHeader, rawTarget);
        return await _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> UnlinkAsync(string userId, string provider, string subject)
        => UnlinkAsync(PathTo(userId, provider, subject), PathTo(userId, provider, subject));

    private async Task<string> UserWithAsync(string email, params (string Provider, string Subject)[] links)
    {
        var user = await _factory.SeedTestUserAsync(email: email);
        foreach (var (provider, subject) in links)
        {
            await _factory.UserStore.AddLoginAsync(new ExternalLoginInfo
            {
                UserId = user.Id, Provider = provider, ProviderKey = subject,
            });
        }
        return user.Id;
    }

    [Theory]
    [InlineData("google", "auth0/abc123")]
    [InlineData("google", "https://idp.example/users/7")]
    [InlineData("google", "literal%2Fpercent")]
    [InlineData("saml/acme", "abc123")]
    [InlineData("saml/acme", "auth0/abc123")]
    [InlineData("literal%2Fprovider", "auth0/abc123")]
    public async Task UnlinkExternalIdentity_RemovesASubjectHoldingASlash(string provider, string subject)
    {
        var userId = await UserWithAsync("unlink-slash@example.com", (provider, subject));

        var response = await UnlinkAsync(userId, provider, subject);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(userId));
    }

    [Fact]
    public async Task ALinkThatCannotBeListed_DoesNotStopAnotherBeingUnlinked()
    {
        var userId = await UserWithAsync("unreadable@example.com", ("google", "good"), ("google", "bad"));
        _listingFails = true;

        var response = await UnlinkAsync(userId, "google", "good");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(await _factory.UserStore.FindLoginAsync("google", "good"));
        Assert.NotNull(await _factory.UserStore.FindLoginAsync("google", "bad"));
    }

    [Fact]
    public async Task AnotherUsersLink_IsLeftAlone()
    {
        var mine = await UserWithAsync("a@example.com");
        var theirs = await UserWithAsync("b@example.com", ("google", "a/b"));

        var response = await UnlinkAsync(mine, "google", "a/b");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(theirs, (await _factory.UserStore.FindLoginAsync("google", "a/b"))?.UserId);
    }

    [Theory]
    [InlineData("a/b", "a%2Fb")]
    [InlineData("a%2Fb", "a/b")]
    public async Task OfASlashAndALiteralPercent2F_OnlyTheOneAskedForIsRemoved(string asked, string other)
    {
        var userId = await UserWithAsync("twins@example.com", ("google", asked), ("google", other));

        var response = await UnlinkAsync(userId, "google", asked);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var left = Assert.Single(await _factory.UserStore.GetLoginsAsync(userId));
        Assert.Equal(other, left.ProviderKey);
    }

    /// <summary>A target in absolute form, with a query, a trailing slash or lower-case escapes, still says which.</summary>
    [Theory]
    [InlineData("http://localhost{0}/google/a%252Fb")]
    [InlineData("{0}/google/a%252Fb?trace=x/y")]
    [InlineData("{0}/google/a%252Fb/")]
    [InlineData("{0}/google/a%252fb")]
    public async Task TheRequestTarget_IsReadInWhateverFormItArrives(string target)
    {
        var subject = target.Contains("%252f") ? "a%2fb" : "a%2Fb";
        var userId = await UserWithAsync("forms@example.com", ("google", subject));

        var response = await UnlinkAsync(
            PathTo(userId, "google", subject), string.Format(target, $"/api/v1/profile/{userId}/identities"));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(userId));
    }

    /// <summary>With no target, or one naming something routing did not match, the route values are what is left.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("/")]
    [InlineData("/gateway/rewritten/elsewhere")]
    public async Task ATargetThatDoesNotAgreeWithTheRoute_IsNotBelieved(string? rawTarget)
    {
        var userId = await UserWithAsync("proxied@example.com", ("google", "a/b"));

        var response = await UnlinkAsync(PathTo(userId, "google", "a/b"), rawTarget);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(userId));
    }
}
