using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// SCIM attribute names are case insensitive (RFC 7643 §2.1), including sub-attribute names and names
/// qualified with their schema URN (RFC 7644 §3.10), wherever a request carries them.
/// </summary>
public sealed class ScimAttributeNameCaseTests : IAsyncDisposable
{
    private const string UserUrn = "urn:ietf:params:scim:schemas:core:2.0:User";
    private const string GroupUrn = "urn:ietf:params:scim:schemas:core:2.0:Group";

    private readonly AuthagonalTestFactory _factory = new();

    private async Task<HttpClient> ClientAsync()
    {
        await _factory.SeedTestDataAsync();
        var (_, raw) = await _factory.SeedScimClientAsync();
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", raw);
        return client;
    }

    private static StringContent Scim(string json) => new(json, Encoding.UTF8, "application/scim+json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode,
            $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string> CreateUserAsync(HttpClient client, string userName = "alice@acme.example")
    {
        var created = await ReadAsync(await client.PostAsync("/scim/v2/Users", Scim($$"""
            {"schemas":["{{UserUrn}}"],"userName":"{{userName}}","active":true}
            """)));
        return created.GetProperty("id").GetString()!;
    }

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, string url, string operation) =>
        client.PatchAsync(url, Scim($$"""
            {"schemas":["urn:ietf:params:scim:api:messages:2.0:PatchOp"],"Operations":[{{operation}}]}
            """));

    private async Task<JsonElement> PatchUserAsync(string operation)
    {
        var client = await ClientAsync();
        var id = await CreateUserAsync(client);
        await ReadAsync(await PatchAsync(client, $"/scim/v2/Users/{id}", operation));
        return await ReadAsync(await client.GetAsync($"/scim/v2/Users/{id}"));
    }

    /// <summary>
    /// A value object carrying one attribute twice says two things at once, so it is refused and nothing in it
    /// is applied (RFC 7644 §3.12, invalidValue).
    /// </summary>
    [Theory]
    [InlineData("""{"op":"replace","value":{"active":false,"Active":null}}""")]
    [InlineData("""{"op":"replace","value":{"active":true,"Active":false}}""")]
    [InlineData("""{"op":"replace","value":{"active":false,"active":true}}""")]
    [InlineData("""{"op":"replace","value":{"active":false,"urn:ietf:params:scim:schemas:core:2.0:User:active":true}}""")]
    [InlineData("""{"op":"replace","value":{"userName":"bob@acme.example","username":"carol@acme.example"}}""")]
    [InlineData("""{"op":"replace","value":{"name":{"givenName":"Zed","GivenName":"Why"}}}""")]
    [InlineData("""{"op":"replace","value":{"name":{"givenName":"Zed"},"Name":{"familyName":"Why"}}}""")]
    [InlineData("""{"op":"replace","path":"emails","value":[{"value":"bob@acme.example","Value":"carol@acme.example"}]}""")]
    public async Task Patch_UserAttributeGivenTwice_IsRefused(string operation)
    {
        var client = await ClientAsync();
        var id = await CreateUserAsync(client);

        var response = await PatchAsync(client, $"/scim/v2/Users/{id}", operation);

        await AssertInvalidValueAsync(response);
        var user = await ReadAsync(await client.GetAsync($"/scim/v2/Users/{id}"));
        Assert.True(user.GetProperty("active").GetBoolean());
        Assert.Equal("alice@acme.example", user.GetProperty("userName").GetString());
    }

    [Theory]
    [InlineData("""{"op":"replace","value":{"displayName":"Ops","DisplayName":"Sales"}}""")]
    [InlineData("""{"op":"replace","value":{"externalId":"a","externalID":"b"}}""")]
    [InlineData("""{"op":"add","path":"members","value":[{"value":"a","Value":"b"}]}""")]
    public async Task Patch_GroupAttributeGivenTwice_IsRefused(string operation)
    {
        var client = await ClientAsync();
        var created = await ReadAsync(await client.PostAsync("/scim/v2/Groups", Scim($$"""
            {"schemas":["{{GroupUrn}}"],"displayName":"Engineering"}
            """)));
        var id = created.GetProperty("id").GetString()!;

        var response = await PatchAsync(client, $"/scim/v2/Groups/{id}", operation);

        await AssertInvalidValueAsync(response);
        var group = await ReadAsync(await client.GetAsync($"/scim/v2/Groups/{id}"));
        Assert.Equal("Engineering", group.GetProperty("displayName").GetString());
    }

