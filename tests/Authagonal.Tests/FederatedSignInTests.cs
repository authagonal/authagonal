using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// Federated sign-in through the real OIDC callback and SAML ACS, with the real Azure Table user store on
/// Azurite as the host's only user store: subjects such as <c>DOMAIN\user</c>, and a first sign-in whose link fails.
/// </summary>
[Collection("Azurite")]
public sealed class FederatedSignInTests(AzuriteFixture azurite, ITestOutputHelper output)
{
    private const string Subject = "DOMAIN\\jsmith";
    private const string Email = "jsmith@example.com";

    /// <summary>Fails the change-log write that follows the two login rows, leaving both behind.</summary>
    private sealed class FailingLoginChangeLog : IChangeWriter
    {
        public bool Fail { get; set; }

        public Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
            => Fail && tableName == "UserLogins"
                ? throw new InvalidOperationException("change log unavailable")
                : Task.CompletedTask;

        public Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task WriteBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task WriteUpsertBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    /// <summary>Stands in for the store's link calls, to fail or park a sign-in's link at a chosen point.</summary>
    private sealed class LinkFaults
    {
        /// <summary>Replaces <see cref="IUserStore.AddLoginAsync"/>; it is handed the real write.</summary>
        public Func<Func<Task>, Task>? Add { get; set; }
        public Exception? Find { get; set; }
        /// <summary>Run before each <see cref="IUserStore.UpdateAsync"/>, with the account about to be written.</summary>
        public Func<AuthUser, Task>? BeforeUpdate { get; set; }
        /// <summary>Run after each <see cref="IUserStore.UpdateAsync"/> that went through.</summary>
        public Func<AuthUser, Task>? AfterUpdate { get; set; }

        private static async Task RunFirstAsync(Func<Task> first, Func<Task> write)
        {
            await first();
            await write();
        }

        private static async Task RunAfterAsync(Task write, Func<Task> then)
        {
            await write;
            await then();
        }

        public IUserStore Over(IUserStore users) => Intercept<IUserStore>.Around(users, (method, args, call) => method.Name switch
        {
            nameof(IUserStore.UpdateAsync) when BeforeUpdate is { } before =>
                RunFirstAsync(() => before((AuthUser)args[0]!), () => (Task)call()!),
            nameof(IUserStore.UpdateAsync) when AfterUpdate is { } after =>
                RunAfterAsync((Task)call()!, () => after((AuthUser)args[0]!)),
            nameof(IUserStore.AddLoginAsync) when Add is { } add => add(() => (Task)call()!),
            nameof(IUserStore.FindLoginAsync) when Find is { } error => Task.FromException<ExternalLoginInfo?>(error),
            _ => call(),
        });
    }

    private sealed class Host : IAsyncDisposable
    {
        public required AuthagonalTestFactory Factory { get; init; }
        public required IUserStore Users { get; init; }
        public required string TablePrefix { get; init; }
        public required FailingLoginChangeLog ChangeLog { get; init; }
        public required string Subject { get; init; }
        public required LinkFaults Links { get; init; }
        /// <summary>Run by a second created hook, with the new user's id.</summary>
        public Func<string, Task>? Created { get; set; }
        public HttpClient Admin { get; set; } = null!;
        public required Func<HttpClient, Task<HttpResponseMessage>> SignInAsync { get; set; }
        public string Provider { get; set; } = "";

        public Task<HttpResponseMessage> SignInFromANewBrowserAsync()
            => SignInAsync(Factory.CreateClient(new() { AllowAutoRedirect = false }));

        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }

    [Theory]
    [InlineData("oidc", "DOMAIN\\jsmith")]
    [InlineData("oidc", "auth0/abc123")]
    [InlineData("oidc", "auth0#abc123")]
    [InlineData("oidc", "auth0?abc123")]
    [InlineData("saml", "DOMAIN\\jsmith")]
    [InlineData("saml", "DOMAIN/j#smith?")]
    public async Task AnUnstorableSubject_SignsInTwice(string protocol, string subject)
    {
        await using var host = await StartAsync(protocol, subject);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var response = await host.SignInFromANewBrowserAsync();
            await RecordAsync(host, attempt, response);
            AssertSignedIn(response);
        }

        var link = await host.Users.FindLoginAsync(host.Provider, host.Subject);
        var user = await host.Users.FindByEmailAsync(Email);
        Assert.Equal(user!.Id, link!.UserId);
        var listed = Assert.Single(await host.Users.GetLoginsAsync(user.Id));
        Assert.Equal((host.Provider, subject), (listed.Provider, listed.ProviderKey));
    }

