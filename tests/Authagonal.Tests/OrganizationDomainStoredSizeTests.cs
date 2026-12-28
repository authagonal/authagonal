using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider;
using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Authagonal.Tests;

/// <summary>
/// The re-check's fields take no room on a claim that has none of them, so an organization that was as large as
/// its store holds can still be changed. A miss there is no room to record is warned about.
/// </summary>
public sealed class OrganizationDomainStoredShapeTests
{
    private static readonly string[] RecheckFields =
        ["lastConfirmedAt", "firstMissedAt", "lastMissedAt", "missedChecks", "lapsedAt"];

    private static OrganizationDomain Unchecked() => new()
    {
        Domain = "acme.com",
        VerificationToken = "tok",
        CreatedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
        VerifiedAt = new DateTimeOffset(2026, 1, 3, 3, 4, 5, TimeSpan.Zero),
    };

    private static Organization With(OrganizationDomain claim) =>
        new() { Id = "org-a", Slug = "org-a", DisplayName = "Acme", Domains = [claim] };

    public static TheoryData<string> Contexts => new() { "sql", "dynamo", "azure", "events" };

    private static string Write(string context, OrganizationDomain claim) => context switch
    {
        "sql" => JsonSerializer.Serialize(With(claim), SqlJsonContext.Default.Organization),
        "dynamo" => JsonSerializer.Serialize(With(claim), AwsJsonContext.Default.Organization),
        "azure" => JsonSerializer.Serialize([claim], AzureJsonContext.Default.ListOrganizationDomain),
        _ => JsonSerializer.Serialize(claim, OrganizationEventJsonContext.Default.OrganizationDomain),
    };

    private static OrganizationDomain Read(string context, string json) => context switch
    {
        "sql" => JsonSerializer.Deserialize(json, SqlJsonContext.Default.Organization)!.Domains.Single(),
        "dynamo" => JsonSerializer.Deserialize(json, AwsJsonContext.Default.Organization)!.Domains.Single(),
        "azure" => JsonSerializer.Deserialize(json, AzureJsonContext.Default.ListOrganizationDomain)!.Single(),
        _ => JsonSerializer.Deserialize(json, OrganizationEventJsonContext.Default.OrganizationDomain)!,
    };

    [Theory]
    [MemberData(nameof(Contexts))]
    public void AClaimNoCheckHasTouched_IsWrittenWithoutTheReCheckFields(string context)
    {
        var json = Write(context, Unchecked());

        foreach (var field in RecheckFields)
            Assert.DoesNotContain($"\"{field}\"", json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Contexts))]
    public void ARowWrittenWithTheFieldsUnset_ReadsAsOneWithoutThem(string context)
    {
        var json = Write(context, Unchecked());
        var spelled = context == "azure"
            ? "\"LastConfirmedAt\":null,\"FirstMissedAt\":null,\"LastMissedAt\":null,\"MissedChecks\":0,\"LapsedAt\":null,"
            : "\"lastConfirmedAt\":null,\"firstMissedAt\":null,\"lastMissedAt\":null,\"missedChecks\":0,\"lapsedAt\":null,";
        var marker = context == "azure" ? "\"VerificationToken\"" : "\"verificationToken\"";
        var written = json.Replace(marker, spelled + marker, StringComparison.Ordinal);
        Assert.NotEqual(json, written);

        var claim = Read(context, written);

        Assert.Null(claim.LastConfirmedAt);
        Assert.Null(claim.FirstMissedAt);
        Assert.Null(claim.LastMissedAt);
        Assert.Equal(0, claim.MissedChecks);
        Assert.Null(claim.LapsedAt);
        Assert.Equal(json, Write(context, claim));
    }

    [Fact]
    public void AnOrganizationNoRunHasStamped_IsWrittenWithoutTheStamp()
    {
        var organization = With(Unchecked());

        Assert.All(
            new[]
            {
                JsonSerializer.Serialize(organization, SqlJsonContext.Default.Organization),
                JsonSerializer.Serialize(organization, AwsJsonContext.Default.Organization),
                JsonSerializer.Serialize(organization, OrganizationEventJsonContext.Default.Organization),
            },
            json => Assert.DoesNotContain("domainsCheckedAt", json, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [MemberData(nameof(Contexts))]
    public void TheReCheckFields_RoundTripWhenSet(string context)
    {
        var claim = Unchecked();
        claim.LastConfirmedAt = claim.VerifiedAt!.Value.AddDays(1);
        claim.FirstMissedAt = claim.VerifiedAt.Value.AddDays(2);
        claim.LastMissedAt = claim.VerifiedAt.Value.AddDays(3);
        claim.MissedChecks = 4;
        claim.LapsedAt = claim.VerifiedAt.Value.AddDays(9);

        var read = Read(context, Write(context, claim));

        Assert.Equal(claim.LastConfirmedAt, read.LastConfirmedAt);
        Assert.Equal(claim.FirstMissedAt, read.FirstMissedAt);
        Assert.Equal(claim.LastMissedAt, read.LastMissedAt);
        Assert.Equal(4, read.MissedChecks);
        Assert.Equal(claim.LapsedAt, read.LapsedAt);
    }
}

/// <summary>An organization holding as many domains as a store took before the re-check's fields existed.</summary>
internal static class FullOrganization
{
    public const string Id = "org-full";

    private static readonly DateTimeOffset Fraction = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1234567);
    public static readonly DateTimeOffset Now = Fraction;

    private sealed record Claim(string Domain, string VerificationToken, DateTimeOffset CreatedAt, DateTimeOffset? VerifiedAt);

    public static string DomainName(int index) => $"dom{index:D4}.a.test";

    private static string Token(int index) => $"{index:D4}".PadRight(43, 't');

    /// <summary>The domain list as the version before wrote it, the first <paramref name="due"/> due a check.</summary>
    public static string Domains(int count, int due, JsonSerializerOptions? naming = null)
    {
        var claims = Enumerable.Range(0, count).Select(i =>
        {
            var verifiedAt = i < due ? Fraction.AddDays(-400) : Fraction.AddMinutes(-1);
            return new Claim(DomainName(i), Token(i), verifiedAt, verifiedAt);
        }).ToList();
        return JsonSerializer.Serialize(claims, naming);
    }

    public static async Task<FakeTimeProvider> ExerciseAsync(IOrganizationStore store, int count, int due)
    {
        var clock = new FakeTimeProvider(Now);
        var log = new Warnings();
        var dns = new FakeTxtResolver();
        for (var i = 0; i < count; i++)
            dns.Publish(OrganizationDomainRecord.Name(DomainName(i)), OrganizationDomainRecord.Value(Token(i)));
        var operations = new OrganizationOperations(
            store, new WritableOrganizationMembershipStore(), new InMemoryUserStore(), new RecordingAuditLogger(),
            dns, log, timeProvider: clock);

        var renamed = await operations.UpdateAsync(
            Id, "Acne", null, null, null, null, null, null, "admin", default);
        Assert.True(renamed.Succeeded, renamed.Error);

        var removed = await operations.RemoveDomainAsync(Id, DomainName(count - 1), "admin", default);
        Assert.True(removed.Succeeded, removed.Error);

        // A run that finds every record writes no claim, so a full row is refused nothing.
        var healthy = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

        Assert.Equal(0, healthy.Failed);
        Assert.Empty(log.Messages);
        Assert.Equal(clock.GetUtcNow(), (await store.GetAsync(Id))!.DomainsCheckedAt);

        // The records of the due domains go. There is room to record a few of the misses and no more.
        for (var i = 0; i < due; i++) dns.Publish(OrganizationDomainRecord.Name(DomainName(i)));
        for (var run = 0; run < 2; run++)
        {
            clock.Advance(TimeSpan.FromHours(27));
            log.Messages.Clear();
            var result = await operations.RevalidateDomainsAsync(new OrganizationDomainRecheckOptions(), null, default);

            Assert.True(result.Failed > 0);
            var warnings = log.Messages.Where(m => m.Contains("no room")).ToList();
            Assert.NotEmpty(warnings);
            Assert.All(warnings, warning =>
            {
                Assert.Contains(Id, warning);
                Assert.Contains("lapse", warning);
                Assert.Contains("Remove", warning);
            });

            // The domains with no room are not looked up again at every sweep.
            Assert.Equal(0, (await operations.RevalidateDomainsAsync(
                new OrganizationDomainRecheckOptions(), null, default)).Lookups);
        }

        Assert.InRange((await store.GetAsync(Id))!.Domains.Count(d => d.FirstMissedAt is not null), 1, due - 1);
        return clock;
    }

    private sealed class Warnings : ILogger<OrganizationOperations>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Messages.Add(formatter(state, exception));
        }
    }
}

