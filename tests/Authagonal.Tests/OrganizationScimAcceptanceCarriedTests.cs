using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// Somebody invited to an organization who has not accepted stays so: removing them and adding them again, by the
/// organization's directory or by an administrator, does not count as accepting, and their address stays where it is.
/// </summary>
public abstract class OrganizationScimAcceptanceCarriedScenarios : IAsyncLifetime
{
    private const string Acme = "org-acme";
    private const string Beta = "org-beta";
    private const string Gamma = "org-gamma";
    private const string Users = "/scim/v2/Users";
    private const string Invited = "person@acme.test";
    private const string Moved = "person@acme-two.test";
    private const string Password = "Test1234!";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private HttpClient _directory = null!;
    private HttpClient _admin = null!;

    private IUserStore Accounts => _factory.Services.GetRequiredService<IUserStore>();
    private IOrganizationMembershipStore Memberships => _factory.Services.GetRequiredService<IOrganizationMembershipStore>();

    /// <summary>Puts the stores under test into the host, before it starts.</summary>
    protected virtual Task UseStoresAsync(AuthagonalTestFactory factory) => Task.CompletedTask;

    public virtual async Task InitializeAsync()
    {
        await UseStoresAsync(_factory);
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await SeedOrganizationAsync(Acme, "acme.test", "acme-two.test");
        await SeedOrganizationAsync(Beta, "beta.test");
        _directory = await DirectoryAsync("directory-acme");
        _admin = Bearer(await _factory.GetAdminTokenAsync(_client));
    }

    public virtual async Task DisposeAsync() => await _factory.DisposeAsync();

    // The deletion takes the row that held the invitation. It is noted on the account only for somebody with nothing
    // more than the invitation: no acceptance on record for the address, and no directory of the organization that made
    // the account and is still linked to it.
    [Theory]
    [InlineData("only invited", true)]
    [InlineData("accepted", false)]
    [InlineData("accepted at another organization", false)]
    [InlineData("accepted at an address it has left", true)]
    [InlineData("removed while open, then confirmed and invited again", false)]
    [InlineData("made by the directory", false)]
    [InlineData("linked by the directory to their own account", true)]
    [InlineData("made by the directory, deleted by it and invited again", true)]
    public async Task ADeletedOrganization_NotesItsInvitation_OnlyForSomebodyOnlyInvited(string who, bool noted)
    {
        string userId;
        var members = $"/api/v1/organizations/{Acme}/members";
        Task InvitedAgainAsync() => OkAsync(_admin.PutAsJsonAsync(
            $"{members}/{userId}", new { status = MembershipStatus.Invited }));
        async Task<string> DirectoryMadeAsync() =>
            (await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created))
                .GetProperty("id").GetString()!;