    /// <summary>The admin API reads the subject back from the row, unlinks it, and deletes it with the user.</summary>
    [Theory]
    [InlineData("oidc", "auth0#abc123")]
    [InlineData("oidc", "auth0?abc123")]
    [InlineData("saml", "DOMAIN\\jsmith")]
    public async Task TheAdminApi_ListsUnlinksAndDeletesAnUnstorableSubject(string protocol, string subject)
    {
        await using var host = await StartAsync(protocol, subject);
        AssertSignedIn(await host.SignInFromANewBrowserAsync());
        var userId = (await host.Users.FindByEmailAsync(Email))!.Id;

        var profile = await host.Admin.GetFromJsonAsync<JsonElement>($"/api/v1/profile/{userId}");
        var identity = Assert.Single(profile.GetProperty("externalLogins").EnumerateArray().ToList());
        Assert.Equal(subject, identity.GetProperty("providerKey").GetString());
        Assert.Equal(host.Provider, identity.GetProperty("provider").GetString());

        var unlinked = await host.Admin.DeleteAsync(
            $"/api/v1/profile/{userId}/identities/{Uri.EscapeDataString(host.Provider)}/{Uri.EscapeDataString(subject)}");
        Assert.Equal(HttpStatusCode.NoContent, unlinked.StatusCode);
        Assert.Empty(await host.Users.GetLoginsAsync(userId));
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, subject));

        AssertSignedIn(await host.SignInFromANewBrowserAsync());
        Assert.Single(await host.Users.GetLoginsAsync(userId));
        Assert.True((await host.Admin.DeleteAsync($"/api/v1/profile/{userId}")).IsSuccessStatusCode);
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, subject));
        Assert.Empty(await AzureStores.UserIndexRowsAsync(azurite.ConnectionString, host.TablePrefix));
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AFirstSignInThatCannotBeLinked_LeavesNoAccountBehind(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        host.Links.Add = _ => Task.FromException(new IOException("link not written"));

        var failed = await host.SignInFromANewBrowserAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var id = Assert.Single(host.Factory.Provisioning.Provisioned);
        Assert.Equal(id, Assert.Single(host.Factory.Provisioning.Deprovisioned));
        Assert.Equal((id, Email, protocol), Assert.Single(host.Factory.AuthHook.UserDeletions));
        Assert.Null(await host.Users.GetAsync(id));
        Assert.Null(await host.Users.FindByEmailAsync(Email));
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
        Assert.Empty(await AzureStores.UserIndexRowsAsync(azurite.ConnectionString, host.TablePrefix));

        host.Links.Add = null;
        AssertSignedIn(await host.SignInFromANewBrowserAsync());
    }

    [Theory]
    [InlineData("oidc", false)]
    [InlineData("saml", false)]
    [InlineData("oidc", true)]
    [InlineData("saml", true)]
    public async Task AUserTakenBack_LeavesNothingAttachedToThem(string protocol, bool byTheCreatedHook)
    {
        await using var host = await StartAsync(protocol, Subject);
        var factory = host.Factory;
        await factory.ScimGroupStore.CreateAsync(new ScimGroup { Id = "g1", DisplayName = "Staff" });
        async Task AttachAsync(string userId)
        {
            await factory.OrganizationMembershipStore.UpsertAsync(
                new OrganizationMembership { OrganizationId = "org-1", UserId = userId });
            var group = (await factory.ScimGroupStore.GetAsync("g1"))!;
            group.MemberUserIds.Add(userId);
            Assert.True(await factory.ScimGroupStore.TryUpdateAsync(group));
            await factory.MfaStore.CreateCredentialAsync(
                new MfaCredential { Id = "totp", UserId = userId, Type = MfaCredentialType.Totp });
            await factory.GrantStore.StoreAsync(RefreshGrantFor(userId));
        }
        if (byTheCreatedHook)
            host.Created = AttachAsync;
        else
            factory.Provisioning.OnProvision = user => AttachAsync(user.Id);
        host.Links.Add = _ => Task.FromException(new IOException("link not written"));

        var failed = await host.SignInFromANewBrowserAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var id = Assert.Single(factory.Provisioning.Provisioned);
        Assert.Null(await host.Users.GetAsync(id));
        Assert.Empty(await factory.OrganizationMembershipStore.ListByUserAsync(id));
        Assert.Empty(await factory.ScimGroupStore.GetGroupsByUserIdAsync(id));
        Assert.Empty(await factory.MfaStore.GetCredentialsAsync(id));
        Assert.Empty(await factory.GrantStore.GetBySubjectAsync(id));
    }

    private static PersistedGrant RefreshGrantFor(string userId) => new()
    {
        Key = "rt-" + userId, Type = PersistedGrantTypes.RefreshToken, SubjectId = userId, ClientId = "test-client",
        Data = "{}", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
    };

    /// <summary>A link written and then reported as failed can already have been found, so its user stays.</summary>
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ASignInThatFoundTheLinkBeforeItsWriteFailed_KeepsItsUser(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        var written = new Gate();
        written.Arm();
        host.Links.Add = async write =>
        {
            host.Links.Add = null;
            await write();
            await written.ParkAsync();
            throw new IOException("the write's answer was lost");
        };

        var first = host.SignInFromANewBrowserAsync();
        await written.WaitUntilReachedAsync();
        var second = await host.SignInFromANewBrowserAsync();
        written.Release();
        var failed = await first.WaitAsync(TimeSpan.FromSeconds(30));

        AssertSignedIn(second);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var user = await host.Users.FindByEmailAsync(Email);
        Assert.NotNull(user);
        Assert.Equal(user.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
        Assert.Empty(host.Factory.Provisioning.Deprovisioned);
        Assert.Empty(host.Factory.AuthHook.UserDeletions);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ALinkThatLandedByHalf_KeepsItsUser_AndIsFinished(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        var logins = AzureStores.Table(azurite.ConnectionString, host.TablePrefix + "Logins");
        host.Links.Add = async write =>
        {
            host.Links.Add = null;
            await write();
            // Take the second of the two rows away again, leaving what a write that stopped between them leaves.
            await foreach (var row in logins.QueryAsync<TableEntity>())
            {
                if (row.RowKey.StartsWith("login|", StringComparison.Ordinal))
                    await logins.DeleteEntityAsync(row.PartitionKey, row.RowKey);
            }
            throw new IOException("the second row was not written");
        };

        var failed = await host.SignInFromANewBrowserAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var user = await host.Users.FindByEmailAsync(Email);
        Assert.NotNull(user);
        var listed = Assert.Single(await host.Users.GetLoginsAsync(user.Id));
        Assert.Equal((host.Provider, host.Subject), (listed.Provider, listed.ProviderKey));
    }

    /// <summary>Finishing the link can fail as the first write did; the user still stays and the link still works.</summary>
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ALandedLinkThatCannotBeFinished_StillKeepsItsUser(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        host.ChangeLog.Fail = true;

        var failed = await host.SignInFromANewBrowserAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var id = Assert.Single(host.Factory.Provisioning.Provisioned);
        Assert.NotNull(await host.Users.GetAsync(id));
        Assert.Empty(host.Factory.Provisioning.Deprovisioned);

        host.ChangeLog.Fail = false;
        AssertSignedIn(await host.SignInFromANewBrowserAsync());
        Assert.Equal(id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
    }

    /// <summary>When the link cannot even be looked up, it is not known to have landed, and the user is removed.</summary>
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AFailedLinkThatCannotBeLookedUp_LeavesNoAccountBehind(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        host.Links.Add = _ =>
        {
            host.Links.Find = new IOException("lookup unavailable");
            return Task.FromException(new IOException("link not written"));
        };

        var failed = await host.SignInFromANewBrowserAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Null(await host.Users.FindByEmailAsync(Email));
        Assert.Single(host.Factory.AuthHook.UserDeletions);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountThatAlreadyExisted_SurvivesAFailedLink(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        await host.Users.CreateAsync(new AuthUser
        {
            Id = "existing", Email = Email, NormalizedEmail = Email.ToUpperInvariant(), EmailConfirmed = true,
            SecurityStamp = "stamp",
        });
        host.ChangeLog.Fail = true;

        var failed = await host.SignInFromANewBrowserAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.NotNull(await host.Users.GetAsync("existing"));
        Assert.Empty(host.Factory.Provisioning.Deprovisioned);
        Assert.Empty(host.Factory.AuthHook.UserDeletions);
    }

    [Theory]
    [InlineData("oidc", true)]
    [InlineData("oidc", false)]
    [InlineData("saml", true)]
    [InlineData("saml", false)]
    public async Task ALinkToAUserWhoNoLongerExists_IsRewritten(string protocol, bool vouchesForTheDomain)
    {
        await using var host = await StartAsync(protocol, "subject-1", vouchesForTheDomain);
        await host.Users.AddLoginAsync(new ExternalLoginInfo
        {
            UserId = "gone", Provider = host.Provider, ProviderKey = host.Subject, DisplayName = "Acme",
        });

        foreach (var attempt in new[] { 1, 2 })
        {
            var response = await host.SignInFromANewBrowserAsync();
            await RecordAsync(host, attempt, response);
            AssertSignedIn(response);
        }

        var user = await host.Users.FindByEmailAsync(Email);
        Assert.Equal(user!.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
        Assert.Single(await host.Users.GetLoginsAsync(user.Id));
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AUserDeletedMidwayThroughTheCallback_IsSentBackWithAnError(string protocol)
    {
        // An account with no name, so the callback writes the one the upstream sends, and the delete lands before it.
        await using var host = await StartAsync(protocol, Subject, deletedBeforeUpdate: "existing");
        await host.Users.CreateAsync(new AuthUser
        {
            Id = "existing", Email = Email, NormalizedEmail = Email.ToUpperInvariant(), EmailConfirmed = true,
            SecurityStamp = "stamp",
        });

        var response = await host.SignInFromANewBrowserAsync();

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains($"error={protocol}_error", response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Null(await host.Users.GetAsync("existing"));
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
    }

    /// <summary>A first sign-in over a dead link that cannot write the new one takes its user back.</summary>
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ADeadLinkThatCannotBeRewritten_LeavesNoAccountBehind(string protocol)
    {
        await using var host = await StartAsync(protocol, "subject-1");
        await host.Users.AddLoginAsync(new ExternalLoginInfo
        {
            UserId = "gone", Provider = host.Provider, ProviderKey = host.Subject, DisplayName = "Acme",
        });
        host.Links.Add = _ => Task.FromException(new IOException("link not written"));

        var failed = await host.SignInFromANewBrowserAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Null(await host.Users.FindByEmailAsync(Email));

        host.Links.Add = null;
        AssertSignedIn(await host.SignInFromANewBrowserAsync());
        var user = await host.Users.FindByEmailAsync(Email);
        Assert.Equal(user!.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
    }

    private const string AcceptedNote = Authagonal.Server.Services.UserInviteOperations.ConfirmedByLinkAttribute;

    private static async Task<AuthUser> SeedAccountAsync(Host host, bool confirmed)
    {
        var account = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = Email,
            NormalizedEmail = Email.ToUpperInvariant(),
            EmailConfirmed = confirmed,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await host.Users.CreateAsync(account);
        return account;
    }

    /// <summary>Changes the account from elsewhere, once, just before the sign-in writes what <paramref name="at"/> picks.</summary>
    private static Func<bool> Overtake(Host host, Func<AuthUser, bool> at, Action<AuthUser> change)
    {
        var done = false;
        host.Links.BeforeUpdate = async writing =>
        {
            if (done || !at(writing)) return;
            done = true;
            var stored = (await host.Users.GetAsync(writing.Id))!;
            change(stored);
            await host.Users.UpdateAsync(stored);
        };
        return () => done;
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ASignInThatFillsInAName_GoesThroughOverAWriteFromElsewhere(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedAccountAsync(host, confirmed: true);
        var overtaken = Overtake(host, writing => !string.IsNullOrEmpty(writing.FirstName), stored => stored.CompanyName = "Elsewhere");

        AssertSignedIn(await host.SignInFromANewBrowserAsync());

        Assert.True(overtaken());
        var after = (await host.Users.GetAsync(account.Id))!;
        Assert.Equal("Elsewhere", after.CompanyName);
        Assert.False(string.IsNullOrEmpty(after.FirstName));
        Assert.Equal(account.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ATrustedSignInThatAdoptsAnAccount_GoesThroughOverAWriteFromElsewhere(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedAccountAsync(host, confirmed: false);
        var overtaken = Overtake(
            host, writing => writing.CustomAttributes.ContainsKey(AcceptedNote), stored => stored.CompanyName = "Elsewhere");

        AssertSignedIn(await host.SignInFromANewBrowserAsync());

        Assert.True(overtaken());
        var after = (await host.Users.GetAsync(account.Id))!;
        Assert.Equal("Elsewhere", after.CompanyName);
        Assert.Contains(AcceptedNote, after.CustomAttributes.Keys);
        Assert.Equal(account.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
    }

    [Theory]
    [InlineData("oidc", "deactivated")]
    [InlineData("saml", "deactivated")]
    [InlineData("oidc", "address")]
    [InlineData("saml", "address")]
    public async Task ATrustedSignInOfAnAccountDeactivatedOrMovedMeanwhile_SignsNobodyIn(string protocol, string change)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedAccountAsync(host, confirmed: false);
        var overtaken = Overtake(host, writing => writing.CustomAttributes.ContainsKey(AcceptedNote), stored =>
        {
            if (change == "deactivated")
            {
                stored.IsActive = false;
            }
            else
            {
                stored.Email = "moved@example.com";
                stored.NormalizedEmail = "MOVED@EXAMPLE.COM";
            }
        });

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(overtaken());
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("error=", response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Set-Cookie")
            && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(".Authagonal.Auth=", StringComparison.Ordinal)));
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
        if (change == "address")
            Assert.DoesNotContain(AcceptedNote, (await host.Users.GetAsync(account.Id))!.CustomAttributes.Keys);
    }

    [Theory]
    [InlineData("oidc", "name", "first name")]
    [InlineData("saml", "name", "first name")]
    [InlineData("oidc", "name", "organisation")]
    [InlineData("saml", "name", "organisation")]
    [InlineData("oidc", "name", "multi-factor")]
    [InlineData("saml", "name", "multi-factor")]
    [InlineData("oidc", "note", "first name")]
    [InlineData("saml", "note", "first name")]
    [InlineData("oidc", "note", "organisation")]
    [InlineData("saml", "note", "organisation")]
    public async Task ASignInWritingAgain_LeavesWhatWasChangedMeanwhile(string protocol, string overtakenWrite, string change)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedAccountAsync(host, confirmed: overtakenWrite == "name");
        if (change == "multi-factor")
        {
            var seeded = (await host.Users.GetAsync(account.Id))!;
            seeded.MfaEnabled = true;
            await host.Users.UpdateAsync(seeded);
        }
        var overtaken = Overtake(
            host,
            writing => overtakenWrite == "name"
                ? !string.IsNullOrEmpty(writing.LastName)
                : writing.CustomAttributes.ContainsKey(AcceptedNote),
            stored =>
            {
                if (change == "first name") stored.FirstName = "Administered";
                else if (change == "organisation") stored.OrganizationId = "org-elsewhere";
                else stored.MfaEnabled = false;
            });

        AssertSignedIn(await host.SignInFromANewBrowserAsync());

        Assert.True(overtaken());
        var after = (await host.Users.GetAsync(account.Id))!;
        if (change == "first name") Assert.Equal("Administered", after.FirstName);
        else if (change == "organisation") Assert.Equal("org-elsewhere", after.OrganizationId);
        else Assert.False(after.MfaEnabled);
    }

    [Theory]
    [InlineData("oidc", "deactivated")]
    [InlineData("saml", "deactivated")]
    [InlineData("oidc", "address")]
    [InlineData("saml", "address")]
    public async Task ASignInWritingANameToAnAccountDeactivatedOrMovedMeanwhile_SignsNobodyIn(string protocol, string change)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedAccountAsync(host, confirmed: true);
        var overtaken = Overtake(host, writing => !string.IsNullOrEmpty(writing.LastName), stored =>
        {
            if (change == "deactivated")
            {
                stored.IsActive = false;
            }
            else
            {
                stored.Email = "moved@example.com";
                stored.NormalizedEmail = "MOVED@EXAMPLE.COM";
            }
        });

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(overtaken());
        AssertNotSignedIn(response);
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
        var after = (await host.Users.GetAsync(account.Id))!;
        Assert.Equal(change != "deactivated", after.IsActive);
        if (change == "address")
            Assert.Equal("moved@example.com", after.Email);
    }

    // An organisation's connection at a domain nobody has verified writes no acceptance note.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnOrganisationsSignInOfAnAccountDeactivatedWhileItIsAdopted_SignsNobodyIn(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject, organizationId: "org-acme");
        var account = await SeedAccountAsync(host, confirmed: false);
        var done = false;
        host.Links.AfterUpdate = async written =>
        {
            if (done || !written.CustomAttributes.ContainsKey(FederatedAdoptionReset.Attribute)) return;
            done = true;
            await DeactivateAsync(host, written.Id);
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        AssertNotSignedIn(response);
        Assert.False((await host.Users.GetAsync(account.Id))!.IsActive);
    }

    // The account is read again after a removed member gets the organisation's tag back.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountDeactivatedBeforeItIsReadAgainForItsOrganisation_IsNotSignedIn(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject, organizationId: "org-acme");
        var account = await SeedAccountAsync(host, confirmed: true);
        var seeded = (await host.Users.GetAsync(account.Id))!;
        seeded.CustomAttributes[OrganizationOperations.ClearedTagAttribute + "org-acme"] = "1";
        await host.Users.UpdateAsync(seeded);
        var done = false;
        host.Links.Add = async write =>
        {
            await write();
            done = true;
            await DeactivateAsync(host, account.Id);
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        AssertNotSignedIn(response);
    }

    // The same, where the deactivation lands as the tag is being given back.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountDeactivatedAsItsOrganisationTagIsGivenBack_IsNotSignedIn(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject, organizationId: "org-acme");
        var account = await SeedAccountAsync(host, confirmed: true);
        var cleared = OrganizationOperations.ClearedTagAttribute + "org-acme";
        var seeded = (await host.Users.GetAsync(account.Id))!;
        seeded.CustomAttributes[cleared] = "1";
        await host.Users.UpdateAsync(seeded);
        var done = false;
        host.Links.AfterUpdate = async written =>
        {
            if (done || written.CustomAttributes.ContainsKey(cleared)) return;
            done = true;
            await DeactivateAsync(host, account.Id);
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        AssertNotSignedIn(response);
    }

    // A sign-in through the organisation's own connection accepts its invitation; one refused because the account
    // has been deactivated meanwhile accepts nothing.
    [Theory]
    [InlineData("oidc", false)]
    [InlineData("oidc", true)]
    [InlineData("saml", false)]
    [InlineData("saml", true)]
    public async Task ASignInRefusedForADeactivation_LeavesTheOrganisationsInvitationOpen(string protocol, bool deactivated)
    {
        await using var host = await StartAsync(protocol, Subject, organizationId: "org-acme");
        var account = await SeedAccountAsync(host, confirmed: true);
        var note = OpenInvitations.NoteAttribute + "org-acme";
        var seeded = (await host.Users.GetAsync(account.Id))!;
        seeded.CustomAttributes[note] = "1";
        await host.Users.UpdateAsync(seeded);
        var memberships = host.Factory.OrganizationMembershipStore.With("org-acme", account.Id, MembershipStatus.Invited);
        var done = false;
        host.Links.Add = async write =>
        {
            await write();
            done = true;
            if (deactivated) await DeactivateAsync(host, account.Id);
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        var row = (await memberships.GetAsync("org-acme", account.Id))!;
        var stored = (await host.Users.GetAsync(account.Id))!;
        if (deactivated)
        {
            AssertNotSignedIn(response);
            Assert.Equal(MembershipStatus.Invited, row.Status);
            Assert.Null(row.JoinedAt);
            Assert.True(stored.CustomAttributes.ContainsKey(note));
        }
        else
        {
            AssertSignedIn(response);
            Assert.Equal(MembershipStatus.Active, row.Status);
            Assert.NotNull(row.JoinedAt);
            Assert.False(stored.CustomAttributes.ContainsKey(note));
        }
    }

    private static async Task DeactivateAsync(Host host, string userId)
    {
        var stored = (await host.Users.GetAsync(userId))!;
        stored.IsActive = false;
        stored.SecurityStamp = Guid.NewGuid().ToString("N");
        await host.Users.UpdateAsync(stored);
    }

    private static void AssertNotSignedIn(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("error=", response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Set-Cookie")
            && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(".Authagonal.Auth=", StringComparison.Ordinal)));
    }

    private async Task<Host> StartAsync(
        string protocol, string subject, bool vouchesForTheDomain = true, string? deletedBeforeUpdate = null,
        string? organizationId = null)
    {
        var prefix = "fsi" + Guid.NewGuid().ToString("N")[..8];
        var changes = new FailingLoginChangeLog();
        var users = AzureStores.UserStore(azurite.ConnectionString, prefix, changes: changes);
        var oidc = new OidcMockHandler { Subject = subject, Email = Email, EmailVerified = true };
        var links = new LinkFaults();
        var factory = new AuthagonalTestFactory
        {
            AzuriteConnectionString = azurite.ConnectionString,
            OidcHttpHandler = oidc,
        };
        var host = new Host
        {
            Factory = factory, Users = users, TablePrefix = prefix, ChangeLog = changes, Subject = subject,
            Links = links, SignInAsync = null!,
        };
        factory.OverrideStores = services =>
        {
            services.AddSingleton(Intercept<IAuthHook>.Around(new TestAuthHook(), (method, args, call) =>
                method.Name == nameof(IAuthHook.OnUserCreatedAsync) && host.Created is { } created
                    ? created((string)args![0]!)
                    : call()));
            services.AddSingleton(links.Over(
                deletedBeforeUpdate is null ? users : DeletedBeforeUpdate.Wrap(users, deletedBeforeUpdate)));
        };

        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.SeedTestDataAsync();
        var token = await factory.GetAdminTokenAsync(client);
        host.Admin = factory.CreateClient();
        host.Admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (organizationId is not null)
        {
            await factory.Services.GetRequiredService<IOrganizationStore>().UpsertAsync(
                new Organization { Id = organizationId, Slug = organizationId, DisplayName = organizationId });
        }

        if (protocol == "oidc")
        {
            var id = await CreateAsync(client, token, "/api/v1/oidc/connections", new
            {
                connectionName = "Acme IdP",
                metadataLocation = $"{oidc.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                allowedDomains = vouchesForTheDomain ? new[] { "example.com" } : [],
                organizationId,
                jitProvisioningEnabled = true,
            });
            host.Provider = $"oidc:{id}";
            host.SignInAsync = async browser =>
            {
                var login = await browser.GetAsync($"/oidc/{id}/login?returnUrl=/");
                var query = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
                oidc.Nonce = query["nonce"]!;
                return await browser.GetAsync(
                    $"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(query["state"]!)}");
            };
        }
        else
        {
            var id = await CreateAsync(client, token, "/api/v1/saml/connections", new
            {
                connectionName = "ADFS",
                entityId = "https://sp.test/adfs",
                metadataXml = SamlTestHelper.BuildIdpMetadata(),
                allowedDomains = vouchesForTheDomain ? new[] { "example.com" } : [],
                organizationId,
                jitProvisioningEnabled = true,
            });
            host.Provider = $"saml:{id}";
            host.SignInAsync = async browser =>
            {
                var login = await browser.GetAsync($"/saml/{id}/login");
                var response = SamlTestHelper.BuildSignedResponse(
                    $"{AuthagonalTestFactory.TestIssuer}/saml/{id}/acs", "https://sp.test/adfs", subject,
                    inResponseTo: RequestId(login.Headers.Location!), email: Email, firstName: "Jane", lastName: "Smith");
                return await browser.PostAsync($"/saml/{id}/acs",
                    new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));
            };
        }

        return host;
    }

    private async Task RecordAsync(Host host, int attempt, HttpResponseMessage response)
    {
        var user = await host.Users.FindByEmailAsync(Email);
        string link;
        try { link = (await host.Users.FindLoginAsync(host.Provider, host.Subject)) is null ? "none" : "found"; }
        catch (Exception ex) { link = ex.GetType().Name; }
        var body = await response.Content.ReadAsStringAsync();
        output.WriteLine($"SURFACE76 {host.Provider[..4].ToUpperInvariant()} sign-in {attempt}: " +
            $"status={(int)response.StatusCode} location={response.Headers.Location} " +
            $"userRow={(user is null ? "none" : "exists")} link={link} body={body[..Math.Min(body.Length, 120)]}");
    }

    // Adopting an account that was prepared with a password and a factor makes three writes to it: "password" and
    // "factors" clear those, and "record" remembers that they were.
    private static Func<AuthUser, bool> AdoptionWrite(string write) => writing => write switch
    {
        "password" => writing.PasswordHash is null && writing.MfaEnabled,
        "factors" => writing.PasswordHash is null && !writing.MfaEnabled
            && !writing.CustomAttributes.ContainsKey(FederatedAdoptionReset.Attribute),
        _ => writing.CustomAttributes.ContainsKey(FederatedAdoptionReset.Attribute),
    };

    private static async Task<AuthUser> SeedPreparedAccountAsync(Host host)
    {
        var account = await SeedAccountAsync(host, confirmed: false);
        var stored = (await host.Users.GetAsync(account.Id))!;
        stored.PasswordHash = host.Factory.Services.GetRequiredService<PasswordHasher>().HashPassword("Somebody-Elses-1!");
        stored.MfaEnabled = true;
        await host.Users.UpdateAsync(stored);
        return stored;
    }

    private static void AssertRefusedWithServerError(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie")
            && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(".Authagonal.Auth=", StringComparison.Ordinal)));
    }

    // The name write reads the account again, so it can come back confirmed although the take-over of its sign-in
    // methods was decided while it was not.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnOwnerWhoConfirmsDuringTheFirstSignIn_KeepsThePasswordJustSet(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedAccountAsync(host, confirmed: false);
        var owners = host.Factory.Services.GetRequiredService<PasswordHasher>().HashPassword("The-Owners-1!");
        var overtaken = Overtake(host, writing => !string.IsNullOrEmpty(writing.FirstName), stored =>
        {
            stored.EmailConfirmed = true;
            stored.PasswordHash = owners;
            stored.SecurityStamp = Guid.NewGuid().ToString("N");
        });

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(overtaken());
        AssertNotSignedIn(response);
        Assert.Equal(owners, (await host.Users.GetAsync(account.Id))!.PasswordHash);
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));

        // Judged afresh, on an account that is confirmed now.
        AssertSignedIn(await host.SignInFromANewBrowserAsync());
        Assert.Equal(owners, (await host.Users.GetAsync(account.Id))!.PasswordHash);
        Assert.Equal(account.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
    }

    [Theory]
    [InlineData("oidc", "password")]
    [InlineData("saml", "password")]
    [InlineData("oidc", "factors")]
    [InlineData("saml", "factors")]
    [InlineData("oidc", "record")]
    [InlineData("saml", "record")]
    public async Task AnAdoptionWriteOvertakenFromElsewhere_IsMadeAgain(string protocol, string write)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedPreparedAccountAsync(host);
        var overtaken = Overtake(host, AdoptionWrite(write), stored => stored.CompanyName = "Elsewhere");

        AssertSignedIn(await host.SignInFromANewBrowserAsync());

        Assert.True(overtaken());
        var after = (await host.Users.GetAsync(account.Id))!;
        Assert.Equal("Elsewhere", after.CompanyName);
        Assert.Null(after.PasswordHash);
        Assert.False(after.MfaEnabled);
        Assert.Contains(FederatedAdoptionReset.Attribute, after.CustomAttributes.Keys);
        Assert.Equal(account.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
    }

    [Theory]
    [InlineData("oidc", "password")]
    [InlineData("saml", "password")]
    [InlineData("oidc", "factors")]
    [InlineData("saml", "factors")]
    [InlineData("oidc", "record")]
    [InlineData("saml", "record")]
    public async Task AnAccountDeactivatedAsAnAdoptionWritesIt_IsNotSignedIn(string protocol, string write)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedPreparedAccountAsync(host);
        var overtaken = Overtake(host, AdoptionWrite(write), stored =>
        {
            stored.IsActive = false;
            stored.SecurityStamp = Guid.NewGuid().ToString("N");
        });

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(overtaken());
        var after = (await host.Users.GetAsync(account.Id))!;
        Assert.False(after.IsActive);
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
        if (write == "password")
        {
            // Nothing has been removed yet, and nothing is.
            AssertRefusedWithServerError(response);
            Assert.Equal(account.PasswordHash, after.PasswordHash);
        }
        else
        {
            AssertNotSignedIn(response);
            Assert.Contains("account_disabled", response.Headers.Location!.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("oidc", "confirmed")]
    [InlineData("saml", "confirmed")]
    [InlineData("oidc", "moved")]
    [InlineData("saml", "moved")]
    [InlineData("oidc", "adopted")]
    [InlineData("saml", "adopted")]
    public async Task AnAccountThatNoLongerCallsForTheRemoval_KeepsItsPassword(string protocol, string change)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedPreparedAccountAsync(host);
        var overtaken = Overtake(host, AdoptionWrite("password"), stored =>
        {
            if (change == "confirmed")
            {
                stored.EmailConfirmed = true;
            }
            else if (change == "moved")
            {
                stored.Email = "moved@example.com";
                stored.NormalizedEmail = "MOVED@EXAMPLE.COM";
            }
            else
            {
                stored.CustomAttributes[FederatedAdoptionReset.Attribute] = "trusted|" + stored.NormalizedEmail;
            }
        });

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(overtaken());
        AssertRefusedWithServerError(response);
        var after = (await host.Users.GetAsync(account.Id))!;
        Assert.Equal(account.PasswordHash, after.PasswordHash);
        Assert.True(after.MfaEnabled);
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
    }

    // A record made for an address the account has just been moved to would spare it at that address.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountMovedAsTheAdoptionIsRemembered_IsNotLinked(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedPreparedAccountAsync(host);
        var overtaken = Overtake(host, AdoptionWrite("record"), stored =>
        {
            stored.Email = "moved@example.com";
            stored.NormalizedEmail = "MOVED@EXAMPLE.COM";
        });

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(overtaken());
        AssertRefusedWithServerError(response);
        Assert.DoesNotContain(
            FederatedAdoptionReset.Attribute, (await host.Users.GetAsync(account.Id))!.CustomAttributes.Keys);
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
    }

    [Theory]
    [InlineData("oidc", "password")]
    [InlineData("saml", "password")]
    [InlineData("oidc", "factors")]
    [InlineData("saml", "factors")]
    [InlineData("oidc", "record")]
    [InlineData("saml", "record")]
    public async Task AnAdoptionWriteOvertakenEveryTime_LinksNothing(string protocol, string write)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedPreparedAccountAsync(host);
        var matches = AdoptionWrite(write);
        var overtakings = 0;
        host.Links.BeforeUpdate = async writing =>
        {
            if (!matches(writing)) return;
            var stored = (await host.Users.GetAsync(writing.Id))!;
            stored.CompanyName = $"Elsewhere {++overtakings}";
            await host.Users.UpdateAsync(stored);
        };

        var response = await host.SignInFromANewBrowserAsync();

        AssertRefusedWithServerError(response);
        Assert.Equal(5, overtakings);
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
        var after = (await host.Users.GetAsync(account.Id))!;
        Assert.DoesNotContain(FederatedAdoptionReset.Attribute, after.CustomAttributes.Keys);
        Assert.Equal(write == "password" ? account.PasswordHash : null, after.PasswordHash);
    }

    private static void AssertSignedIn(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.DoesNotContain("error=", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    private static async Task<string> CreateAsync(HttpClient client, string token, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"create failed: {response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
    }

    private static string RequestId(Uri redirect)
    {
        var query = HttpUtility.ParseQueryString(redirect.Query);
        using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(deflate, Encoding.UTF8);
        var doc = new XmlDocument();
        doc.LoadXml(reader.ReadToEnd());
        return doc.DocumentElement!.Attributes["ID"]!.Value;
    }
}
