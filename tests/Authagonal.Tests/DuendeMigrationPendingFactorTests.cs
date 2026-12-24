using Authagonal.Core.Models;
using Authagonal.Migration;

namespace Authagonal.Tests;

/// <summary>A set-up left unfinished in the target is not a factor of the user's own.</summary>
public partial class DuendeMigrationArchetypeTests
{
    [Theory]
    [InlineData("TOTP (pending)", MfaCredentialType.Totp, true)]
    [InlineData("WebAuthn (pending)", MfaCredentialType.WebAuthn, true)]
    [InlineData("Passkey", MfaCredentialType.WebAuthn, false)]
    public async Task An_upsert_that_turns_mfa_on_copies_past_an_unfinished_set_up(
        string name, MfaCredentialType type, bool copied)
    {
        var id = $"own-{type}-{copied}".ToLowerInvariant();
        var source = await SeedAsync($"OwnFactor_{type}_{copied}", conn => AddFactorUser(conn, id));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        await CreateTargetUser(stores, id, $"{id}@factor.test");
        await stores.Mfa.CreateCredentialAsync(new MfaCredential
        {
            Id = "own", UserId = id, Type = type, Name = name, SecretProtected = "x", CreatedAt = DateTimeOffset.UtcNow,
        });

        var report = await NewEngine(stores).RunAsync(RunOptions(source, UsersMode.Upsert));

        Assert.Empty(report.Errors);
        Assert.True((await stores.Users.GetAsync(id))!.MfaEnabled);
        Assert.Equal(copied ? [.. AllFactors, "own"] : ["own"], await FactorIds(stores.Mfa, id));

        GC.KeepAlive(tableClients);
    }

    [Theory]
    [InlineData(UsersMode.CreateOnly, "TOTP (pending)", MfaCredentialType.Totp, true)]
    [InlineData(UsersMode.Upsert, "WebAuthn (pending)", MfaCredentialType.WebAuthn, true)]
    [InlineData(UsersMode.CreateOnly, "Passkey", MfaCredentialType.WebAuthn, false)]
    public async Task The_mfa_pass_copies_past_an_unfinished_set_up(
        UsersMode mode, string name, MfaCredentialType type, bool copied)
    {
        var id = $"pass-{type}-{copied}".ToLowerInvariant();
        var source = await SeedAsync($"PassFactor_{type}_{copied}", conn => AddFactorUser(conn, id));
        var stores = BuildStores(fixture.Azurite.GetConnectionString(), out var tableClients);
        // MFA is on already, so the users pass leaves the factors to the MFA pass.
        await CreateTargetUser(stores, id, $"{id}@factor.test", mfa: true);
        await stores.Mfa.CreateCredentialAsync(new MfaCredential
        {
            Id = "own", UserId = id, Type = type, Name = name, SecretProtected = "x", CreatedAt = DateTimeOffset.UtcNow,
        });

        var report = await NewEngine(stores).RunAsync(RunOptions(source, mode));

        Assert.Empty(report.Errors);
        Assert.Equal(copied ? [.. AllFactors, "own"] : ["own"], await FactorIds(stores.Mfa, id));
        Assert.Equal(copied ? (3, 0) : (0, 1), (report.MfaCredentialsCreated, report.MfaUsersSkipped));
        if (copied) Assert.Empty(report.Warnings);
        else Assert.Contains("not copied", Assert.Single(report.Warnings));

        GC.KeepAlive(tableClients);
    }
}