        switch (who)
        {
            case "only invited":
                userId = await InviteAsync(Invited, Acme);
                break;
            case "accepted" or "accepted at an address it has left":
                userId = await InviteAsync(Invited, Acme);
                await AcceptAsync();
                await InvitedAgainAsync();
                if (who != "accepted")
                {
                    var account = (await Accounts.GetAsync(userId))!;
                    (account.Email, account.NormalizedEmail) = (Moved, Moved.ToUpperInvariant());
                    await Accounts.UpdateAsync(account);
                }
                break;
            case "accepted at another organization":
                userId = await InviteAsync(Invited, Beta);
                await AcceptAsync();
                await OkAsync(_admin.PostAsJsonAsync(members, new { userId, status = MembershipStatus.Invited }),
                    HttpStatusCode.Created);
                break;
            case "removed while open, then confirmed and invited again":
                userId = await InviteAsync(Invited, Acme);
                await RemoveByAdminAsync(userId, Acme);
                await OkAsync(_admin.PutAsJsonAsync("/api/v1/profile/", new { userId, emailConfirmed = true }));
                await OkAsync(_admin.PostAsJsonAsync(members, new { userId, status = MembershipStatus.Invited }),
                    HttpStatusCode.Created);
                break;
            case "made by the directory":
                userId = await DirectoryMadeAsync();
                await InvitedAgainAsync();
                break;
            case "linked by the directory to their own account":
                userId = await AddAsInvitedAsync();
                await CreateAsync(_directory, userId, true);
                break;
            default:
                userId = await DirectoryMadeAsync();
                await DeleteAsync(_directory, userId);
                await OkAsync(_admin.PostAsJsonAsync(members, new { userId, status = MembershipStatus.Invited }),
                    HttpStatusCode.Created);
                break;
        }

        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Acme}"), HttpStatusCode.NoContent);

        Assert.Equal(noted, (await Accounts.GetAsync(userId))!.CustomAttributes.ContainsKey(OpenInvitations.NoteAttribute + Acme));
    }

    // The directory that made an account and is still linked to it goes on moving its address after another
    // organization, which had invited the account, is deleted. (With a sign-in first: LaterSignInAcceptanceTests.)
    // After an administrator has removed the member and added them again, the new row carries no link, and it is the
    // account that says whose directory made it.
    [Theory]
    [InlineData("patch", false)]
    [InlineData("put", false)]
    [InlineData("patch", true)]
    [InlineData("put", true)]
    public async Task DeletingAnOrganizationThatInvitedTheDirectorysAccount_LeavesTheDirectoryItsAddress(
        string verb, bool addedAgain)
    {
        var created = await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created);
        var userId = created.GetProperty("id").GetString()!;
        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Beta}/members", new { userId, status = MembershipStatus.Invited }),
            HttpStatusCode.Created);
        if (addedAgain)
        {
            await RemoveByAdminAsync(userId, Acme);
            await OkAsync(_admin.PostAsJsonAsync(
                $"/api/v1/organizations/{Acme}/members", new { userId }), HttpStatusCode.Created);
        }

        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Beta}"), HttpStatusCode.NoContent);
        // It goes on the account only for somebody who was only ever invited.
        Assert.DoesNotContain(OpenInvitations.NoteAttribute + Beta, (await Accounts.GetAsync(userId))!.CustomAttributes.Keys);
        await OkAsync(RenameAsync(userId, verb, Moved));

        Assert.Equal(Moved, (await Accounts.GetAsync(userId))!.Email);
    }

    // The note a removal left before the deletion is read by the same rule.
    [Fact]
    public async Task ADeletedOrganizationsEarlierNote_DoesNotHoldTheDirectorysAccount_AddedAgainByAnAdministrator()
    {
        var created = await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created);
        var userId = created.GetProperty("id").GetString()!;
        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Beta}/members", new { userId, status = MembershipStatus.Invited }),
            HttpStatusCode.Created);
        await RemoveByAdminAsync(userId, Beta);
        await RemoveByAdminAsync(userId, Acme);
        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members", new { userId }), HttpStatusCode.Created);

        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Beta}"), HttpStatusCode.NoContent);
        await OkAsync(RenameAsync(userId, "patch", Moved));

        Assert.Equal(Moved, (await Accounts.GetAsync(userId))!.Email);
    }

    // Only the organization whose directory made the account speaks for it. One that added or linked it, and one whose
    // directory has since unlinked it, leave the invitation noted.
    [Theory]
    [InlineData("added by an administrator")]
    [InlineData("linked by its directory")]
    [InlineData("made by its directory, which has since removed it")]
    public async Task ADeletedOrganization_NotesItsInvitation_WhereAnotherDidNotMakeTheAccount(string other)
    {
        const string Theirs = "person@gamma.test";
        await SeedOrganizationAsync(Gamma, "gamma.test", "gamma-two.test");
        var (_, token) = await _factory.SeedScimClientAsync("directory-gamma", Gamma, organizationScoped: true);
        var gamma = Bearer(token);
        // With automatic membership on, a removal leaves a row behind, unlinked.
        var organization = (await _factory.OrganizationStore.GetAsync(Gamma))!;
        organization.AllowAutoMembership = true;
        await _factory.OrganizationStore.UpsertAsync(organization);
        var members = $"/api/v1/organizations/{Gamma}/members";

        string userId;
        if (other == "made by its directory, which has since removed it")
        {
            var created = await OkAsync(gamma.PostAsJsonAsync(Users, new { userName = Theirs }), HttpStatusCode.Created);
            userId = created.GetProperty("id").GetString()!;
            await DeleteAsync(gamma, userId);
            await OkAsync(_admin.PostAsJsonAsync(
                $"/api/v1/organizations/{Beta}/members", new { userId, status = MembershipStatus.Invited }),
                HttpStatusCode.Created);
        }
        else
        {
            userId = await InviteAsync(Theirs, Beta);
            if (other == "added by an administrator")
                await OkAsync(_admin.PostAsJsonAsync(members, new { userId, status = MembershipStatus.Active }),
                    HttpStatusCode.Created);
            else
                await OkAsync(gamma.PostAsJsonAsync(Users, new { userName = Theirs }), HttpStatusCode.Created);
        }

        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Beta}"), HttpStatusCode.NoContent);

        Assert.True((await Accounts.GetAsync(userId))!.CustomAttributes.ContainsKey(OpenInvitations.NoteAttribute + Beta));
        await gamma.PutAsJsonAsync($"{Users}/{userId}", new
        {
            userName = "person@gamma-two.test",
            emails = new[] { new { value = "person@gamma-two.test", type = "work", primary = true } },
        });
        Assert.Equal(Theirs, (await Accounts.GetAsync(userId))!.Email);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ADirectoryDeleteAndCreate_IsNotAcceptance(bool keepsARemovedRow, bool saysActive)
    {
        // With automatic membership on, a removal leaves a row behind; off, it deletes the row.
        if (keepsARemovedRow)
            await AutoMembershipAsync();
        var userId = await InviteAsync(Invited, Acme);

        await DeleteAsync(_directory, userId);
        await CreateAsync(_directory, userId, saysActive ? true : null);

        await AssertNeverAcceptedAsync(userId);
        await AssertNotMovedAsync(userId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAccountThatExistedBeforeItWasInvited_IsTheSame(bool keepsARemovedRow)
    {
        if (keepsARemovedRow)
            await AutoMembershipAsync();
        var userId = await AddAsInvitedAsync();

        await DeleteAsync(_directory, userId);
        await CreateAsync(_directory, userId, true);

        await AssertNeverAcceptedAsync(userId);
        await AssertNotMovedAsync(userId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAdministratorsRemovalFollowedByADirectoryCreate_IsNotAcceptance(bool existingAccount)
    {
        var userId = existingAccount ? await AddAsInvitedAsync() : await InviteAsync(Invited, Acme);

        await RemoveByAdminAsync(userId, Acme);
        await CreateAsync(_directory, userId, true);

        await AssertNeverAcceptedAsync(userId);
        await AssertNotMovedAsync(userId);
    }

    [Fact]
    public async Task TurningThemOffAndOnAroundTheRemoval_ChangesNothing()
    {
        var userId = await InviteAsync(Invited, Acme);

        await SetActiveAsync(userId, false);
        await SetActiveAsync(userId, true);
        await DeleteAsync(_directory, userId);
        await CreateAsync(_directory, userId, false);
        await SetActiveAsync(userId, true);

        await AssertNeverAcceptedAsync(userId);
        await AssertNotMovedAsync(userId);
    }

    [Fact]
    public async Task ASecondTokenOfTheOrganization_SeesTheSame()
    {
        var userId = await InviteAsync(Invited, Acme);
        var second = await DirectoryAsync("directory-acme-second");

        await DeleteAsync(second, userId);
        await CreateAsync(second, userId, true);

        await AssertNeverAcceptedAsync(userId);
        await AssertNotMovedAsync(userId);
    }

    [Fact]
    public async Task AnInvitationElsewhereThatWasRemoved_StillCounts()
    {
        var userId = await InviteAsync(Invited, Beta);
        await RemoveByAdminAsync(userId, Beta);

        await CreateAsync(_directory, userId, true);

        await AssertNotMovedAsync(userId);
    }

    // An administrator suspending an invitation has not accepted it for the person, so the directory turning them
    // on has not either.
    [Fact]
    public async Task AnAdministratorsSuspensionOfAnInvitation_IsNotAcceptance()
    {
        var userId = await AddAsInvitedAsync();
        await OkAsync(_admin.PutAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members/{userId}", new { status = MembershipStatus.Suspended }));

        await SetActiveAsync(userId, true);

        await AssertNeverAcceptedAsync(userId);
        await AssertNotMovedAsync(userId);
    }

    [Theory]
    [InlineData(MembershipStatus.Invited)]
    [InlineData(MembershipStatus.Suspended)]
    public async Task AnAdministratorAddingThemBackShortOfActive_IsNotAcceptance(string status)
    {
        var userId = await InviteAsync(Invited, Acme);
        await RemoveByAdminAsync(userId, Acme);

        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members", new { email = Invited, status }), HttpStatusCode.Created);
        await SetActiveAsync(userId, true);

        await AssertNeverAcceptedAsync(userId);
        await AssertNotMovedAsync(userId);
    }

    [Fact]
    public async Task AnAdministratorAddingThemBackAsActive_VouchesForThem()
    {
        var userId = await InviteAsync(Invited, Acme);
        await RemoveByAdminAsync(userId, Acme);
        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members", new { email = Invited }), HttpStatusCode.Created);

        await DeleteAsync(_directory, userId);
        await CreateAsync(_directory, userId, true);

        await AssertMovesAsync(userId);
    }

    [Fact]
    public async Task AcceptingAfterBeingAddedAgain_IsAcceptance()
    {
        var userId = await InviteAsync(Invited, Acme);
        await DeleteAsync(_directory, userId);
        await CreateAsync(_directory, userId, true);

        await OkAsync(_admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null));
        await AcceptAsync();

        Assert.NotNull((await RowAsync(userId)).JoinedAt);
        await AssertMovesAsync(userId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptingWhileRemoved_IsAcceptance(bool keepsARemovedRow)
    {
        if (keepsARemovedRow)
            await AutoMembershipAsync();
        var userId = await InviteAsync(Invited, Acme);
        var link = InviteToken();
        await RemoveByAdminAsync(userId, Acme);

        await OkAsync(_client.PostAsJsonAsync("/api/auth/reset-password", new { token = link, newPassword = Password }));
        await CreateAsync(_directory, userId, true);

        await AssertMovesAsync(userId);
    }

    [Fact]
    public async Task SigningInThroughTheConnectionAfterBeingAddedAgain_IsAcceptance()
    {
        var userId = await InviteAsync(Invited, Acme);
        await DeleteAsync(_directory, userId);
        await CreateAsync(_directory, userId, true);

        // What a sign-in through the organization's own connection does, as the callback and the ACS call it. It
        // confirms no address and records no sign-in, so it is what ends the invitation here and on the account.
        await FederatedOrganizationBinding.BindAsync(
            Memberships, Accounts, Acme, userId, "connection-acme", NullLogger.Instance, groupRoles: null);

        Assert.NotNull((await RowAsync(userId)).JoinedAt);
        await AssertMovesAsync(userId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SomebodyWhoHadAccepted_StaysAccepted(bool byAdministrator)
    {
        var userId = await InviteAsync(Invited, Acme);
        await AcceptAsync();

        if (byAdministrator)
            await RemoveByAdminAsync(userId, Acme);
        else
            await DeleteAsync(_directory, userId);
        await CreateAsync(_directory, userId, true);

        await AssertMovesAsync(userId);
    }

    // A directory that keeps no externalId knows the person by the userName it last sent, refused or not.
    [Theory]
    [InlineData("put")]
    [InlineData("patch")]
    public async Task ARefusedUserName_StillFindsThePerson_AndIsAppliedOnceTheyAccept(string verb)
    {
        var userId = await InviteAsync(Invited, Acme);
        await CreateAsync(_directory, userId, null);

        var refused = await OkAsync(RenameAsync(userId, verb, Moved));

        Assert.Equal(Invited, refused.GetProperty("userName").GetString());
        Assert.Equal(Invited, (await Accounts.GetAsync(userId))!.Email);
        Assert.Equal(Moved, (await RowAsync(userId)).Scim!.RefusedUserName);
        // A write that sends no userName keeps it.
        await SetActiveAsync(userId, true);
        Assert.Equal(userId, Assert.Single(await NamedAsync(Moved)));
        Assert.Equal(userId, Assert.Single(await NamedAsync(Invited)));
        await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Moved }), HttpStatusCode.Conflict);
        Assert.Null(await Accounts.FindByEmailAsync(Moved));
        // Nor may the directory give it to another member meanwhile.
        var other = (await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = "other@acme.test" }), HttpStatusCode.Created))
            .GetProperty("id").GetString()!;
        await OkAsync(RenameAsync(other, verb, Moved), HttpStatusCode.Conflict);

        await OkAsync(_admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null));
        await AcceptAsync();
        var applied = await OkAsync(RenameAsync(userId, verb, Moved));

        Assert.Equal(Moved, applied.GetProperty("userName").GetString());
        Assert.Equal(Moved, (await Accounts.GetAsync(userId))!.Email);
        Assert.Null((await RowAsync(userId)).Scim!.RefusedUserName);
        Assert.Equal(userId, Assert.Single(await NamedAsync(Moved)));
    }

    // With another new email the userName is stored as sent, so the request goes on moving the address once it may.
    [Theory]
    [InlineData("put")]
    [InlineData("patch")]
    public async Task ANewUserNameWithAnotherNewEmail_IsStored_AndTheSameRequestMovesTheAddressOnceAccepted(string verb)
    {
        const string Renamed = "renamed@acme-two.test";
        var userId = await InviteAsync(Invited, Acme);
        await CreateAsync(_directory, userId, null);
        Task<HttpResponseMessage> Send() => verb == "patch"
            ? _directory.PatchAsJsonAsync($"{Users}/{userId}", new
            {
                Operations = new object[]
                {
                    new { op = "Replace", path = "userName", value = Renamed },
                    new { op = "Replace", path = "emails[type eq \"work\"].value", value = Moved },
                },
            })
            : _directory.PutAsJsonAsync($"{Users}/{userId}", new
            {
                userName = Renamed,
                emails = new[] { new { value = Moved, type = "work", primary = true } },
            });

        var refused = await OkAsync(Send());

        Assert.Equal(Renamed, refused.GetProperty("userName").GetString());
        Assert.Equal(Invited, (await Accounts.GetAsync(userId))!.Email);

        await OkAsync(_admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null));
        await AcceptAsync();
        await OkAsync(Send());

        Assert.Equal(Moved, (await Accounts.GetAsync(userId))!.Email);
    }

    [Theory]
    [InlineData("put")]
    [InlineData("patch")]
    public async Task ARefusedUserName_IsDroppedWhenAnotherIsSent(string verb)
    {
        var userId = await InviteAsync(Invited, Acme);
        await CreateAsync(_directory, userId, null);
        await OkAsync(RenameAsync(userId, verb, Moved));

        await OkAsync(RenameAsync(userId, verb, "second@acme-two.test"));

        Assert.Empty(await NamedAsync(Moved));
        Assert.Equal(userId, Assert.Single(await NamedAsync("second@acme-two.test")));

        await OkAsync(RenameAsync(userId, verb, Invited));

        Assert.Empty(await NamedAsync("second@acme-two.test"));
        Assert.Null((await RowAsync(userId)).Scim!.RefusedUserName);
    }

    // The refused name can be somebody else's address. It is theirs, not another name of this member, so the directory
    // can still create them; also where their account is made after the refusal.
    [Theory]
    [InlineData("put", true, false, false)]
    [InlineData("patch", true, false, false)]
    [InlineData("put", true, true, false)]
    [InlineData("put", false, true, false)]
    [InlineData("put", true, false, true)]
    public async Task ARefusedUserNameThatIsAnotherAccountsAddress_LeavesThatPersonCreatable(
        string verb, bool invited, bool turnsOff, bool madeAfter)
    {
        var userId = invited
            ? await InviteAsync(Invited, Acme)
            : (await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created))
                .GetProperty("id").GetString()!;
        if (invited)
            await CreateAsync(_directory, userId, null);
        async Task<string> OtherAsync() =>
            (await OkAsync(_admin.PostAsJsonAsync("/api/v1/profile/",
                new { email = Moved, password = Password, emailConfirmed = true }), HttpStatusCode.Created))
            .GetProperty("id").GetString()!;
        var other = madeAfter ? null : await OtherAsync();

        await OkAsync(turnsOff
            ? _directory.PutAsJsonAsync($"{Users}/{userId}", new { userName = Moved, active = false })
            : RenameAsync(userId, verb, Moved));
        other ??= await OtherAsync();

        if (!madeAfter)
            Assert.Null((await RowAsync(userId)).Scim!.RefusedUserName);
        Assert.Equal(userId, Assert.Single(await NamedAsync(Invited)));
        Assert.Empty(await NamedAsync(Moved));
        var created = await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Moved }), HttpStatusCode.Created);
        Assert.Equal(other, created.GetProperty("id").GetString());
    }

    // ----- helpers -----

    private Task<HttpResponseMessage> RenameAsync(string userId, string verb, string userName) => verb == "patch"
        ? _directory.PatchAsJsonAsync($"{Users}/{userId}",
            new { Operations = new[] { new { op = "Replace", path = "userName", value = userName } } })
        : _directory.PutAsJsonAsync($"{Users}/{userId}", new { userName });

    private async Task<List<string>> NamedAsync(string userName)
    {
        var filter = Uri.EscapeDataString($"userName eq \"{userName}\"");
        var found = await OkAsync(_directory.GetAsync($"{Users}?filter={filter}"));
        return found.TryGetProperty("Resources", out var resources)
            ? [.. resources.EnumerateArray().Select(r => r.GetProperty("id").GetString()!)]
            : [];
    }

    private Task SeedOrganizationAsync(string id, params string[] domains) => _factory.OrganizationStore.UpsertAsync(
        new Organization
        {
            Id = id,
            Slug = id,
            DisplayName = id,
            CreatedAt = DateTimeOffset.UtcNow,
            Domains = [.. domains.Select(d => new OrganizationDomain { Domain = d, VerifiedAt = DateTimeOffset.UtcNow })],
        });

    // The record of an acceptance is on the account and names the address. The row's two dates say nothing about it,
    // so an account with no record is started afresh, and what becomes of the row, which loses JoinedAt when it is set
    // "invited" again, or suspended or removed from there, takes nothing from one that has it.
    [Theory]
    [InlineData("an administrator sets invited", true)]
    [InlineData("an administrator suspends it, stored as invited with both dates", true)]
    [InlineData("the directory suspends it, stored as invited with both dates", true)]
    [InlineData("the directory removes it, stored as invited with both dates", true)]
    [InlineData("an administrator sets invited", false)]
    [InlineData("an administrator suspends it, stored as invited with both dates", false)]
    [InlineData("the directory suspends it, stored as invited with both dates", false)]
    [InlineData("the directory removes it, stored as invited with both dates", false)]
    public async Task AnAcceptedMemberInvitedAgain_KeepsWhatTheAccountRecords(string then, bool recorded)
    {
        var mfa = _factory.Services.GetRequiredService<IMfaStore>();
        // Keeps a removed row, which is then what says they accepted.
        await AutoMembershipAsync();
        var userId = await InviteAsync(Invited, Acme);
        await AcceptAsync();
        await CreateAsync(_directory, userId, null);
        var account = (await Accounts.GetAsync(userId))!;
        if (!recorded)
            account.CustomAttributes.Remove(UserInviteOperations.ConfirmedByLinkAttribute);
        account.EmailConfirmed = false;
        account.MfaEnabled = true;
        var hash = account.PasswordHash;
        await Accounts.UpdateAsync(account);
        await mfa.CreateCredentialAsync(new MfaCredential
        {
            Id = "factor-" + userId, UserId = userId, Type = MfaCredentialType.Totp, CreatedAt = DateTimeOffset.UtcNow,
        });
        var member = $"/api/v1/organizations/{Acme}/members/{userId}";

        if (then == "an administrator sets invited")
        {
            await OkAsync(_admin.PutAsJsonAsync(member, new { status = MembershipStatus.Invited }));
        }
        else
        {
            var row = await RowAsync(userId);
            row.Status = MembershipStatus.Invited;
            await Memberships.UpsertAsync(row);
            if (then.StartsWith("an administrator", StringComparison.Ordinal))
                await OkAsync(_admin.PutAsJsonAsync(member, new { status = MembershipStatus.Suspended }));
            else if (then.StartsWith("the directory suspends", StringComparison.Ordinal))
                await SetActiveAsync(userId, false);
            else
                await DeleteAsync(_directory, userId);
        }
        Assert.Null((await RowAsync(userId)).JoinedAt);

        await OkAsync(_admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null));

        var after = (await Accounts.GetAsync(userId))!;
        Assert.Equal(recorded, hash == after.PasswordHash);
        Assert.Equal(recorded, after.MfaEnabled);
        Assert.Equal(recorded ? 1 : 0, (await mfa.GetCredentialsAsync(userId)).Count);
    }

    // A tenant's own directory deleting the account takes every membership with it, and keeps the account. An open
    // invitation stays open, through that delete and through the directory creating the person again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATenantDirectorysDelete_IsNotAcceptance(bool createsThemAgain)
    {
        var tenant = await TenantDirectoryAsync();
        var userId = (await OkAsync(tenant.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created))
            .GetProperty("id").GetString()!;
        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members",
            new { email = Invited, status = MembershipStatus.Invited }), HttpStatusCode.Created);

        await DeleteAsync(tenant, userId);
        if (createsThemAgain)
            userId = (await OkAsync(tenant.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created))
                .GetProperty("id").GetString()!;
        await CreateAsync(_directory, userId, true);

        await AssertNeverAcceptedAsync(userId);
        await AssertNotMovedAsync(userId);
    }

    // An address stops being confirmed when an administrator says so, or a directory moves it where nothing vouches
    // for it. Either records which address was confirmed, so an invitation sent after that keeps what the account has
    // where it is still at that address, and starts it afresh where it has been moved to another.
    [Theory]
    [InlineData("directory", false, false)]
    [InlineData("directory", true, false)]
    [InlineData("administrator", false, true)]
    public async Task AConfirmedAddressThatStopsBeingConfirmed_AndAResend(string how, bool acceptedBefore, bool kept)
    {
        var userId = (await OkAsync(_admin.PostAsJsonAsync("/api/v1/profile/",
            new { email = Invited, password = Password, emailConfirmed = true }), HttpStatusCode.Created))
            .GetProperty("id").GetString()!;
        // The directory takes the account on as a member.
        await CreateAsync(_directory, userId, true);
        var mfa = _factory.Services.GetRequiredService<IMfaStore>();
        await mfa.CreateCredentialAsync(new MfaCredential
        {
            Id = "factor-" + userId, UserId = userId, Type = MfaCredentialType.Totp, CreatedAt = DateTimeOffset.UtcNow,
        });
        await Accounts.AddLoginAsync(new ExternalLoginInfo { UserId = userId, Provider = "idp", ProviderKey = userId });
        var account = (await Accounts.GetAsync(userId))!;
        account.MfaEnabled = true;
        if (acceptedBefore)
            UserInviteOperations.NoteAccepted(account, account.Email, NullLogger.Instance);
        await Accounts.UpdateAsync(account);
        var hash = account.PasswordHash;

        if (how == "directory")
        {
            var organizations = _factory.Services.GetRequiredService<IOrganizationStore>();
            var acme = (await organizations.GetAsync(Acme))!;
            acme.Domains.Single(d => d.Domain == "acme-two.test").LapsedAt = DateTimeOffset.UtcNow;
            await organizations.UpsertAsync(acme);
            // Saved through the API too, so that the domain snapshot is dropped.
            await OkAsync(_admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}", new { name = Acme }));
            await MoveAsync(userId);
            Assert.Equal(
                PasswordResetTokens.AddressHash(Invited),
                (await Accounts.GetAsync(userId))!.CustomAttributes.GetValueOrDefault(UserInviteOperations.ConfirmedByLinkAttribute));
        }
        else
        {
            await OkAsync(_admin.PutAsJsonAsync("/api/v1/profile/", new { userId, emailConfirmed = false }));
        }

        Assert.False((await Accounts.GetAsync(userId))!.EmailConfirmed);

        await OkAsync(_admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null));

        var after = (await Accounts.GetAsync(userId))!;
        Assert.Equal(kept, hash == after.PasswordHash);
        Assert.Equal(kept, after.MfaEnabled);
        Assert.Equal(kept ? 1 : 0, (await mfa.GetCredentialsAsync(userId)).Count);
        Assert.Equal(kept ? 1 : 0, (await Accounts.GetLoginsAsync(userId)).Count);
    }

    // Automatic membership makes an invitee active at a refresh, and at a token an administrator asks for, too.
    // Nobody is signing in at either, so the invitation stays open until they do.
    [Theory]
    [InlineData("a refresh")]
    [InlineData("an administrator's token")]
    public async Task AutomaticMembershipWithNobodySigningIn_AcceptsNothing(string how)
    {
        const string callback = "https://app.test/callback";
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbC1f8iq8fMEO_jD80nQwo";
        await AutoMembershipAsync();
        var user = await _factory.SeedTestUserAsync(Invited, Password);
        if (_factory.UserStoreOverride is not null)
            await Accounts.CreateAsync(user);

        async Task<Dictionary<string, string>> SignInAsync()
        {
            await OkAsync(_client.PostAsJsonAsync("/api/auth/login", new { email = Invited, password = Password }));
            var authorized = await _client.GetAsync(
                $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code"
                + $"&redirect_uri={Uri.EscapeDataString(callback)}&scope=openid%20offline_access&state=s"
                + $"&organization={Acme}&code_challenge_method=S256"
                + "&code_challenge=A2wWVjNO4P0d7p5QS6MbYponljaOZaiWe5BfXdaUx-Y");
            return new()
            {
                ["grant_type"] = "authorization_code",
                ["code"] = HttpUtility.ParseQueryString(authorized.Headers.Location!.Query)["code"]!,
                ["redirect_uri"] = callback,
                ["client_id"] = AuthagonalTestFactory.TestClientId,
                ["code_verifier"] = verifier,
            };
        }

        Task<JsonElement> TokenAsync(Dictionary<string, string> form) =>
            OkAsync(_client.PostAsync("/connect/token", new FormUrlEncodedContent(form)));

        Task InviteAgainAsync() => OkAsync(_admin.PutAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members/{user.Id}", new { status = MembershipStatus.Invited }));

        if (how == "a refresh")
        {
            var tokens = await TokenAsync(await SignInAsync());
            await InviteAgainAsync();
            await TokenAsync(new()
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!,
                ["client_id"] = AuthagonalTestFactory.TestClientId,
            });
        }
        else
        {
            await OkAsync(_admin.PostAsJsonAsync(
                $"/api/v1/organizations/{Acme}/members", new { email = Invited, status = MembershipStatus.Invited }),
                HttpStatusCode.Created);
            var clients = _factory.Services.GetRequiredService<IClientStore>();
            var client = (await clients.GetAsync(AuthagonalTestFactory.TestClientId))!;
            client.RestrictedToOrganizationIds = [Acme];
            await clients.UpsertAsync(client);
            await OkAsync(_admin.PostAsync(
                $"/api/v1/token?clientId={AuthagonalTestFactory.TestClientId}&userId={user.Id}", null));
        }

        var row = await RowAsync(user.Id);
        Assert.Equal(MembershipStatus.Active, row.Status);
        await AssertNeverAcceptedAsync(user.Id);

        await TokenAsync(await SignInAsync());

        Assert.NotNull((await RowAsync(user.Id)).JoinedAt);
    }

    private async Task AutoMembershipAsync()
    {
        var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
        organization.AllowAutoMembership = true;
        await _factory.OrganizationStore.UpsertAsync(organization);
    }

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<HttpClient> DirectoryAsync(string clientId)
    {
        var (_, token) = await _factory.SeedScimClientAsync(clientId, Acme, organizationScoped: true);
        return Bearer(token);
    }

    private string InviteToken() =>
        HttpUtility.ParseQueryString(new Uri(_factory.EmailService.SentEmails.Last().CallbackUrl).Query)["p"]!;

    // A directory whose token names no organization.
    private async Task<HttpClient> TenantDirectoryAsync() =>
        Bearer((await _factory.SeedScimClientAsync("directory-of-the-tenant", null)).RawToken);

    private async Task<string> InviteAsync(string email, string organizationId)
    {
        var invited = await OkAsync(_admin.PostAsJsonAsync("/api/v1/profile/invite", new { email, organizationId }));
        return invited.GetProperty("userId").GetString()!;
    }

    private Task AcceptAsync() => OkAsync(_client.PostAsJsonAsync(
        "/api/auth/reset-password", new { token = InviteToken(), newPassword = Password }));

    /// <summary>Somebody with an account of their own, invited to Acme as a member.</summary>
    // An invitation noted when its member was removed outlives the organization it was to. Nobody can end it there any
    // more, so it holds nothing for an account that is somebody's already.
    [Theory]
    [InlineData("made by the directory", true)]
    [InlineData("signed in", true)]
    [InlineData("signed in through a provider", true)]
    [InlineData("accepted", true)]
    [InlineData("never used", false)]
    public async Task ANoteOfADeletedOrganization_HoldsTheAddressOnlyOfAnAccountNobodyHasUsed(string who, bool moves)
    {
        string userId;
        if (who == "made by the directory")
        {
            var created = await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created);
            userId = created.GetProperty("id").GetString()!;
        }
        else
        {
            var user = await _factory.SeedTestUserAsync(Invited, Password);
            if (_factory.UserStoreOverride is not null)
                await Accounts.CreateAsync(user);
            userId = user.Id;
            await OkAsync(_admin.PostAsJsonAsync(
                $"/api/v1/organizations/{Acme}/members", new { userId, status = MembershipStatus.Active }),
                HttpStatusCode.Created);
            var account = (await Accounts.GetAsync(userId))!;
            if (who == "signed in")
                account.LastLoginAt = DateTimeOffset.UtcNow;
            if (who == "accepted")
                account.CustomAttributes[UserInviteOperations.ConfirmedByLinkAttribute] =
                    PasswordResetTokens.AddressHash(account.Email);
            await Accounts.UpdateAsync(account);
            // A federated sign-in records nothing on the account but the login it came by.
            if (who == "signed in through a provider")
                await Accounts.AddLoginAsync(new ExternalLoginInfo { UserId = userId, Provider = "idp", ProviderKey = userId });
        }

        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Beta}/members", new { userId, status = MembershipStatus.Invited }),
            HttpStatusCode.Created);
        await RemoveByAdminAsync(userId, Beta);
        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Beta}"), HttpStatusCode.NoContent);
        Assert.True((await Accounts.GetAsync(userId))!.CustomAttributes.ContainsKey(OpenInvitations.NoteAttribute + Beta));

        if (moves)
            await AssertMovesAsync(userId);
        else
            await AssertNotMovedAsync(userId);
    }

    // A DELETE and the POST that adds them again leave the account made by the directory that made it, and no other
    // directory's. With automatic membership on the DELETE leaves a row behind; off, it deletes the row.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ADirectoryDeleteAndCreate_KeepsWhoMadeTheAccount(bool made, bool keepsARemovedRow)
    {
        if (keepsARemovedRow)
            await AutoMembershipAsync();
        string userId;
        if (made)
        {
            var created = await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created);
            userId = created.GetProperty("id").GetString()!;
        }
        else
        {
            var user = await _factory.SeedTestUserAsync(Invited, Password);
            if (_factory.UserStoreOverride is not null)
                await Accounts.CreateAsync(user);
            userId = user.Id;
            await CreateAsync(_directory, userId, null);
        }
        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Beta}/members", new { userId, status = MembershipStatus.Invited }),
            HttpStatusCode.Created);

        await DeleteAsync(_directory, userId);
        Assert.Equal(keepsARemovedRow, await Memberships.GetAsync(Acme, userId) is not null);
        await CreateAsync(_directory, userId, null);

        Assert.Equal(made, (await RowAsync(userId)).Scim!.CreatedAccount);

        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Beta}"), HttpStatusCode.NoContent);

        Assert.Equal(!made, (await Accounts.GetAsync(userId))!.CustomAttributes.ContainsKey(OpenInvitations.NoteAttribute + Beta));
        if (made)
            await AssertMovesAsync(userId);
        else
            await AssertNotMovedAsync(userId);
    }

    // An address outside the organization's domains leaves the directory the names only of an account it made, and the
    // POST that adds the person again is one of its writes.
    [Fact]
    public async Task ADirectoryCreatingItsAccountAgain_MayStillWriteItsNames()
    {
        const string Elsewhere = "person@elsewhere.test";
        object Named(string given) => new
        {
            userName = Invited,
            name = new { givenName = given },
            emails = new[] { new { value = Elsewhere, type = "work", primary = true } },
        };
        var created = await OkAsync(_directory.PostAsJsonAsync(Users, Named("Ada")), HttpStatusCode.Created);
        var userId = created.GetProperty("id").GetString()!;
        await DeleteAsync(_directory, userId);

        await OkAsync(_directory.PostAsJsonAsync(Users, Named("Grace")), HttpStatusCode.Created);

        Assert.Equal("Grace", (await Accounts.GetAsync(userId))!.FirstName);
    }

    private async Task<string> AddAsInvitedAsync()
    {
        var user = await _factory.SeedTestUserAsync(Invited, Password);
        // Seeding writes the test host's own store; a host on another one needs the account there.
        if (_factory.UserStoreOverride is not null)
            await Accounts.CreateAsync(user);
        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members", new { email = Invited, status = MembershipStatus.Invited }),
            HttpStatusCode.Created);
        return user.Id;
    }

    private Task DeleteAsync(HttpClient directory, string userId) =>
        OkAsync(directory.DeleteAsync($"{Users}/{userId}"), HttpStatusCode.NoContent);

    private async Task CreateAsync(HttpClient directory, string userId, bool? active)
    {
        object body = active is { } set ? new { userName = Invited, active = set } : new { userName = Invited };
        var created = await OkAsync(directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created);
        Assert.Equal(userId, created.GetProperty("id").GetString());
    }

    private Task RemoveByAdminAsync(string userId, string organizationId) => OkAsync(
        _admin.DeleteAsync($"/api/v1/organizations/{organizationId}/members/{userId}"), HttpStatusCode.NoContent);

    private Task SetActiveAsync(string userId, bool active) => OkAsync(_directory.PatchAsJsonAsync(
        $"{Users}/{userId}", new { Operations = new[] { new { op = "Replace", path = "active", value = active } } }));

    private Task<JsonElement> MoveAsync(string userId) => OkAsync(_directory.PutAsJsonAsync($"{Users}/{userId}", new
    {
        userName = Moved,
        emails = new[] { new { value = Moved, type = "work", primary = true } },
    }));

    private async Task AssertNeverAcceptedAsync(string userId)
    {
        var row = await RowAsync(userId);
        Assert.NotNull(row.InvitedAt ?? (row.Status == MembershipStatus.Invited ? row.CreatedAt : null));
        Assert.Null(row.JoinedAt);
    }

    private async Task AssertNotMovedAsync(string userId)
    {
        var answer = await MoveAsync(userId);
        Assert.Equal(Invited, (await Accounts.GetAsync(userId))!.Email);
        Assert.Equal(Invited, answer.GetProperty("emails")[0].GetProperty("value").GetString());
    }

    private async Task AssertMovesAsync(string userId)
    {
        await MoveAsync(userId);
        Assert.Equal(Moved, (await Accounts.GetAsync(userId))!.Email);
    }

    private async Task<OrganizationMembership> RowAsync(string userId) => (await Memberships.GetAsync(Acme, userId))!;

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }
}