[Collection("Azurite")]
public sealed class AzureFullOrganizationTests(AzuriteFixture azurite)
{
    [Fact]
    public async Task AFullRow_IsStillRenamedAndEdited_AndTheReCheckNamesIt()
    {
        var prefix = $"fo{Guid.NewGuid():N}"[..16];
        var table = AzureStores.Table(azurite.ConnectionString, prefix + "Orgs");
        var store = new TableOrganizationStore(
            table, AzureStores.Table(azurite.ConnectionString, prefix + "Slugs"), EnvPartitioner.Live);
        await store.UpsertAsync(new Organization
        {
            Id = FullOrganization.Id, Slug = "full", DisplayName = "Acme", CreatedAt = FullOrganization.Now, UpdatedAt = FullOrganization.Now,
        });
        var entity = (await table.GetEntityAsync<OrganizationEntity>(
            EnvPartitioner.Live.PK(OrganizationEntity.OrganizationsPartition), FullOrganization.Id)).Value;
        entity.DomainsJson = FullOrganization.Domains(171, due: 171);
        Assert.Equal(32_662, entity.DomainsJson.Length);
        await table.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace);

        await FullOrganization.ExerciseAsync(store, 171, due: 171);
    }
}

[Collection("Dynamo")]
public sealed class DynamoFullOrganizationTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task AFullItem_IsStillRenamedAndEdited_AndTheReCheckNamesIt()
    {
        IAmazonDynamoDB db = dynamo.CreateClient();
        var prefix = $"fo{Guid.NewGuid():N}"[..16];
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        var table = await T("Orgs");
        var store = new DynamoOrganizationStore(table, await T("Slugs"), EnvPartitioner.Live);
        await store.UpsertAsync(new Organization
        {
            Id = FullOrganization.Id, Slug = "full", DisplayName = "Acme", CreatedAt = FullOrganization.Now, UpdatedAt = FullOrganization.Now,
        });
        var item = (await table.GetAsync(EnvPartitioner.Live.PK("org"), FullOrganization.Id))!;
        var claims = FullOrganization.Domains(
            2_142, due: 12, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Contains("\"domains\":[]", item["data"].S);
        item["data"] = new AttributeValue { S = item["data"].S.Replace("\"domains\":[]", "\"domains\":" + claims) };
        await table.PutAsync(item);

        await FullOrganization.ExerciseAsync(store, 2_142, due: 12);
    }
}
