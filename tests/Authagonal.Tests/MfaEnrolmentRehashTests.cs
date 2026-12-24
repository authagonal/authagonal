using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

public sealed class MfaEnrolmentRehashTests
{
    [Fact]
    public async Task A_sign_in_that_still_has_to_enrol_does_not_claim_a_rehash_it_did_not_store()
    {
        await using var factory = new AuthagonalTestFactory();
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.SeedTestDataAsync();
        var user = await factory.SeedTestUserAsync();
        var legacy = BCrypt.Net.BCrypt.HashPassword("Test1234!", workFactor: 4);
        user.PasswordHash = legacy;
        user.MfaEnabled = true;
        await factory.UserStore.UpdateAsync(user);

        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(body.GetProperty("mfaSetupRequired").GetBoolean(), body.ToString());
        Assert.Equal(legacy, (await factory.UserStore.GetAsync(user.Id))!.PasswordHash);
        Assert.DoesNotContain(factory.LogSink.Messages, m => m.StartsWith("Password rehashed", StringComparison.Ordinal));
    }
}