public sealed class OrganizationScimAcceptanceCarriedTests : OrganizationScimAcceptanceCarriedScenarios;

public abstract class SqlOrganizationScimAcceptanceCarriedScenarios : OrganizationScimAcceptanceCarriedScenarios
{
    private SqlDataSource _source = null!;

    protected abstract SqlDataSource Source();

    protected override async Task UseStoresAsync(AuthagonalTestFactory factory)
    {
        _source = Source();
        var prefix = $"Ac{Guid.NewGuid():N}"[..12];
        var tables = await _source.EnsureTablesAsync([.. new[]
        {
            "Users", "Emails", "Logins", "ExtIds", "FirstNames", "LastNames", "Members", "ByUser",
        }.Select(name => prefix + name)]);
        SqlTable T(string name) => tables[prefix + name];
        factory.UserStoreOverride = new SqlUserStore(T("Users"), T("Emails"), T("Logins"), T("ExtIds"),
            T("FirstNames"), T("LastNames"), EnvPartitioner.Live);
        var memberships = new SqlOrganizationMembershipStore(T("Members"), T("ByUser"), EnvPartitioner.Live);
        factory.OverrideStores = services => services.AddSingleton<IOrganizationMembershipStore>(memberships);
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _source.DisposeAsync();
    }
}