    private static async Task AssertInvalidValueAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} {body}");
        Assert.Equal("invalidValue", JsonDocument.Parse(body).RootElement.GetProperty("scimType").GetString());
    }

    [Theory]
    [InlineData("""{"op":"replace","value":{"active":false}}""")]
    [InlineData("""{"op":"replace","value":{"Active":false}}""")]
    [InlineData("""{"op":"Replace","value":{"ACTIVE":"False"}}""")]
    [InlineData("""{"op":"replace","value":{"urn:ietf:params:scim:schemas:core:2.0:User:active":false}}""")]
    [InlineData("""{"op":"replace","value":{"URN:IETF:PARAMS:SCIM:SCHEMAS:CORE:2.0:USER:Active":false}}""")]
    [InlineData("""{"op":"replace","path":"Active","value":false}""")]
    [InlineData("""{"Op":"replace","Path":"urn:ietf:params:scim:schemas:core:2.0:user:ACTIVE","Value":false}""")]
    public async Task Patch_Active_IsAppliedWhateverItsCasing(string operation)
    {
        var user = await PatchUserAsync(operation);
        Assert.False(user.GetProperty("active").GetBoolean());
    }

    [Theory]
    [InlineData("""{"op":"replace","value":{"userName":"bob@acme.example"}}""")]
    [InlineData("""{"op":"replace","value":{"UserName":"bob@acme.example"}}""")]
    [InlineData("""{"op":"replace","value":{"urn:ietf:params:scim:schemas:core:2.0:User:username":"bob@acme.example"}}""")]
    [InlineData("""{"op":"replace","path":"emails","value":[{"Value":"bob@acme.example","Primary":true}]}""")]
    [InlineData("""{"op":"replace","path":"Emails","value":[{"VALUE":"other@acme.example"},{"Value":"bob@acme.example","PRIMARY":true}]}""")]
    public async Task Patch_UserName_IsAppliedWhateverItsCasing(string operation)
    {
        var user = await PatchUserAsync(operation);
        Assert.Equal("bob@acme.example", user.GetProperty("userName").GetString());
    }

    [Theory]
    [InlineData("""{"op":"add","value":{"name":{"givenName":"Bob","familyName":"Jones"}}}""")]
    [InlineData("""{"op":"add","value":{"Name":{"GivenName":"Bob","FAMILYNAME":"Jones"}}}""")]
    [InlineData("""{"op":"add","value":{"urn:ietf:params:scim:schemas:core:2.0:User:Name":{"givenname":"Bob","familyname":"Jones"}}}""")]
    public async Task Patch_NameSubAttributes_AreAppliedWhateverTheirCasing(string operation)
    {
        var name = (await PatchUserAsync(operation)).GetProperty("name");
        Assert.Equal("Bob", name.GetProperty("givenName").GetString());
        Assert.Equal("Jones", name.GetProperty("familyName").GetString());
    }

    [Theory]
    [InlineData("""{"externalId":"ext-1","preferredLanguage":"fr"}""")]
    [InlineData("""{"ExternalID":"ext-1","PreferredLanguage":"fr"}""")]
    [InlineData("""{"externalid":"ext-1","Locale":"fr"}""")]
    public async Task Patch_ExternalIdAndLanguage_AreAppliedWhateverTheirCasing(string value)
    {
        var user = await PatchUserAsync($$"""{"op":"replace","value":{{value}}}""");
        Assert.Equal("ext-1", user.GetProperty("externalId").GetString());
        Assert.Equal("fr", user.GetProperty("preferredLanguage").GetString());
    }

    private async Task<(HttpClient Client, string UserId, string GroupId)> GroupAsync(bool withMember)
    {
        var client = await ClientAsync();
        var userId = await CreateUserAsync(client);
        var members = withMember ? $$""","members":[{"value":"{{userId}}"}]""" : "";
        var group = await ReadAsync(await client.PostAsync("/scim/v2/Groups", Scim($$"""
            {"schemas":["{{GroupUrn}}"],"displayName":"Engineering"{{members}}}
            """)));
        return (client, userId, group.GetProperty("id").GetString()!);
    }

    private static async Task<List<string>> MembersAsync(HttpClient client, string groupId)
    {
        var group = await ReadAsync(await client.GetAsync($"/scim/v2/Groups/{groupId}"));
        return group.TryGetProperty("members", out var members)
            ? members.EnumerateArray().Select(m => m.GetProperty("value").GetString()!).ToList()
            : [];
    }

    [Theory]
    [InlineData("""{"displayName":"Platform","externalId":"g-1"}""")]
    [InlineData("""{"DisplayName":"Platform","ExternalId":"g-1"}""")]
    [InlineData("""{"urn:ietf:params:scim:schemas:core:2.0:Group:displayname":"Platform","EXTERNALID":"g-1"}""")]
    public async Task Patch_GroupAttributes_AreAppliedWhateverTheirCasing(string value)
    {
        var (client, _, groupId) = await GroupAsync(withMember: false);

        await ReadAsync(await PatchAsync(client, $"/scim/v2/Groups/{groupId}",
            $$"""{"op":"replace","value":{{value}}}"""));

        var group = await ReadAsync(await client.GetAsync($"/scim/v2/Groups/{groupId}"));
        Assert.Equal("Platform", group.GetProperty("displayName").GetString());
        Assert.Equal("g-1", group.GetProperty("externalId").GetString());
    }

    [Theory]
    [InlineData("add", "members", "value")]
    [InlineData("add", "Members", "Value")]
    [InlineData("replace", "MEMBERS", "VALUE")]
    public async Task Patch_AddingMembers_IsAppliedWhateverItsCasing(string op, string path, string key)
    {
        var (client, userId, groupId) = await GroupAsync(withMember: false);

        await ReadAsync(await PatchAsync(client, $"/scim/v2/Groups/{groupId}",
            $$"""{"op":"{{op}}","path":"{{path}}","value":[{"{{key}}":"{{userId}}"}]}"""));

        Assert.Equal([userId], await MembersAsync(client, groupId));
    }

    [Theory]
    [InlineData("members", "value")]
    [InlineData("Members", "Value")]
    public async Task Patch_RemovingMembers_IsAppliedWhateverItsCasing(string path, string key)
    {
        var (client, userId, groupId) = await GroupAsync(withMember: true);

        await ReadAsync(await PatchAsync(client, $"/scim/v2/Groups/{groupId}",
            $$"""{"op":"remove","path":"{{path}}","value":[{"{{key}}":"{{userId}}"}]}"""));

        Assert.Empty(await MembersAsync(client, groupId));
    }

    /// <summary>A pathless operation naming the membership is refused, however it is spelled.</summary>
    [Theory]
    [InlineData("members")]
    [InlineData("Members")]
    [InlineData("urn:ietf:params:scim:schemas:core:2.0:Group:members")]
    public async Task Patch_PathlessMembership_IsRefusedWhateverItsCasing(string key)
    {
        var (client, userId, groupId) = await GroupAsync(withMember: false);

        var response = await PatchAsync(client, $"/scim/v2/Groups/{groupId}",
            $$"""{"op":"add","value":{"{{key}}":[{"value":"{{userId}}"}]} }""");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostAndPut_UserBodies_ReadAttributeNamesWhateverTheirCasing()
    {
        var client = await ClientAsync();

        var created = await ReadAsync(await client.PostAsync("/scim/v2/Users", Scim($$"""
            {"Schemas":["{{UserUrn}}"],"UserName":"carol@acme.example","ExternalID":"ext-c",
             "Name":{"GivenName":"Carol","FamilyName":"King"},"ACTIVE":false}
            """)));
        Assert.Equal("carol@acme.example", created.GetProperty("userName").GetString());
        Assert.Equal("ext-c", created.GetProperty("externalId").GetString());
        Assert.Equal("Carol", created.GetProperty("name").GetProperty("givenName").GetString());
        Assert.False(created.GetProperty("active").GetBoolean());

        var id = created.GetProperty("id").GetString();
        var replaced = await ReadAsync(await client.PutAsync($"/scim/v2/Users/{id}", Scim($$"""
            {"Schemas":["{{UserUrn}}"],"Emails":[{"Value":"carol@acme.example","Primary":true}],
             "Name":{"givenname":"Caz"},"Active":true}
            """)));
        Assert.Equal("Caz", replaced.GetProperty("name").GetProperty("givenName").GetString());
        Assert.True(replaced.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task PostAndPut_GroupBodies_ReadAttributeNamesWhateverTheirCasing()
    {
        var client = await ClientAsync();
        var userId = await CreateUserAsync(client);

        var created = await ReadAsync(await client.PostAsync("/scim/v2/Groups", Scim($$"""
            {"Schemas":["{{GroupUrn}}"],"DisplayName":"Ops","ExternalID":"g-ops","Members":[{"Value":"{{userId}}"}]}
            """)));
        Assert.Equal("Ops", created.GetProperty("displayName").GetString());
        Assert.Equal("g-ops", created.GetProperty("externalId").GetString());
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal([userId], await MembersAsync(client, id));

        await ReadAsync(await client.PutAsync($"/scim/v2/Groups/{id}", Scim($$"""
            {"Schemas":["{{GroupUrn}}"],"DISPLAYNAME":"Ops2","MEMBERS":[{"VALUE":"{{userId}}"}]}
            """)));
        Assert.Equal([userId], await MembersAsync(client, id));
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}
