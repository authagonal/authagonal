using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// Every audit row about one organisation reaches <see cref="IAuditLogger"/> as an <see cref="AuditEntry"/> carrying
/// the organisation's id; a logger that implements only the six-parameter method still gets each row as before.
/// </summary>
public sealed class AuditEntryOrganizationTests
{
    private const string Actor = "admin@example.test";
    private static CancellationToken Ct => CancellationToken.None;

    private sealed class EntryLogger : IAuditLogger
    {
        public List<AuditEntry> Entries { get; } = [];
        public int SixParameterCalls { get; private set; }

        public Task LogAsync(string actor, string action, string entityType, string? entityId = null, string? detail = null, CancellationToken ct = default)
        {
            SixParameterCalls++;
            return Task.CompletedTask;
        }

        public Task LogAsync(AuditEntry entry, CancellationToken ct = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class SixParameterLogger : IAuditLogger
    {
        public List<(string Actor, string Action, string EntityType, string? EntityId, string? Detail)> Rows { get; } = [];

        public Task LogAsync(string actor, string action, string entityType, string? entityId = null, string? detail = null, CancellationToken ct = default)
        {
            Rows.Add((actor, action, entityType, entityId, detail));
            return Task.CompletedTask;
        }
    }

    private static async Task RunScenarioAsync(IAuditLogger audit)
    {
        var orgs = new WritableOrganizationStore();
        var members = new WritableOrganizationMembershipStore();
        var users = new InMemoryUserStore();
        var ops = new OrganizationOperations(orgs, members, users, audit, new FakeTxtResolver(), NullLogger<OrganizationOperations>.Instance);
        var user = new AuthUser
        {
            Id = "user-1",
            Email = "m@example.test",
            NormalizedEmail = "M@EXAMPLE.TEST",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await users.CreateAsync(user);

        var org = (await ops.CreateAsync("acme", "Acme", null, null, null, null, null, Actor, Ct)).Value!;
        await ops.UpdateAsync(org.Id, "Acme 2", null, null, null, null, null, null, Actor, Ct);
        await ops.AddMemberAsync(org.Id, user.Id, null, null, ["billing"], Actor, Ct);
        await ops.UpdateMemberAsync(org.Id, user.Id, null, ["admin"], Actor, Ct);
        await ops.RemoveMemberAsync(org.Id, user.Id, Actor, Ct);
        await ops.DeleteAsync(org.Id, Actor, Ct);
    }

    [Fact]
    public async Task ALoggerOverridingTheEntryMember_GetsTheOrganisationIdOnEveryOrganisationRow()
    {
        var audit = new EntryLogger();
        await RunScenarioAsync(audit);

        Assert.Equal(
            ["organization.created", "organization.updated", "organization.member.added",
             "organization.member.updated", "organization.member.removed", "organization.deleted"],
            audit.Entries.Select(e => e.Action));
        Assert.All(audit.Entries, e =>
        {
            Assert.Equal("organization", e.EntityType);
            Assert.False(string.IsNullOrEmpty(e.OrganizationId));
            Assert.Equal(e.EntityId, e.OrganizationId);
        });
        Assert.Single(audit.Entries.Select(e => e.OrganizationId).Distinct());
        Assert.Equal(0, audit.SixParameterCalls);
    }

    [Fact]
    public async Task ALoggerImplementingOnlyTheSixParameterMethod_GetsTheSameRowsAsBefore()
    {
        var legacy = new SixParameterLogger();
        var entry = new EntryLogger();
        await RunScenarioAsync(legacy);
        await RunScenarioAsync(entry);

        Assert.Equal(6, legacy.Rows.Count);
        // The org id is generated per run; compare the rows with it masked.
        static string Mask(string? s, string id) => (s ?? "").Replace(id, "<org>");
        var legacyOrg = legacy.Rows[0].EntityId!;
        var entryOrg = entry.Entries[0].EntityId!;
        Assert.Equal(
            entry.Entries.Select(e => $"{e.Actor}|{e.Action}|{e.EntityType}|{Mask(e.EntityId, entryOrg)}|{Mask(e.Detail, entryOrg)}"),
            legacy.Rows.Select(r => $"{r.Actor}|{r.Action}|{r.EntityType}|{Mask(r.EntityId, legacyOrg)}|{Mask(r.Detail, legacyOrg)}"));
        Assert.Equal(legacyOrg, legacy.Rows[^1].EntityId);
    }

    [Fact]
    public async Task TheDefaultEntryMember_ForwardsEveryFieldToTheSixParameterMethod()
    {
        var legacy = new SixParameterLogger();
        await ((IAuditLogger)legacy).LogAsync(new AuditEntry("a", "x.y", "organization", "org1", "d", "org1"), Ct);
        Assert.Equal(("a", "x.y", "organization", "org1", "d"), Assert.Single(legacy.Rows));
    }
}