public sealed class SqliteOrganizationScimAcceptanceCarriedTests : SqlOrganizationScimAcceptanceCarriedScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Sqlite();
}

[Collection("Postgres")]
public sealed class PostgresOrganizationScimAcceptanceCarriedTests(PostgresFixture postgres)
    : SqlOrganizationScimAcceptanceCarriedScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Postgres(postgres.ConnectionString);
}

[Collection("Dynamo")]
public sealed class DynamoOrganizationScimAcceptanceCarriedTests(DynamoFixture dynamo)
    : OrganizationScimAcceptanceCarriedScenarios
{
    protected override async Task UseStoresAsync(AuthagonalTestFactory factory)
    {
        var db = dynamo.CreateClient();
        var prefix = $"ac{Guid.NewGuid():N}"[..16];
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        factory.UserStoreOverride = new DynamoUserStore(await T("Users"), await T("Emails"), await T("Logins"),
            await T("ExtIds"), null, null, EnvPartitioner.Live);
        var memberships = new DynamoOrganizationMembershipStore(await T("Members"), await T("ByUser"), EnvPartitioner.Live);
        factory.OverrideStores = services => services.AddSingleton<IOrganizationMembershipStore>(memberships);
    }
}

[Collection("Azurite")]
public sealed class AzureOrganizationScimAcceptanceCarriedTests(AzuriteFixture azurite)
    : OrganizationScimAcceptanceCarriedScenarios
{
    protected override Task UseStoresAsync(AuthagonalTestFactory factory)
    {
        var cs = azurite.ConnectionString;
        var prefix = $"ac{Guid.NewGuid():N}"[..16];
        factory.UserStoreOverride = AzureStores.UserStore(cs, prefix);
        var memberships = new TableOrganizationMembershipStore(
            AzureStores.Table(cs, prefix + "Members"), AzureStores.Table(cs, prefix + "ByUser"), EnvPartitioner.Live);
        factory.OverrideStores = services => services.AddSingleton<IOrganizationMembershipStore>(memberships);
        return Task.CompletedTask;
    }
}
