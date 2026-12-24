using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// What a SCIM PATCH value may carry: a pathless value applies every attribute a path can name (RFC 7644
/// §3.5.2.1), and <c>members</c> is a multi-valued attribute, given as an array.
/// </summary>
public sealed class ScimPatchValueTests : IAsyncDisposable
{
    private readonly AuthagonalTestFactory _factory = new();

    [Theory]
    [InlineData("""{"emails":[{"value":"alias@acme.example"},{"value":"real@acme.example","primary":true}]}""")]
    [InlineData("""{"Emails":[{"value":"real@acme.example","primary":"True"}]}""")]
    [InlineData("""{"emails[type eq \"work\"].value":"real@acme.example"}""")]
    public async Task Patch_PathlessEmails_BecomeTheUserName(string value)
    {
        var user = await PatchedUserAsync(value);

        Assert.Equal("real@acme.example", user.GetProperty("userName").GetString());
    }

    [Fact]
    public async Task Patch_PathlessUserName_IsPreferredToEmails()
    {
        var user = await PatchedUserAsync(
            """{"userName":"bob@acme.example","emails":[{"value":"other@acme.example","primary":true}]}""");

        Assert.Equal("bob@acme.example", user.GetProperty("userName").GetString());
    }

    [Theory]
    [InlineData("""{"displayName":"Bob Jones"}""")]
    [InlineData("""{"name.givenName":"Bob","name.familyName":"Jones"}""")]
    [InlineData("""{"urn:ietf:params:scim:schemas:core:2.0:User:Name.GivenName":"Bob","name.familyname":"Jones"}""")]
    [InlineData("""{"name":{"givenName":"Bob","familyName":"Jones"},"displayName":"Jones, Robert"}""")]
    public async Task Patch_PathlessNames_AreApplied(string value)
    {
        var name = (await PatchedUserAsync(value)).GetProperty("name");

        Assert.Equal("Bob", name.GetProperty("givenName").GetString());
        Assert.Equal("Jones", name.GetProperty("familyName").GetString());
    }

    /// <summary>Attributes this provider does not store are left out, and the rest of the value is applied.</summary>
    [Fact]
    public async Task Patch_PathlessAttributesTheServerDoesNotStore_AreIgnored()
    {
        var user = await PatchedUserAsync(
            """{"title":"Engineer","nickName":"Al","phoneNumbers":[{"value":"1"}],"active":false}""");

        Assert.False(user.GetProperty("active").GetBoolean());
    }

