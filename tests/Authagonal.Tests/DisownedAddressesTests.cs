using Authagonal.Server.Services;
using Microsoft.Extensions.Time.Testing;

namespace Authagonal.Tests;

public sealed class DisownedAddressesTests
{
    private static readonly DisownedAddresses.SignIn SignIn = new("tenant", "live", "connection", "subject", "a@acme.com");

    [Fact]
    public void ADisownedSignIn_IsHeldForAnHour()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var disowned = new DisownedAddresses(clock);
        disowned.Remember(SignIn);

        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.True(disowned.Holds(SignIn));
        Assert.False(disowned.Holds(SignIn with { TenantId = "another" }));
        Assert.False(disowned.Holds(SignIn with { Env = "staging" }));

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(disowned.Holds(SignIn));
    }

    [Fact]
    public void WhatDoesNotFit_IsNotHeld()
    {
        using var disowned = new DisownedAddresses();
        for (var i = 0; i < 10_000; i++)
            disowned.Remember(SignIn with { Subject = $"{i}" });

        disowned.Remember(SignIn);

        Assert.False(disowned.Holds(SignIn));
        Assert.True(disowned.Holds(SignIn with { Subject = "0" }));
    }
}
