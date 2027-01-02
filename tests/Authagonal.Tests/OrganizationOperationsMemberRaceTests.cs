using System.Reflection;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Server.Services.OrganizationEvents;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>An administrator's member writes against a directory that writes the same row meanwhile.</summary>
public sealed partial class OrganizationOperationsTests
{
    /// <summary>The membership store, with <see cref="AfterFirstRead"/> run once, after the first read.</summary>
    public class RacingMembershipStore : DispatchProxy
    {
        public IOrganizationMembershipStore Inner { get; set; } = null!;
        public Func<Task>? AfterFirstRead { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(Inner, args);
            if (targetMethod.Name != nameof(IOrganizationMembershipStore.GetAsync) || AfterFirstRead is not { } then)
                return result;
            AfterFirstRead = null;
            var read = (Task<OrganizationMembership?>)result!;
            var row = read.Result;
            then().GetAwaiter().GetResult();
            return Task.FromResult(row);
        }
    }

    private OrganizationOperations Racing(Func<Task> afterFirstRead)
    {
        var store = DispatchProxy.Create<IOrganizationMembershipStore, RacingMembershipStore>();
        var racing = (RacingMembershipStore)(object)store;
        racing.Inner = _members;
        racing.AfterFirstRead = afterFirstRead;
        return new OrganizationOperations(_orgs, store, _users, _audit, _dns, NullLogger<OrganizationOperations>.Instance);
    }

    [Fact]
    public async Task UpdateMember_RolesOnly_LeavesASuspensionMadeMeanwhile()
    {
        var org = await CreateOkAsync("racing");
        var user = await SeedUserAsync();
        _members.With(org.Id, user.Id);
        var ops = Racing(async () =>
        {
            var row = OrganizationEventDiff.Clone(await _members.GetAsync(org.Id, user.Id, Ct))!;
            row.Status = MembershipStatus.Suspended;
            await _members.UpsertAsync(row, Ct);
        });

        var result = await ops.UpdateMemberAsync(org.Id, user.Id, null, ["auditor"], Actor, Ct);

        Assert.True(result.Succeeded, result.Error);
        var stored = (await _members.GetAsync(org.Id, user.Id, Ct))!;
        Assert.Equal(MembershipStatus.Suspended, stored.Status);
        Assert.Equal(["auditor"], stored.Roles);
    }

    [Fact]
    public async Task UpdateMember_WhereTheMembershipIsRemovedMeanwhile_IsNotFound_AndWritesNothing()
    {
        var org = await CreateOkAsync("racing");
        var user = await SeedUserAsync();
        _members.With(org.Id, user.Id);
        var ops = Racing(() => _members.DeleteAsync(org.Id, user.Id, Ct));
        var audited = _audit.Entries.Count;

        var result = await ops.UpdateMemberAsync(org.Id, user.Id, null, ["auditor"], Actor, Ct);

        AssertFailure(result, OperationOutcome.NotFound, "membership_not_found");
        Assert.Null(await _members.GetAsync(org.Id, user.Id, Ct));
        Assert.Equal(audited, _audit.Entries.Count);
    }

    // The deletion takes the row as it is written, which a provider writing the two rows in turn answers false for.
    [Fact]
    public async Task AddMember_WhereTheOrganizationIsDeletedUnderIt_IsNotFound()
    {
        var org = await CreateOkAsync("racing");
        var user = await SeedUserAsync();
        var store = Intercept<IOrganizationMembershipStore>.Around(_members, (method, _, call) =>
        {
            if (method.Name != nameof(IOrganizationMembershipStore.ReplaceIfUnchangedAsync))
                return call();
            return DeletedUnderAsync();

            async Task<bool> DeletedUnderAsync()
            {
                await _orgs.DeleteAsync(org.Id, Ct);
                return false;
            }
        });
        var ops = new OrganizationOperations(_orgs, store, _users, _audit, _dns, NullLogger<OrganizationOperations>.Instance);
        var audited = _audit.Entries.Count;

        var result = await ops.AddMemberAsync(org.Id, user.Id, null, null, null, Actor, Ct);

        AssertFailure(result, OperationOutcome.NotFound, "organization_not_found");
        Assert.Equal(audited, _audit.Entries.Count);
    }

    [Fact]
    public async Task AddMember_WhereOneIsCreatedMeanwhile_IsAConflict_AndLeavesIt()
    {
        var org = await CreateOkAsync("racing");
        var user = await SeedUserAsync();
        var ops = Racing(() => _members.UpsertAsync(new OrganizationMembership
        {
            OrganizationId = org.Id,
            UserId = user.Id,
            Status = MembershipStatus.Suspended,
            Scim = new OrganizationMembershipScim { UserName = "mem@dir.test", ExternalId = "x-1" },
            CreatedAt = DateTimeOffset.UtcNow,
        }, Ct));
        var audited = _audit.Entries.Count;

        var result = await ops.AddMemberAsync(org.Id, user.Id, null, null, ["auditor"], Actor, Ct);

        AssertFailure(result, OperationOutcome.Conflict, "membership_exists");
        var stored = (await _members.GetAsync(org.Id, user.Id, Ct))!;
        Assert.Equal(MembershipStatus.Suspended, stored.Status);
        Assert.Equal("x-1", stored.Scim?.ExternalId);
        Assert.Empty(stored.Roles);
        Assert.Equal(audited, _audit.Entries.Count);
    }
}
