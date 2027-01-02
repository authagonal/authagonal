using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// A refused company sign-in takes back what it wrote to the membership only where the row read back still says what
/// was written, its times included, so that has to hold on a store that serialises them.
/// </summary>
[Collection("Postgres")]
public sealed class OrganizationBindingTakeBackTests(PostgresFixture postgres, AzuriteFixture azurite)
    : IClassFixture<AzuriteFixture>
{
    private const string Org = "org-acme";

    [Theory]
    [InlineData("table", true)]
    [InlineData("table", false)]
    [InlineData("postgres", true)]
    [InlineData("postgres", false)]
    [InlineData("sqlite", true)]
    [InlineData("sqlite", false)]
    public async Task WhatTheBindingWrote_IsTakenBack(string store, bool invited)
    {
        var prefix = $"tb{Guid.NewGuid():N}"[..16];
        await using var source = store switch
        {
            "postgres" => SqlTestSource.Postgres(postgres.ConnectionString),
            "sqlite" => SqlTestSource.Sqlite(),
            _ => null,
        };
        IOrganizationMembershipStore memberships;
        if (source is null)
        {
            memberships = new TableOrganizationMembershipStore(
                AzureStores.Table(azurite.ConnectionString, prefix + "OrganizationMembers"),
                AzureStores.Table(azurite.ConnectionString, prefix + "UserMemberships"), EnvPartitioner.Live);
        }
        else
        {
            await source.EnsureTableAsync("OrganizationMembers");
            await source.EnsureTableAsync("UserMemberships");
            memberships = new SqlOrganizationMembershipStore(
                new SqlTable(source, "OrganizationMembers"), new SqlTable(source, "UserMemberships"), EnvPartitioner.Live);
        }

        var users = AzureStores.UserStore(azurite.ConnectionString, prefix);
        var account = new AuthUser { Id = Guid.NewGuid().ToString("N"), Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST" };
        await users.CreateAsync(account);
        if (invited)
        {
            var now = DateTimeOffset.UtcNow;
            await memberships.UpsertAsync(new OrganizationMembership
            {
                OrganizationId = Org,
                UserId = account.Id,
                Status = MembershipStatus.Invited,
                InvitedAt = now,
                CreatedAt = now,
            });
        }
        var before = await memberships.GetAsync(Org, account.Id);

        var organizations = new WritableOrganizationStore();
        await organizations.UpsertAsync(new Organization
        {
            Id = Org, Slug = "acme", DisplayName = "Acme", CreatedAt = DateTimeOffset.UtcNow,
        });

        var (_, undo) = await FederatedOrganizationBinding.BindUndoablyAsync(
            organizations, memberships, users, Org, account, "connection", NullLogger.Instance, groupRoles: null);
        var bound = (await memberships.GetAsync(Org, account.Id))!;
        Assert.Equal(MembershipStatus.Active, bound.Status);
        Assert.NotNull(bound.JoinedAt);

        await undo();

        var after = await memberships.GetAsync(Org, account.Id);
        if (before is null)
            Assert.Null(after);
        else
            Assert.True(after!.IsSameRowAs(before), $"{after.Status}, joined {after.JoinedAt:O}");
    }
}
