using System.Collections.Concurrent;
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
using Microsoft.Extensions.Logging;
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
    // The test host allows insecure cookies, so the session cookie keeps the framework's name.
    private const string SessionCookie = ".AspNetCore.Cookies=";

    /// <summary>Fails the change-log write that follows the two login rows, leaving both behind.</summary>
    private sealed class FailingLoginChangeLog : IChangeWriter
    {
        public bool Fail { get; set; }
        /// <summary>Run once, after an account's row is written and before its address is.</summary>
        public Func<Task>? AfterUserRow { get; set; }

        public Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        {
            if (Fail && tableName == "UserLogins")
                throw new InvalidOperationException("change log unavailable");
            if (tableName != "Users" || AfterUserRow is not { } then)
                return Task.CompletedTask;

            AfterUserRow = null;
            return then();
        }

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
        /// <summary>Replaces <see cref="IUserStore.CreateAsync"/>; it is handed the real write.</summary>
        public Func<Func<Task>, Task>? Create { get; set; }
        /// <summary>Replaces <see cref="IUserStore.FindByEmailAsync"/>; it is handed the real read.</summary>
        public Func<Func<Task<AuthUser?>>, Task<AuthUser?>>? FindByEmail { get; set; }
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
            nameof(IUserStore.CreateAsync) when Create is { } create => create(() => (Task)call()!),
            nameof(IUserStore.FindByEmailAsync) when FindByEmail is { } find => find(() => (Task<AuthUser?>)call()!),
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
        /// <summary>
        /// Stands in for each read and write of one membership; it is handed the method's name and the real call.
        /// </summary>
        public Func<string, Func<Task>, Task>? Memberships { get; set; }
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

    /// <summary>Runs <paramref name="other"/> once, just before the sign-in creates its account.</summary>
    private static Func<bool> AsItCreates(Host host, Func<Task> other)
    {
        var done = false;
        host.Links.Create = async write =>
        {
            if (!done)
            {
                done = true;
                await other();
            }
            await write();
        };
        return () => done;
    }

    // Two first sign-ins of one new person: the other one runs, whole, just as this one is about to create the account.
    [Theory]
    [InlineData("oidc", true)]
    [InlineData("saml", true)]
    [InlineData("oidc", false)]
    [InlineData("saml", false)]
    public async Task TheSecondOfTwoFirstSignInsAtOnce_SignsInToTheAccountTheFirstMade(string protocol, bool vouchesForTheDomain)
    {
        await using var host = await StartAsync(protocol, Subject, vouchesForTheDomain);
        HttpResponseMessage? first = null;
        var ran = AsItCreates(host, async () => first = await host.SignInFromANewBrowserAsync());

        var second = await host.SignInFromANewBrowserAsync();

        Assert.True(ran());
        AssertSessionOpened(first!);
        AssertSessionOpened(second);
        var account = (await host.Users.FindByEmailAsync(Email))!;
        Assert.Equal(account.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
        Assert.Single(await host.Users.GetLoginsAsync(account.Id));
    }

    // The same where the upstream subject is the local id, so it is the id that the second finds taken.
    [Fact]
    public async Task TheSecondOfTwoFirstSignInsUnderTheUpstreamSubject_SignsInToo()
    {
        await using var host = await StartAsync("oidc", "subject-1");
        await UseTheUpstreamSubjectAsync(host);
        HttpResponseMessage? first = null;
        var ran = AsItCreates(host, async () => first = await host.SignInFromANewBrowserAsync());

        var second = await host.SignInFromANewBrowserAsync();

        Assert.True(ran());
        AssertSessionOpened(first!);
        AssertSessionOpened(second);
        Assert.Equal("subject-1", (await host.Users.FindByEmailAsync(Email))!.Id);
    }

    // The other is between its two writes: the account's row is there, and its address does not find it yet.
    [Fact]
    public async Task AFirstSignInThatFindsItsIdTakenAndNotItsAddress_IsSentBack()
    {
        await using var host = await StartAsync("oidc", "subject-1");
        await UseTheUpstreamSubjectAsync(host);
        HttpResponseMessage? second = null;
        ExternalLoginInfo? linked = null;
        host.ChangeLog.AfterUserRow = async () =>
        {
            second = await host.SignInFromANewBrowserAsync();
            linked = await host.Users.FindLoginAsync(host.Provider, host.Subject);
        };

        var first = await host.SignInFromANewBrowserAsync();

        AssertStopped(second!, "oidc");
        Assert.Null(linked);
        AssertSessionOpened(first);
        Assert.Equal("subject-1", (await host.Users.FindByEmailAsync(Email))!.Id);
        Assert.Single(await host.Users.GetLoginsAsync("subject-1"));
    }

    private static async Task UseTheUpstreamSubjectAsync(Host host)
    {
        var connections = host.Factory.Services.GetRequiredService<IOidcProviderStore>();
        var connection = (await connections.GetAsync(host.Provider["oidc:".Length..]))!;
        connection.UseUpstreamSubjectAsUserId = true;
        await connections.UpsertAsync(connection);
    }

    // The other has made the account and not yet linked it.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AFirstSignInWhoseAccountWasJustMade_SignsInToIt(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        AuthUser? made = null;
        var ran = AsItCreates(host, async () => made = await SeedAccountAsync(host, confirmed: true));

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(ran());
        AssertSessionOpened(response);
        Assert.Equal(made!.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
    }

    // The address was taken by an account this connection may not adopt: finding it taken links nothing.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAddressTakenByAnotherAccountMidwayThroughAFirstSignIn_IsNotLinked(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject, vouchesForTheDomain: false);
        AuthUser? other = null;
        var ran = AsItCreates(host, async () => other = await SeedAccountAsync(host, confirmed: true));

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(ran());
        AssertStopped(response, protocol);
        Assert.Equal(other!.Id, (await host.Users.FindByEmailAsync(Email))!.Id);
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));

        // Signing in again finds the account in the ordinary way, and is told why not.
        var again = await host.SignInFromANewBrowserAsync();
        AssertNotSignedIn(again);
        Assert.Contains("error=access_denied", again.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAddressFoundTakenTwice_SendsTheSignInBack(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        var creates = 0;
        var lookups = 0;
        host.Links.Create = async write =>
        {
            if (++creates == 1) await SeedAccountAsync(host, confirmed: true);
            await write();
        };
        // The second lookup, before the second create, does not see the account.
        host.Links.FindByEmail = read => ++lookups == 3 ? Task.FromResult<AuthUser?>(null) : read();

        var response = await host.SignInFromANewBrowserAsync();

        Assert.Equal(2, creates);
        AssertStopped(response, protocol);
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
    }

    private static void AssertSessionOpened(HttpResponseMessage response)
    {
        AssertSignedIn(response);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(SessionCookie, StringComparison.Ordinal));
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
            && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(SessionCookie, StringComparison.Ordinal)));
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

    // The same, where the account is switched off, or its sessions are ended, as the tag is being given back. The
    // membership the sign-in made goes, an invitation it accepted is open again, and the tag comes off again, with its
    // note back.
    [Theory]
    [InlineData("oidc", "deactivated", false)]
    [InlineData("oidc", "deactivated", true)]
    [InlineData("saml", "deactivated", false)]
    [InlineData("saml", "deactivated", true)]
    [InlineData("oidc", "sessions ended", false)]
    [InlineData("oidc", "sessions ended", true)]
    [InlineData("saml", "sessions ended", false)]
    [InlineData("saml", "sessions ended", true)]
    public async Task AnAccountChangedAsItsOrganisationTagIsGivenBack_IsNotSignedIn(
        string protocol, string change, bool invited)
    {
        await using var host = await StartAsync(protocol, Subject, organizationId: "org-acme");
        var account = await SeedAccountAsync(host, confirmed: true);
        var cleared = OrganizationOperations.ClearedTagAttribute + "org-acme";
        var note = OpenInvitations.NoteAttribute + "org-acme";
        var seeded = (await host.Users.GetAsync(account.Id))!;
        seeded.CustomAttributes[cleared] = "1|org-acme";
        if (invited)
            seeded.CustomAttributes[note] = "1";
        await host.Users.UpdateAsync(seeded);
        var memberships = host.Factory.OrganizationMembershipStore;
        if (invited)
        {
            memberships.With("org-acme", account.Id, MembershipStatus.Invited);
            var invitation = (await memberships.GetAsync("org-acme", account.Id))!;
            invitation.InvitedAt = invitation.CreatedAt;
        }

        var done = false;
        host.Links.AfterUpdate = async written =>
        {
            if (done || written.CustomAttributes.ContainsKey(cleared)) return;
            done = true;
            if (change == "deactivated")
            {
                await DeactivateAsync(host, account.Id);
            }
            else
            {
                var stored = (await host.Users.GetAsync(account.Id))!;
                stored.SecurityStamp = Guid.NewGuid().ToString("N");
                await host.Users.UpdateAsync(stored);
            }
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        if (change == "deactivated")
            AssertNotSignedIn(response);
        else
            AssertStopped(response, protocol);
        var after = await memberships.GetAsync("org-acme", account.Id);
        if (invited)
        {
            Assert.Equal((MembershipStatus.Invited, false), (after!.Status, after.JoinedAt is not null));
            Assert.Equal("1", (await host.Users.GetAsync(account.Id))!.CustomAttributes[note]);
        }
        else
        {
            Assert.Null(after);
        }
        var untagged = (await host.Users.GetAsync(account.Id))!;
        Assert.Null(untagged.OrganizationId);
        Assert.Equal("1|org-acme", untagged.CustomAttributes.GetValueOrDefault(cleared));
    }

    // Only what the sign-in did is undone: a tag the account had before it, or one set since the tag was given back,
    // stays.
    [Theory]
    [InlineData("oidc", "deactivated", true)]
    [InlineData("oidc", "deactivated", false)]
    [InlineData("saml", "deactivated", true)]
    [InlineData("saml", "deactivated", false)]
    [InlineData("oidc", "sessions ended", true)]
    [InlineData("oidc", "sessions ended", false)]
    [InlineData("saml", "sessions ended", true)]
    [InlineData("saml", "sessions ended", false)]
    public async Task ATagThisSignInDidNotPutOn_StaysAsItIsRefused(string protocol, string change, bool hadOne)
    {
        await using var host = await StartAsync(protocol, Subject, organizationId: "org-acme");
        var account = await SeedAccountAsync(host, confirmed: true);
        var cleared = OrganizationOperations.ClearedTagAttribute + "org-acme";
        var seeded = (await host.Users.GetAsync(account.Id))!;
        seeded.CustomAttributes[cleared] = "1|org-acme";
        if (hadOne)
            seeded.OrganizationId = "org-acme";
        await host.Users.UpdateAsync(seeded);

        var done = false;
        host.Links.AfterUpdate = async written =>
        {
            if (done || written.CustomAttributes.ContainsKey(cleared)) return;
            done = true;
            var stored = (await host.Users.GetAsync(account.Id))!;
            if (!hadOne)
                stored.OrganizationId = "org-other";
            if (change == "deactivated")
                stored.IsActive = false;
            else
                stored.SecurityStamp = Guid.NewGuid().ToString("N");
            await host.Users.UpdateAsync(stored);
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        if (change == "deactivated")
            AssertNotSignedIn(response);
        else
            AssertStopped(response, protocol);
        var after = (await host.Users.GetAsync(account.Id))!;
        Assert.Equal(hadOne ? "org-acme" : "org-other", after.OrganizationId);
        Assert.Equal("1|org-acme", after.CustomAttributes.GetValueOrDefault(cleared));
    }

    // The account's id is held and the address is nobody's, so nothing is there to sign in to. What stopped the
    // create may be something else that leaves the id held, so it is logged.
    [Fact]
    public async Task ASignInWhoseIdIsTaken_LogsWhatStoppedTheCreate()
    {
        await using var host = await StartAsync("oidc", "subject-1");
        await UseTheUpstreamSubjectAsync(host);
        await host.Users.CreateAsync(new AuthUser
        {
            Id = "subject-1",
            Email = "other@example.com",
            NormalizedEmail = "OTHER@EXAMPLE.COM",
        });
        var log = new CapturedLog();
        host.Factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);

        var response = await host.SignInFromANewBrowserAsync();

        AssertStopped(response, "oidc");
        var warning = Assert.Single(log.Entries,
            e => e.Level == LogLevel.Warning && e.Message.Contains("found the id taken"));
        Assert.NotNull(warning.Exception);
        Assert.Contains(host.Provider["oidc:".Length..], warning.Message);
        Assert.DoesNotContain("subject-1", warning.Message);
    }

    private sealed class CapturedLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, formatter(state, exception), exception));

        public void Dispose()
        {
        }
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

    // Nothing writes the account again before the link, so a change landing there is only seen by reading it after.
    [Theory]
    [InlineData("oidc", "address")]
    [InlineData("saml", "address")]
    [InlineData("oidc", "deactivated")]
    [InlineData("saml", "deactivated")]
    [InlineData("oidc", "deleted")]
    [InlineData("saml", "deleted")]
    public async Task AnAccountChangedAsItIsLinked_IsNotSignedIn(string protocol, string change)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedAccountAsync(host, confirmed: true);
        var done = false;
        host.Links.Add = async write =>
        {
            done = true;
            await ChangeFromElsewhereAsync(host, account.Id, change);
            await write();
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        if (change == "deactivated")
        {
            // Only switched off: the login is there for when the account is on again.
            AssertNotSignedIn(response);
            Assert.Contains("error=account_disabled&", response.Headers.Location!.ToString(), StringComparison.Ordinal);
            Assert.Equal(account.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))?.UserId);
            return;
        }
        AssertStopped(response, protocol, change == "deleted"
            ? "This account no longer exists."
            : "This account was changed while signing in. Please sign in again.");
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
        Assert.Empty(await host.Users.GetLoginsAsync(account.Id));
    }

    // A host may switch new accounts off until somebody approves them. The login stays, so the person gets in once the
    // account is on, through a connection that could not adopt it by its address.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ANewAccountSwitchedOffByItsHost_GetsInOnceActivated(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject, vouchesForTheDomain: false);
        host.Created = id => DeactivateAsync(host, id);

        var refused = await host.SignInFromANewBrowserAsync();

        var account = (await host.Users.FindByEmailAsync(Email))!;
        var approved = await host.Admin.PutAsJsonAsync("/api/v1/profile", new { userId = account.Id, isActive = true });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        host.Created = null;
        AssertSignedIn(await host.SignInFromANewBrowserAsync());
        AssertNotSignedIn(refused);
    }

    // Another sign-in linked the same login since this one looked for it: that link is not this one's to take off.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ALoginThatWasThereBeforeTheLink_IsKept(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedAccountAsync(host, confirmed: true);
        var linked = Overtake(host, writing => !string.IsNullOrEmpty(writing.LastName), _ => { });
        var overtake = host.Links.BeforeUpdate!;
        host.Links.BeforeUpdate = async writing =>
        {
            if (!linked())
            {
                await host.Users.AddLoginAsync(new ExternalLoginInfo
                {
                    UserId = account.Id, Provider = host.Provider, ProviderKey = host.Subject, DisplayName = "Acme",
                });
            }
            await overtake(writing);
        };
        host.Links.Add = async write =>
        {
            await ChangeFromElsewhereAsync(host, account.Id, "address");
            await write();
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(linked());
        AssertStopped(response, protocol);
        Assert.Equal(account.Id, (await host.Users.FindLoginAsync(host.Provider, host.Subject))!.UserId);
        Assert.Single(await host.Users.GetLoginsAsync(account.Id));
    }

    private static async Task ChangeFromElsewhereAsync(Host host, string userId, string change)
    {
        if (change == "deleted")
        {
            await host.Users.DeleteAsync(userId);
        }
        else if (change == "deactivated")
        {
            await DeactivateAsync(host, userId);
        }
        else
        {
            var stored = (await host.Users.GetAsync(userId))!;
            stored.Email = "moved@example.com";
            stored.NormalizedEmail = "MOVED@EXAMPLE.COM";
            await host.Users.UpdateAsync(stored);
        }
    }

    // An administrator writing the member after the sign-in has, and before it is refused: what they wrote stays, but
    // for the acceptance, which comes off with no session to show for it, also where they set the member active
    // themselves. A row removed and added again is not this sign-in's: it and its ended invitation are left as they
    // are.
    [Theory]
    [InlineData("oidc", "active")]
    [InlineData("saml", "active")]
    [InlineData("oidc", "roles")]
    [InlineData("saml", "roles")]
    [InlineData("oidc", "suspended")]
    [InlineData("saml", "suspended")]
    [InlineData("oidc", "added again")]
    [InlineData("saml", "added again")]
    public async Task AnAdministratorsWriteBeforeARefusedSignInIsTakenBack_KeepsAllButTheAcceptance(
        string protocol, string wrote)
    {
        await using var host = await StartAsync(protocol, Subject, organizationId: "org-acme");
        var account = await SeedAccountAsync(host, confirmed: true);
        var note = OpenInvitations.NoteAttribute + "org-acme";
        var seeded = (await host.Users.GetAsync(account.Id))!;
        seeded.CustomAttributes[note] = "1";
        await host.Users.UpdateAsync(seeded);
        var memberships = await InvitedAsync(host, account.Id);

        var done = false;
        OrganizationMembership? left = null;
        host.Memberships = async (method, write) =>
        {
            await write();
            if (done || method != nameof(IOrganizationMembershipStore.ReplaceIfUnchangedAsync))
                return;
            done = true;
            var members = "/api/v1/organizations/org-acme/members";
            if (wrote == "added again")
            {
                (await host.Admin.DeleteAsync($"{members}/{account.Id}")).EnsureSuccessStatusCode();
                (await host.Admin.PostAsJsonAsync(members, new { userId = account.Id, status = "active" }))
                    .EnsureSuccessStatusCode();
            }
            else
            {
                var put = await host.Admin.PutAsJsonAsync($"{members}/{account.Id}",
                    wrote == "roles" ? (object)new { roles = new[] { "Billing" } } : new { status = wrote });
                Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            }
            left = Copy(await memberships.GetAsync("org-acme", account.Id));
            await DeactivateAsync(host, account.Id);
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        AssertNotSignedIn(response);
        var after = (await memberships.GetAsync("org-acme", account.Id))!;
        var noted = (await host.Users.GetAsync(account.Id))!.CustomAttributes.ContainsKey(note);
        if (wrote == "added again")
        {
            Assert.True(after.IsSameRowAs(left!), $"{after.Status}, joined {after.JoinedAt}");
            Assert.False(noted);
            return;
        }

        var status = wrote == "suspended" ? MembershipStatus.Suspended : MembershipStatus.Invited;
        Assert.Equal((status, false, true), (after.Status, after.JoinedAt is not null, noted));
        if (wrote == "roles")
            Assert.Equal(["Billing"], after.Roles);
    }

    // A directory writing the member between the binding and the last read of the account, here in the change that
    // refuses the sign-in: a new userName, which moves the address, or a new externalId beside a deactivation.
    [Theory]
    [InlineData("oidc", "userName")]
    [InlineData("saml", "userName")]
    [InlineData("oidc", "externalId")]
    [InlineData("saml", "externalId")]
    public async Task ADirectorysWriteBeforeARefusedSignInIsTakenBack_LeavesTheInvitationOpen(
        string protocol, string wrote)
    {
        const string moved = "jsmith@example-two.com";
        await using var host = await StartAsync(protocol, Subject, organizationId: "org-acme");
        await host.Factory.Services.GetRequiredService<IOrganizationStore>().UpsertAsync(new Organization
        {
            Id = "org-acme", Slug = "org-acme", DisplayName = "org-acme",
            Domains =
            [
                new OrganizationDomain { Domain = "example.com", VerifiedAt = DateTimeOffset.UtcNow },
                new OrganizationDomain { Domain = "example-two.com", VerifiedAt = DateTimeOffset.UtcNow },
            ],
        });
        var account = await SeedAccountAsync(host, confirmed: true);
        var memberships = await InvitedAsync(host, account.Id, "org-admin");
        var (_, token) = await host.Factory.SeedScimClientAsync("directory-acme", "org-acme", organizationScoped: true);
        using var directory = host.Factory.CreateClient();
        directory.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var done = false;
        host.Memberships = async (method, write) =>
        {
            await write();
            if (done || method != nameof(IOrganizationMembershipStore.ReplaceIfUnchangedAsync))
                return;
            done = true;
            var patched = await directory.PatchAsJsonAsync($"/scim/v2/Users/{account.Id}", new
            {
                Operations = new[]
                {
                    new { op = "Replace", path = wrote, value = wrote == "userName" ? moved : "entra-7" },
                },
            });
            Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
            if (wrote == "externalId")
                await DeactivateAsync(host, account.Id);
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        AssertNotSignedIn(response);
        var after = (await memberships.GetAsync("org-acme", account.Id))!;
        Assert.Equal((MembershipStatus.Invited, false), (after.Status, after.JoinedAt is not null));
        Assert.Equal(["org-admin"], after.Roles);
        if (wrote == "userName")
        {
            Assert.Equal(moved, after.Scim!.UserName);
            Assert.Equal(moved, (await host.Users.GetAsync(account.Id))!.Email);
        }
        else
        {
            Assert.Equal("entra-7", after.Scim!.ExternalId);
        }
    }

    // An invitation of the account to org-acme, as an administrator's add makes it.
    private static async Task<WritableOrganizationMembershipStore> InvitedAsync(
        Host host, string userId, params string[] roles)
    {
        var memberships = host.Factory.OrganizationMembershipStore.With("org-acme", userId, MembershipStatus.Invited);
        var invited = (await memberships.GetAsync("org-acme", userId))!;
        invited.InvitedAt = invited.CreatedAt;
        invited.Roles = [.. roles];
        return memberships;
    }

    // The binding writes the membership after the account has been read for it, so a change landing between the two is
    // only seen by reading once more. What the binding wrote is then taken back.
    [Theory]
    [InlineData("oidc", "invited", "deactivated")]
    [InlineData("saml", "invited", "deactivated")]
    [InlineData("oidc", "invited", "address")]
    [InlineData("saml", "invited", "address")]
    [InlineData("oidc", "invited", "deleted")]
    [InlineData("saml", "invited", "deleted")]
    [InlineData("oidc", "suspended invitation", "deactivated")]
    [InlineData("saml", "suspended invitation", "deactivated")]
    [InlineData("oidc", "none", "deactivated")]
    [InlineData("saml", "none", "deactivated")]
    [InlineData("oidc", "active", "deactivated")]
    [InlineData("saml", "active", "deactivated")]
    public async Task AnAccountChangedAsItsMembershipIsBound_LeavesTheMembershipAsItWas(
        string protocol, string held, string change)
    {
        await using var host = await StartAsync(protocol, Subject, organizationId: "org-acme");
        var account = await SeedAccountAsync(host, confirmed: true);
        var note = OpenInvitations.NoteAttribute + "org-acme";
        var memberships = host.Factory.OrganizationMembershipStore;
        if (held is "invited" or "suspended invitation")
        {
            var seeded = (await host.Users.GetAsync(account.Id))!;
            seeded.CustomAttributes[note] = "1";
            await host.Users.UpdateAsync(seeded);
            memberships.With("org-acme", account.Id, MembershipStatus.Invited);
            if (held == "suspended invitation")
            {
                var row = (await memberships.GetAsync("org-acme", account.Id))!;
                row.Status = MembershipStatus.Suspended;
                row.InvitedAt = row.CreatedAt;
            }
        }
        else if (held == "active")
        {
            memberships.With("org-acme", account.Id);
        }

        var before = Copy(await memberships.GetAsync("org-acme", account.Id));
        // An active member is written nothing, so the change lands as the binding reads the row.
        var at = held == "active"
            ? nameof(IOrganizationMembershipStore.GetAsync)
            : nameof(IOrganizationMembershipStore.ReplaceIfUnchangedAsync);
        var done = false;
        host.Memberships = async (method, write) =>
        {
            if (!done && method == at)
            {
                done = true;
                await ChangeFromElsewhereAsync(host, account.Id, change);
            }
            await write();
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        AssertNotSignedIn(response);
        var after = await memberships.GetAsync("org-acme", account.Id);
        if (before is null)
            Assert.Null(after);
        else
            Assert.True(after!.IsSameRowAs(before), $"{after.Status}, joined {after.JoinedAt}");
        if (change != "deleted" && held is "invited" or "suspended invitation")
            Assert.Equal("1", (await host.Users.GetAsync(account.Id))!.CustomAttributes[note]);
    }

    // What somebody else has written to the row since stands: only the acceptance comes off.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ASuspensionMadeAfterTheInvitationWasAccepted_Stands(string protocol)
    {
        await using var host = await StartAsync(protocol, Subject, organizationId: "org-acme");
        var account = await SeedAccountAsync(host, confirmed: true);
        var memberships = host.Factory.OrganizationMembershipStore.With("org-acme", account.Id, MembershipStatus.Invited);
        var done = false;
        host.Memberships = async (method, write) =>
        {
            await write();
            if (done || method != nameof(IOrganizationMembershipStore.ReplaceIfUnchangedAsync)) return;
            done = true;
            var row = Copy(await memberships.GetAsync("org-acme", account.Id))!;
            row.Status = MembershipStatus.Suspended;
            await memberships.UpsertAsync(row);
            await DeactivateAsync(host, account.Id);
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(done);
        AssertNotSignedIn(response);
        var after = (await memberships.GetAsync("org-acme", account.Id))!;
        Assert.Equal(MembershipStatus.Suspended, after.Status);
        Assert.Null(after.JoinedAt);
    }

    private static OrganizationMembership? Copy(OrganizationMembership? row) =>
        row is null ? null : JsonSerializer.Deserialize<OrganizationMembership>(JsonSerializer.Serialize(row));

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
            && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(SessionCookie, StringComparison.Ordinal)));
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
            services.AddSingleton(Intercept<IOrganizationMembershipStore>.Around(
                factory.OrganizationMembershipStore, (method, _, call) => method.Name switch
                {
                    nameof(IOrganizationMembershipStore.GetAsync) when host.Memberships is { } hook =>
                        Hooked<OrganizationMembership?>(hook, method.Name, call),
                    nameof(IOrganizationMembershipStore.ReplaceIfUnchangedAsync) when host.Memberships is { } hook =>
                        Hooked<bool>(hook, method.Name, call),
                    _ => call(),
                }));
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

    private static async Task<T> Hooked<T>(Func<string, Func<Task>, Task> hook, string method, Func<object?> call)
    {
        Task<T>? made = null;
        await hook(method, async () => await (made = (Task<T>)call()!));
        return await made!;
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

    // A sign-in stopped by a write to the account goes back to the browser with an error, and no session.
    private static void AssertStopped(
        HttpResponseMessage response, string protocol,
        string description = "This account was changed while signing in. Please sign in again.")
    {
        AssertNotSignedIn(response);
        var location = response.Headers.Location!.ToString();
        var query = HttpUtility.ParseQueryString(location[location.IndexOf('?')..]);
        Assert.Equal($"{protocol}_error", query["error"]);
        Assert.Equal(description, query["error_description"]);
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
            AssertStopped(response, protocol);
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
        AssertStopped(response, protocol);
        var after = (await host.Users.GetAsync(account.Id))!;
        Assert.Equal(account.PasswordHash, after.PasswordHash);
        Assert.True(after.MfaEnabled);
        Assert.Null(await host.Users.FindLoginAsync(host.Provider, host.Subject));
    }

    [Theory]
    [InlineData("oidc", "password")]
    [InlineData("saml", "password")]
    [InlineData("oidc", "factors")]
    [InlineData("saml", "factors")]
    [InlineData("oidc", "record")]
    [InlineData("saml", "record")]
    public async Task AnAccountDeletedAsAnAdoptionWritesIt_IsSentBackWithAnError(string protocol, string write)
    {
        await using var host = await StartAsync(protocol, Subject);
        var account = await SeedPreparedAccountAsync(host);
        var matches = AdoptionWrite(write);
        var deleted = false;
        host.Links.BeforeUpdate = async writing =>
        {
            if (deleted || !matches(writing)) return;
            deleted = true;
            await host.Users.DeleteAsync(writing.Id);
        };

        var response = await host.SignInFromANewBrowserAsync();

        Assert.True(deleted);
        AssertStopped(response, protocol, "This account no longer exists.");
        Assert.Null(await host.Users.GetAsync(account.Id));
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
        AssertStopped(response, protocol);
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

        AssertStopped(response, protocol);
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