    [Theory]
    [InlineData("""{"emails":{"value":"real@acme.example"},"active":false}""")]
    [InlineData("""{"displayName":7,"active":false}""")]
    [InlineData("""{"name.givenName":"Bob","name":{"givenName":"Rob"},"active":false}""")]
    [InlineData("""{"emails":[{"value":"a@acme.example"}],"emails[type eq \"work\"].value":"b@acme.example","active":false}""")]
    public async Task Patch_PathlessValueThatCannotBeApplied_IsRefused(string value)
    {
        var client = await ClientAsync();
        var id = await CreateUserAsync(client);

        var response = await PatchAsync(client, $"/scim/v2/Users/{id}", $$"""{"op":"replace","value":{{value}}}""");

        await AssertInvalidValueAsync(response);
        var user = await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}");
        Assert.True(user.GetProperty("active").GetBoolean());
        Assert.Equal("alice@acme.example", user.GetProperty("userName").GetString());
    }

    public static TheoryData<string> EmailsNamingNoAddress => new()
    {
        "\"\"",
        "[]",
        """[{"type":"home"}]""",
        """[{}]""",
        """[{"value":null,"type":"work","primary":true}]""",
        """[{"value":"","type":"work","primary":true}]""",
        """[{"value":""}]""",
        """[{"value":"","primary":true},{"value":"other@acme.example"}]""",
    };

    [Theory]
    [MemberData(nameof(EmailsNamingNoAddress))]
    public async Task Patch_PathlessEmailsNamingNoAddress_LeaveItAndApplyTheRest(string emails)
    {
        foreach (var op in new[] { "replace", "add" })
        {
            foreach (var attribute in new[] { "emails", """emails[type eq \"work\"].value""" })
            {
                await AssertDeactivatedOnlyAsync(
                    $$$"""{"op":"{{{op}}}","value":{"{{{attribute}}}":{{{emails}}},"active":false}}""");
            }
        }
    }

    [Fact]
    public async Task Patch_PathlessNullEmails_LeaveTheAddressAndApplyTheRest()
    {
        foreach (var op in new[] { "replace", "add" })
        {
            foreach (var attribute in new[] { "emails", """emails[type eq \"work\"].value""" })
            {
                await AssertDeactivatedOnlyAsync(
                    $$$"""{"op":"{{{op}}}","value":{"{{{attribute}}}":null,"active":false}}""");
            }
        }
    }

    [Theory]
    [InlineData("add")]
    [InlineData("replace")]
    public async Task Patch_PathlessEmailsHoldingAnAddress_IsAppliedBesideADeactivation(string op)
    {
        var user = await PatchedUserAsync(
            """{"emails":[{"value":"real@acme.example","type":"work","primary":true}],"active":false}""", op);

        Assert.False(user.GetProperty("active").GetBoolean());
        Assert.Equal("real@acme.example", user.GetProperty("userName").GetString());
    }

    [Theory]
    [MemberData(nameof(EmailsNamingNoAddress))]
    public async Task Patch_PathEmailsNamingNoAddress_LeaveItAndApplyTheRest(string emails)
    {
        foreach (var op in new[] { "replace", "add" })
        {
            foreach (var path in new[] { "emails", """emails[type eq \"work\"].value""" })
            {
                await AssertDeactivatedOnlyAsync(
                    $$"""{"op":"{{op}}","path":"{{path}}","value":{{emails}}},{"op":"replace","path":"active","value":false}""");
            }
        }
    }

    /// <summary>A PATCH takes from an <c>emails</c> array what a PUT of the same array takes.</summary>
    [Theory]
    [InlineData("""[{"value":"","primary":true},{"value":"other@acme.example"}]""", "alice@acme.example")]
    [InlineData("""[{"value":""},{"value":"other@acme.example"}]""", "alice@acme.example")]
    [InlineData("""[{"value":"other@acme.example"},{"value":"","primary":true}]""", "alice@acme.example")]
    [InlineData("""[{"value":"other@acme.example"},{"value":null,"primary":true}]""", "other@acme.example")]
    public async Task Patch_EmailsWithAnEmptyEntry_TakeWhatPutTakes(string emails, string expected)
    {
        var client = await ClientAsync();
        var put = await CreateUserAsync(client);
        var response = await client.PutAsync($"/scim/v2/Users/{put}", Scim($$"""
            {"schemas":["urn:ietf:params:scim:schemas:core:2.0:User"],"emails":{{emails}}}
            """));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userName").GetString());

        var delete = await client.DeleteAsync($"/scim/v2/Users/{put}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        foreach (var operation in new[]
        {
            $$$"""{"op":"replace","value":{"emails":{{{emails}}}}}""",
            $$"""{"op":"replace","path":"emails","value":{{emails}}}""",
        })
        {
            await using var factory = new AuthagonalTestFactory();
            var patching = await ClientAsync(factory);
            var id = await CreateUserAsync(patching);

            var patched = await PatchAsync(patching, $"/scim/v2/Users/{id}", operation);

            Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
            var user = await patching.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}");
            Assert.Equal(expected, user.GetProperty("userName").GetString());
        }
    }

    [Theory]
    [InlineData("7")]
    [InlineData("true")]
    [InlineData("""{"value":"real@acme.example"}""")]
    [InlineData("""["real@acme.example"]""")]
    [InlineData("[null]")]
    [InlineData("""[{"value":7}]""")]
    [InlineData("""[{"value":true}]""")]
    [InlineData("""[{"value":{}}]""")]
    [InlineData("""[{"value":"real@acme.example","primary":true},7]""")]
    [InlineData("""[{"value":"real@acme.example","primary":true},{"value":7,"type":"home"}]""")]
    public async Task Patch_EmailsOfTheWrongType_AreRefused(string emails)
    {
        var client = await ClientAsync();
        var id = await CreateUserAsync(client);
        const string deactivate = """{"op":"replace","path":"active","value":false}""";

        foreach (var operation in new[]
        {
            $$$"""{"op":"replace","value":{"emails":{{{emails}}},"active":false}}""",
            $$$"""{"op":"add","value":{"emails":{{{emails}}},"active":false}}""",
            $$$"""{"op":"replace","value":{"emails[type eq \"work\"].value":{{{emails}}},"active":false}}""",
            $$$"""{"op":"replace","value":{"userName":"bob@acme.example","emails":{{{emails}}},"active":false}}""",
            $$"""{{deactivate}},{"op":"replace","path":"emails","value":{{emails}}}""",
            $$"""{{deactivate}},{"op":"add","path":"emails","value":{{emails}}}""",
            $$"""{{deactivate}},{"op":"replace","path":"emails[type eq \"work\"].value","value":{{emails}}}""",
        })
        {
            var response = await PatchAsync(client, $"/scim/v2/Users/{id}", operation);

            await AssertInvalidValueAsync(response);
            var user = await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}");
            Assert.True(user.GetProperty("active").GetBoolean(), operation);
            Assert.Equal("alice@acme.example", user.GetProperty("userName").GetString());
        }
    }

    [Theory]
    [InlineData("add", """{"value":"$id"}""")]
    [InlineData("add", "\"$id\"")]
    [InlineData("replace", """{"value":"$id"}""")]
    [InlineData("remove", """{"value":"$id"}""")]
    public async Task Patch_MembersThatIsNotAnArray_IsRefused(string op, string value)
    {
        var client = await ClientAsync();
        var userId = await CreateUserAsync(client);
        var created = await client.PostAsync("/scim/v2/Groups", Scim($$"""
            {"schemas":["urn:ietf:params:scim:schemas:core:2.0:Group"],"displayName":"Engineering",
             "members":[{"value":"{{userId}}"}]}
            """));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        var response = await PatchAsync(client, $"/scim/v2/Groups/{id}",
            $$"""{"op":"{{op}}","path":"members","value":{{value.Replace("$id", userId)}}}""");

        await AssertInvalidValueAsync(response);
        var group = await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Groups/{id}");
        Assert.Equal(userId, Assert.Single(group.GetProperty("members").EnumerateArray()).GetProperty("value").GetString());
    }

    [Theory]
    [InlineData("""{"emails":[{"value":"home@acme.example","type":"home"}]}""")]
    [InlineData("""{"emails":[{"value":"other@acme.example","type":"other","primary":false}]}""")]
    [InlineData("""{"Emails":[{"value":"home@acme.example","Type":"Home","primary":"false"},{"value":"other@acme.example","type":"other"}]}""")]
    public async Task Patch_PathlessAdd_OfASecondaryAddress_LeavesTheUserName(string value)
    {
        var user = await PatchedUserAsync(value, "add");

        Assert.Equal("alice@acme.example", user.GetProperty("userName").GetString());
    }

    [Theory]
    [InlineData("""{"emails":[{"value":"real@acme.example","type":"home","primary":true}]}""")]
    [InlineData("""{"emails":[{"value":"real@acme.example","type":"other","primary":"true"}]}""")]
    [InlineData("""{"emails":[{"value":"real@acme.example","type":"Work"}]}""")]
    [InlineData("""{"emails":[{"value":"real@acme.example"}]}""")]
    [InlineData("""{"emails":[{"value":"real@acme.example","type":null}]}""")]
    [InlineData("""{"emails":[{"value":"home@acme.example","type":"home"},{"value":"real@acme.example","type":"work"}]}""")]
    [InlineData("""{"emails":"real@acme.example"}""")]
    [InlineData("""{"emails[type eq \"work\"].value":"real@acme.example"}""")]
    public async Task Patch_PathlessAdd_OfTheAccountsAddress_BecomesTheUserName(string value)
    {
        var user = await PatchedUserAsync(value, "add");

        Assert.Equal("real@acme.example", user.GetProperty("userName").GetString());
    }

    [Theory]
    [InlineData("""{"op":"replace","value":{"emails":[{"value":"home@acme.example","type":"home"}]}}""")]
    [InlineData("""{"op":"add","path":"emails","value":[{"value":"home@acme.example","type":"home"}]}""")]
    public async Task Patch_ReplaceAndThePathForm_TakeAnAddressOfAnyType(string operation)
    {
        var client = await ClientAsync();
        var id = await CreateUserAsync(client);

        var response = await PatchAsync(client, $"/scim/v2/Users/{id}", operation);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}");
        Assert.Equal("home@acme.example", user.GetProperty("userName").GetString());
    }

    [Theory]
    [InlineData("add", """["$id"]""")]
    [InlineData("add", """[{"value":"$id"},7]""")]
    [InlineData("add", "[null]")]
    [InlineData("replace", """["$id"]""")]
    [InlineData("replace", """[[]]""")]
    [InlineData("remove", """["$id"]""")]
    [InlineData("remove", "[true]")]
    public async Task Patch_MembersHoldingSomethingThatIsNotAnObject_IsRefused(string op, string value)
    {
        var client = await ClientAsync();
        var userId = await CreateUserAsync(client);
        var id = await CreateGroupAsync(client, userId);

        var response = await PatchAsync(client, $"/scim/v2/Groups/{id}",
            $$"""{"op":"{{op}}","path":"members","value":{{value.Replace("$id", userId)}}}""");

        await AssertInvalidValueAsync(response);
        await AssertGroupUnchangedAsync(client, id, userId);
    }

    [Theory]
    [InlineData(""" "path":"displayName","value":7 """)]
    [InlineData(""" "path":"displayName","value":{"value":"Platform"} """)]
    [InlineData(""" "path":"externalId","value":7 """)]
    [InlineData(""" "value":{"displayName":7} """)]
    [InlineData(""" "value":{"externalId":true,"displayName":"Platform"} """)]
    public async Task Patch_GroupStringAttributeThatIsNotAString_IsRefused(string body)
    {
        var client = await ClientAsync();
        var userId = await CreateUserAsync(client);
        var id = await CreateGroupAsync(client, userId);

        var response = await PatchAsync(client, $"/scim/v2/Groups/{id}", $$"""{"op":"replace",{{body}}}""");

        await AssertInvalidValueAsync(response);
        await AssertGroupUnchangedAsync(client, id, userId);
    }

    [Fact]
    public async Task Patch_PathlessNullGroupAttributes_LeaveTheGroup()
    {
        var client = await ClientAsync();
        var userId = await CreateUserAsync(client);
        var id = await CreateGroupAsync(client, userId);

        var response = await PatchAsync(client, $"/scim/v2/Groups/{id}",
            """{"op":"replace","value":{"displayName":null,"externalId":null}}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertGroupUnchangedAsync(client, id, userId);
    }

    [Theory]
    [InlineData(""" "path":"externalId","value":7 """)]
    [InlineData(""" "path":"name.givenName","value":7 """)]
    [InlineData(""" "path":"name.familyName","value":true """)]
    [InlineData(""" "path":"userName","value":7 """)]
    [InlineData(""" "path":"userName","value":[{"value":"other@acme.example"}] """)]
    [InlineData(""" "path":"locale","value":7 """)]
    [InlineData(""" "path":"preferredLanguage","value":{} """)]
    [InlineData(""" "path":"displayName","value":7 """)]
    [InlineData(""" "value":{"externalId":7,"active":false} """)]
    [InlineData(""" "value":{"name":{"givenName":7},"active":false} """)]
    [InlineData(""" "value":{"name.familyName":true,"active":false} """)]
    [InlineData(""" "value":{"userName":7,"active":false} """)]
    [InlineData(""" "value":{"userName":["other@acme.example"],"active":false} """)]
    [InlineData(""" "value":{"locale":7,"active":false} """)]
    [InlineData(""" "value":{"preferredLanguage":[],"locale":"fr","active":false} """)]
    public async Task Patch_UserStringAttributeThatIsNotAString_IsRefused(string body)
    {
        var client = await ClientAsync();
        var id = await CreateFullUserAsync(client);
        var before = (await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}")).GetRawText();

        var response = await PatchAsync(client, $"/scim/v2/Users/{id}", $$"""{"op":"replace",{{body}}}""");

        await AssertInvalidValueAsync(response);
        Assert.Equal(before, (await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}")).GetRawText());
    }

    [Fact]
    public async Task Patch_PathlessNullUserAttributes_LeaveThem()
    {
        var client = await ClientAsync();
        var id = await CreateFullUserAsync(client);
        var before = await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}");

        var response = await PatchAsync(client, $"/scim/v2/Users/{id}",
            """{"op":"replace","value":{"userName":null,"externalId":null,"name":{"givenName":null},"name.familyName":null,"displayName":null,"emails":null,"preferredLanguage":null,"locale":null}}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var after = await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}");
        foreach (var attribute in new[] { "userName", "externalId", "name", "preferredLanguage" })
            Assert.Equal(Raw(before, attribute), Raw(after, attribute));

        static string? Raw(JsonElement user, string attribute) =>
            user.TryGetProperty(attribute, out var value) ? value.GetRawText() : null;
    }

    /// <summary>A null value on a path is answered as a missing value.</summary>
    [Theory]
    [InlineData("externalId")]
    [InlineData("name.givenName")]
    [InlineData("userName")]
    [InlineData("name.familyName")]
    [InlineData("displayName")]
    [InlineData("preferredLanguage")]
    [InlineData("locale")]
    [InlineData("emails")]
    [InlineData("""emails[type eq \"work\"].value""")]
    [InlineData("active")]
    public async Task Patch_NullOnAPath_IsAnsweredAsNoValue(string path)
    {
        var client = await ClientAsync();
        var id = await CreateFullUserAsync(client);

        var response = await PatchAsync(client, $"/scim/v2/Users/{id}",
            $$"""{"op":"replace","path":"{{path}}","value":null}""");

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("no value supplied", body);
    }

    [Fact]
    public async Task Patch_PathlessNullActive_IsRefused()
    {
        var client = await ClientAsync();
        var id = await CreateUserAsync(client);

        var response = await PatchAsync(client, $"/scim/v2/Users/{id}",
            """{"op":"replace","value":{"active":null}}""");

        await AssertInvalidValueAsync(response);
        var user = await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}");
        Assert.True(user.GetProperty("active").GetBoolean());
    }

    /// <summary>Runs the operations on an active user of its own: only <c>active</c> may change.</summary>
    private static async Task AssertDeactivatedOnlyAsync(string operations)
    {
        await using var factory = new AuthagonalTestFactory();
        var client = await ClientAsync(factory);
        var id = await CreateUserAsync(client);

        var response = await PatchAsync(client, $"/scim/v2/Users/{id}", operations);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{operations} -> {(int)response.StatusCode} {body}");
        var user = await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}");
        Assert.False(user.GetProperty("active").GetBoolean(), operations);
        Assert.Equal("alice@acme.example", user.GetProperty("userName").GetString());
    }

    private static async Task<string> CreateGroupAsync(HttpClient client, string userId)
    {
        var response = await client.PostAsync("/scim/v2/Groups", Scim($$"""
            {"schemas":["urn:ietf:params:scim:schemas:core:2.0:Group"],"displayName":"Engineering",
             "externalId":"g-1","members":[{"value":"{{userId}}"}]}
            """));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static async Task AssertGroupUnchangedAsync(HttpClient client, string id, string userId)
    {
        var group = await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Groups/{id}");
        Assert.Equal("Engineering", group.GetProperty("displayName").GetString());
        Assert.Equal("g-1", group.GetProperty("externalId").GetString());
        Assert.Equal(userId, Assert.Single(group.GetProperty("members").EnumerateArray()).GetProperty("value").GetString());
    }

    private static async Task<string> CreateFullUserAsync(HttpClient client)
    {
        var response = await client.PostAsync("/scim/v2/Users", Scim("""
            {"schemas":["urn:ietf:params:scim:schemas:core:2.0:User"],"userName":"alice@acme.example","active":true,
             "externalId":"u-1","name":{"givenName":"Alice","familyName":"Smith"},"preferredLanguage":"de"}
            """));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private Task<HttpClient> ClientAsync() => ClientAsync(_factory);

    private static async Task<HttpClient> ClientAsync(AuthagonalTestFactory factory)
    {
        await factory.SeedTestDataAsync();
        var (_, raw) = await factory.SeedScimClientAsync();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", raw);
        return client;
    }

    private static StringContent Scim(string json) => new(json, Encoding.UTF8, "application/scim+json");

    private static async Task<string> CreateUserAsync(HttpClient client)
    {
        var response = await client.PostAsync("/scim/v2/Users", Scim("""
            {"schemas":["urn:ietf:params:scim:schemas:core:2.0:User"],"userName":"alice@acme.example","active":true}
            """));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> PatchedUserAsync(string value, string op = "replace")
    {
        var client = await ClientAsync();
        var id = await CreateUserAsync(client);

        var response = await PatchAsync(client, $"/scim/v2/Users/{id}", $$"""{"op":"{{op}}","value":{{value}}}""");

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {body}");
        return await client.GetFromJsonAsync<JsonElement>($"/scim/v2/Users/{id}");
    }

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, string url, string operation) =>
        client.PatchAsync(url, Scim($$"""
            {"schemas":["urn:ietf:params:scim:api:messages:2.0:PatchOp"],"Operations":[{{operation}}]}
            """));

    private static async Task AssertInvalidValueAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} {body}");
        Assert.Equal("invalidValue", JsonDocument.Parse(body).RootElement.GetProperty("scimType").GetString());
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}
