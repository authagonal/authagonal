using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;
using static Authagonal.Tests.Infrastructure.MovedAddressHost;

namespace Authagonal.Tests;

/// <summary>What a company sign-in is told when its account is moved or switched off while it is under way.</summary>
public sealed class MovedDuringSignInTests
{
    // Where the domain is routed to a company sign-in a password reset is no way in, and the administrator is.
    [Theory]
    [InlineData("oidc", true, "address_changed_contact_admin")]
    [InlineData("oidc", false, "address_changed")]
    [InlineData("saml", true, "address_changed_contact_admin")]
    [InlineData("saml", false, "address_changed")]
    public async Task AnAccountMovedDuringItsOwnCompanySignIn_IsToldWhereToGo(string kind, bool routed, string code)
    {
        await using var host = await MovedAddressHost.StartAsync();
        var userId = await host.CreateAsync("tenant");
        await host.OrganizationAsync(verified: true);
        var connection = await host.ConnectionAsync(kind, Acme, "acme.test");
        Assert.Equal("/", await host.FederateAsync(host.Browser(), kind, connection, AdasSubject, Ada));
        // An organization's connection takes no route; a tenant's takes the whole domain it lists.
        if (routed)
            await host.ConnectionAsync("oidc", null, "acme.test");

        var reads = 0;
        host.OnUserCall = async (method, _) =>
        {
            // The first read finds the login's account; the second is the one before its membership is bound.
            if (method != nameof(IUserStore.GetAsync) || ++reads != 2) return;
            host.OnUserCall = null;
            await host.MoveAsync("put", userId, Grace);
        };
        var browser = host.Browser();

        var landing = await host.FederateAsync(browser, kind, connection, AdasSubject, Ada);

        Assert.Null(host.OnUserCall);
        Assert.Contains($"error={code}&", landing, StringComparison.Ordinal);
        Assert.False(await HasSessionAsync(browser));
        // Refused by the sign-in that was under way, not by one that found the account already moved.
        Assert.Contains(host.Factory.LogSink.Messages, m => m.Contains("its address was changed meanwhile"));
    }

    [Theory]
    [InlineData("oidc", "moved, routed", "address_changed_contact_admin")]
    [InlineData("oidc", "moved, not routed", "address_changed")]
    [InlineData("oidc", "deactivated", "account_disabled")]
    [InlineData("saml", "moved, routed", "address_changed_contact_admin")]
    [InlineData("saml", "moved, not routed", "address_changed")]
    [InlineData("saml", "deactivated", "account_disabled")]
    public async Task AChangeLandingAsTheLoginIsLinked_IsAnsweredAsItIsElsewhere(string kind, string change, string code)
    {
        await using var host = await MovedAddressHost.StartAsync();
        var userId = await host.CreateAsync("tenant");
        // A tenant's connection takes the route of the domain it lists, and may adopt the directory's account.
        var connection = await host.ConnectionAsync(kind, null, "acme.test");

        var linked = false;
        host.OnUserCall = async (method, _) =>
        {
            if (method == nameof(IUserStore.AddLoginAsync)) linked = true;
            // The read after the link.
            if (!linked || method != nameof(IUserStore.GetAsync)) return;
            host.OnUserCall = null;
            if (change == "moved, not routed")
                await host.LeaveThePasswordAsync();
            await ChangeUnderWayAsync(host, userId, change);
        };
        var browser = host.Browser();

        var landing = await host.FederateAsync(browser, kind, connection, AdasSubject, Ada);

        Assert.Null(host.OnUserCall);
        Assert.Contains($"error={code}&", landing, StringComparison.Ordinal);
        Assert.False(await HasSessionAsync(browser));
        // Only switched off, the account keeps the login.
        Assert.Equal(change == "deactivated" ? 1 : 0, (await host.LoginsAsync(userId)).Length);
    }

    [Theory]
    [InlineData("oidc", "moved, routed", "address_changed_contact_admin")]
    [InlineData("oidc", "moved, not routed", "address_changed")]
    [InlineData("oidc", "deactivated", "account_disabled")]
    [InlineData("saml", "moved, routed", "address_changed_contact_admin")]
    [InlineData("saml", "moved, not routed", "address_changed")]
    [InlineData("saml", "deactivated", "account_disabled")]
    public async Task AChangeLandingAsTheMembershipIsBound_IsAnsweredAsItIsElsewhere(string kind, string change, string code)
    {
        await using var host = await MovedAddressHost.StartAsync();
        var userId = await host.CreateAsync("tenant");
        await host.OrganizationAsync(verified: true);
        var connection = await host.ConnectionAsync(kind, Acme, "acme.test");
        Assert.Equal("/", await host.FederateAsync(host.Browser(), kind, connection, AdasSubject, Ada));
        if (change == "moved, routed")
            await host.ConnectionAsync("oidc", null, "acme.test");
        var memberships = host.Factory.OrganizationMembershipStore;
        await memberships.DeleteAsync(Acme, userId);

        var reads = 0;
        var bound = false;
        host.OnUserCall = async (method, _) =>
        {
            // The first read finds the login's account, the second is the one before the binding, the third after it.
            if (method != nameof(IUserStore.GetAsync) || ++reads != 3) return;
            host.OnUserCall = null;
            bound = await memberships.GetAsync(Acme, userId) is not null;
            await ChangeUnderWayAsync(host, userId, change);
        };
        var browser = host.Browser();

        var landing = await host.FederateAsync(browser, kind, connection, AdasSubject, Ada);

        Assert.Null(host.OnUserCall);
        Assert.True(bound);
        Assert.Contains($"error={code}&", landing, StringComparison.Ordinal);
        Assert.False(await HasSessionAsync(browser));
        Assert.Null(await memberships.GetAsync(Acme, userId));
    }

    private static Task ChangeUnderWayAsync(MovedAddressHost host, string userId, string change) =>
        change == "deactivated"
            ? host.ChangeAsync(userId, account => account.IsActive = false)
            : host.MoveAsync("put", userId, Grace);
}
