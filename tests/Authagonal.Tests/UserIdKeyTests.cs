using Authagonal.AzureProvider;
using Authagonal.AzureProvider.Entities;
using Authagonal.Core.Models;

namespace Authagonal.Tests;

/// <summary>
/// How a user id becomes a table key: every id a table accepted keys as it always has, one it refuses is
/// encoded with a digest of it, and no two ids share a key.
/// </summary>
public sealed class UserIdKeyTests
{
    private const string E = "␛";

    // Ids a table takes as a key as they stand, so rows may already be stored under them.
    private static readonly string[] StoredIds =
    [
        "", "u1", Guid.Empty.ToString("N"), Guid.Empty.ToString("D"), "248289761001", "auth0|5f7c8ec7",
        "google-oauth2|103547991597142817347", "user@example.test", "a+b=c", "a b", " padded ", "a%2Fb", "a&b",
        "a;b:c", "a'b\"c", "a*b~c", "a.b,c", "a|b", "~x", "CN=Smith,OU=x", "urn:uuid:1234", "a\u00A0b",
        "a\u2028b", "ünï-çødé", "José", "Jose\u0301", "ŁUKASZ", "İlknur", "σοφία", "мария", "محمد", "דוד",
        "प्रिया", "用户", "김민준", "ณัฐ", "Ａｌｉｃｅ", "😀", "a😀b", new('n', 512),
        // Holding the escape character, whether or not they read as an encoded value.
        E, E + E, "a" + E, "a" + E + "b", E + "zzzz", "a" + E + "0041", "a" + E + "002f",
        "a" + E + "002Fb", "a" + E + "005Cb", "a" + E + "241Bb", "a" + E + "241B002Fb",
        "a" + E + "002Fb" + E + "003Fc" + E + "0023d", E + "0009",
        // Ending as an encoded id's key does, but with another digest, or naming an id that keys as it stands.
        "a" + E + "002Fb" + E + "0123456789ABCDEF",
        "a" + E + "241B002Fb" + E + "0123456789ABCDEF",
        "abc" + E + "BA7816BF8F01CFEA",
    ];

    // Ids no table takes as a key.
    private static readonly string[] OtherIds =
    [
        "a/b", "a\\b", "a#b", "a?b", "a/b?c#d", "/", "user\tname", "a\u0000b", "a\u007Fb", "a\u009Fb",
        "a/b" + E, "a" + E + "002F/",
    ];

    [Fact]
    public void AnIdATableAccepted_KeysAsItAlwaysHas()
    {
        var at = DateTimeOffset.UnixEpoch;
        foreach (var id in StoredIds)
        {
            Assert.Equal(id, TableKey.ForUserId(id));
            Assert.Equal(id, TableKey.UserIdOf(id));

            var user = new AuthUser { Id = id, Email = "a@example.test", NormalizedEmail = "A@EXAMPLE.TEST" };
            Assert.Equal(id, UserEntity.FromModel(user).PartitionKey);
            Assert.Equal($"ALICE|{id}", UserFirstNameEntity.MakeRowKey("ALICE", id));
            Assert.Equal($"ALICE|{id}", UserLastNameEntity.MakeRowKey("ALICE", id));
            Assert.Equal(id, UserRoleEntity.Create("admin", id).RowKey);
            Assert.Equal(id, UserOrganizationEntity.Create("org", id).RowKey);
            Assert.Equal(id, UserLoginEntity.FromModelReverse(
                new ExternalLoginInfo { UserId = id, Provider = "p", ProviderKey = "k" }).PartitionKey);
            Assert.Equal(id, MfaCredentialEntity.FromModel(
                new MfaCredential { Id = "c", UserId = id, Type = MfaCredentialType.Totp }).PartitionKey);
            Assert.Equal(id, UserProvisionEntity.FromModel(
                new UserProvision { UserId = id, AppId = "app", ProvisionedAt = at }).PartitionKey);
            Assert.Equal(id, GrantBySubjectEntity.FromModel(
                new PersistedGrant { Key = "k", Type = "t", ClientId = "c", Data = "{}", SubjectId = id }, "h").PartitionKey);
            var membership = new OrganizationMembership { OrganizationId = "org", UserId = id };
            Assert.Equal(id, OrganizationMembershipEntity.FromModelForOrganization(membership).RowKey);
            Assert.Equal($"user|{id}", OrganizationMembershipEntity.FromModelForUser(membership).PartitionKey);
        }
    }

    [Fact]
    public void AnIdATableRefuses_IsKeyedEncoded_WithADigestOfIt()
    {
        // The first 16 hex digits of SHA-256 over "a/b".
        Assert.Equal("a" + E + "002Fb" + E + "C14CDDC033F64B9D", TableKey.ForUserId("a/b"));
    }

    [Fact]
    public void EveryId_HasAKeyOfItsOwn_ThatATableTakes_AndIsReadBackFromIt()
    {
        var ids = StoredIds.Concat(OtherIds).ToList();

        // Every short string over the characters an encoding is spelled with, so look-alikes collide if they can.
        string[] pieces = ["a", "/", E, "0", "2", "F", "4", "1", "B"];
        var random = new Random(1);
        for (var i = 0; i < 20_000; i++)
            ids.Add(string.Concat(Enumerable.Range(0, random.Next(1, 9)).Select(_ => pieces[random.Next(pieces.Length)])));
        // And the keys of those, taken as ids themselves, and the keys of the keys.
        var keysAsIds = ids.Concat(OtherIds).Select(TableKey.ForUserId).ToList();
        ids.AddRange(keysAsIds);
        ids.AddRange(keysAsIds.Select(TableKey.ForUserId).ToList());
        ids = ids.Distinct(StringComparer.Ordinal).ToList();

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var key = TableKey.ForUserId(id);
            Assert.True(TableKey.CanBeKey(key));
            Assert.Equal(id, TableKey.UserIdOf(key));
            Assert.True(keys.Add(key), $"two ids share the key '{key}'");
        }
    }
}
