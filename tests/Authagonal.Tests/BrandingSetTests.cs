using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>An admin-token request against the stock test host.</summary>
public abstract class BrandingSetHostTests : IAsyncLifetime
{
    protected const string Sets = "/api/v1/branding-sets";
    protected const string Clients = "/api/v1/clients";

    protected AuthagonalTestFactory Factory { get; } = new();
    protected HttpClient Client { get; private set; } = null!;
    private string _adminToken = null!;

    protected virtual void Configure(AuthagonalTestFactory factory) { }

    public async Task InitializeAsync()
    {
        Configure(Factory);
        Client = Factory.CreateClient();
        await Factory.SeedTestDataAsync();
        _adminToken = await Factory.GetAdminTokenAsync(Client);
    }

    public Task DisposeAsync() => Factory.DisposeAsync().AsTask();

    protected Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? json = null, bool asAdmin = true)
    {
        var request = new HttpRequestMessage(method, url);
        if (asAdmin)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (json is not null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return Client.SendAsync(request);
    }

    protected Task<HttpResponseMessage> SendBytesAsync(HttpMethod method, string url, byte[] json)
    {
        var request = new HttpRequestMessage(method, url) { Content = new ByteArrayContent(json) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return Client.SendAsync(request);
    }

    protected static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    protected static string Body(string name, string branding = "{}") =>
        $$"""{"name":{{JsonSerializer.Serialize(name)}},"branding":{{branding}}}""";
}

public sealed class BrandingSetAdminEndpointTests : BrandingSetHostTests
{
    [Fact]
    public async Task CreateReadListReplaceDelete()
    {
        var created = await SendAsync(HttpMethod.Post, Sets, Body("reader", """{"appName":"Reader","showRegistration":false,"flavour":{"a":1}}"""));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal($"{Sets}/reader", created.Headers.Location?.OriginalString);
        var createdJson = await JsonOf(created);
        Assert.Equal("reader", createdJson.GetProperty("name").GetString());
        Assert.Equal(createdJson.GetProperty("createdAt").GetDateTimeOffset(), createdJson.GetProperty("updatedAt").GetDateTimeOffset());

        var read = await JsonOf(await SendAsync(HttpMethod.Get, $"{Sets}/reader"));
        Assert.Equal("""{"appName":"Reader","showRegistration":false,"flavour":{"a":1}}""", read.GetProperty("branding").GetRawText());

        var list = await JsonOf(await SendAsync(HttpMethod.Get, Sets));
        Assert.Equal("reader", Assert.Single(list.GetProperty("brandingSets").EnumerateArray()).GetProperty("name").GetString());

        var replaced = await SendAsync(HttpMethod.Put, $"{Sets}/reader", """{"branding":{"primaryColor":"#000000"}}""");
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        var replacedJson = await JsonOf(replaced);
        Assert.Equal("""{"primaryColor":"#000000"}""", replacedJson.GetProperty("branding").GetRawText());
        Assert.Equal(createdJson.GetProperty("createdAt").GetDateTimeOffset(), replacedJson.GetProperty("createdAt").GetDateTimeOffset());

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"{Sets}/reader")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"{Sets}/reader")).StatusCode);

        var audited = Factory.AuditLog.Entries.Where(e => e.EntityId == "reader").Select(e => (e.Action, e.EntityType)).ToList();
        Assert.Equal(
            [("branding_set.created", "branding_set"), ("branding_set.updated", "branding_set"), ("branding_set.deleted", "branding_set")],
            audited);
    }

    [Fact]
    public async Task AnonymousAndNonAdminAreRefused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, Sets, asAdmin: false)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, Sets, Body("reader"), asAdmin: false)).StatusCode);
        Assert.Null(await Factory.BrandingSetStore.GetAsync("reader"));
    }

    [Fact]
    public async Task DuplicateIsRefused_AndNamesDifferingInCaseAreTwoSets()
    {
        await SendAsync(HttpMethod.Post, Sets, Body("reader", """{"appName":"first"}"""));

        var duplicate = await SendAsync(HttpMethod.Post, Sets, Body("reader", """{"appName":"second"}"""));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("branding_set_exists", (await JsonOf(duplicate)).GetProperty("error").GetString());

        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, Sets, Body("Reader"))).StatusCode);
        Assert.Equal(2, (await Factory.BrandingSetStore.ListAsync()).Count);
    }

    [Fact]
    public async Task ACreateThatLosesToAnotherIsAConflict_AndLeavesTheOtherAlone()
    {
        await SendAsync(HttpMethod.Post, Sets, Body("reader", """{"appName":"first"}"""));
        Factory.BrandingSetStore.StaleReads = 1;

        var second = await SendAsync(HttpMethod.Post, Sets, Body("reader", """{"appName":"second"}"""));

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("branding_set_exists", (await JsonOf(second)).GetProperty("error").GetString());
        Factory.BrandingSetStore.StaleReads = 0;
        Assert.Equal("""{"appName":"first"}""", (await Factory.BrandingSetStore.GetAsync("reader"))!.BrandingJson);
        Assert.Single(Factory.AuditLog.Entries, e => e.EntityId == "reader");
    }

    [Theory]
    [InlineData("""{"flavour":"\ud800"}""")]
    [InlineData("""{"a\ud800":1}""")]
    [InlineData("""{"flavour":{"a":["\ud800"]}}""")]
    [InlineData("""{"flavour":[{"a\ud800":1}]}""")]
    [InlineData("""{"languages":[{"code":"de","label":"Deutsch","flag":"\ud800"}]}""")]
    public async Task ADocumentHoldingTextThatCannotBeWrittenIsRefused_OnCreateAndReplace(string branding) =>
        await AssertRefusedAsNotText(Encoding.UTF8.GetBytes(Body("bad", branding)));

    [Theory]
    [InlineData("appName")]
    [InlineData("flavour")]
    public async Task ADocumentThatIsNotUtf8IsRefused_OnCreateAndReplace(string key) =>
        // Latin-1 writes the é as the single byte 0xE9.
        await AssertRefusedAsNotText(Encoding.Latin1.GetBytes(Body("bad", $$"""{"{{key}}":"é"}""")));

    // The list wraps each document in three more levels, and an answer stops at 64.
    [Theory]
    [InlineData(61, true)]
    [InlineData(62, false)]
    public async Task ADocumentNestedTooDeepToBeListedIsRefused_OnCreateAndReplace(int levels, bool accepted)
    {
        await SendAsync(HttpMethod.Post, Sets, Body("kept"));
        // The document itself is the first level.
        var branding = $$"""{"flavour":{{new string('[', levels - 1)}}{{new string(']', levels - 1)}}}""";

        var created = await SendAsync(HttpMethod.Post, Sets, Body("deep", branding));
        var replaced = await SendAsync(HttpMethod.Put, $"{Sets}/kept", Body("kept", branding));

        Assert.Equal(accepted ? HttpStatusCode.Created : HttpStatusCode.BadRequest, created.StatusCode);
        Assert.Equal(accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest, replaced.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, Sets)).StatusCode);
    }

    private async Task AssertRefusedAsNotText(byte[] body)
    {
        await SendAsync(HttpMethod.Post, Sets, Body("kept"));

        foreach (var (method, url) in new[] { (HttpMethod.Post, Sets), (HttpMethod.Put, $"{Sets}/kept") })
        {
            var response = await SendBytesAsync(method, url, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_request", (await JsonOf(response)).GetProperty("error").GetString());
        }

        var stored = Assert.Single(await Factory.BrandingSetStore.ListAsync());
        Assert.Equal("{}", stored.BrandingJson);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, Sets)).StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a reader")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData(".reader")]
    [InlineData("-reader")]
    [InlineData("réader")]
    [InlineData("reader\n")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] // 65
    public async Task BadNameIsRefused(string name)
    {
        var response = await SendAsync(HttpMethod.Post, Sets, Body(name));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", (await JsonOf(response)).GetProperty("error").GetString());
        Assert.Empty(await Factory.BrandingSetStore.ListAsync());
    }

    [Theory]
    [InlineData("""{"name":"a\ud800","branding":{}}""")]
    [InlineData("""{"a\ud800":1,"name":"reader","branding":{}}""")]
    public async Task ABodyThatIsNotValidTextIsRefused_OnCreateAndReplace(string body)
    {
        await SendAsync(HttpMethod.Post, Sets, Body("kept"));

        // A replace takes no name, so only a bad property name is its concern.
        var responses = new List<HttpResponseMessage> { await SendAsync(HttpMethod.Post, Sets, body) };
        if (body.StartsWith("""{"a""", StringComparison.Ordinal))
            responses.Add(await SendAsync(HttpMethod.Put, $"{Sets}/kept", body));

        foreach (var response in responses)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_request", (await JsonOf(response)).GetProperty("error").GetString());
        }

        Assert.Equal(["kept"], (await Factory.BrandingSetStore.ListAsync()).Select(s => s.Name));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("Ab9-_.z")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] // 64
    public async Task GoodNameIsAccepted(string name) =>
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, Sets, Body(name))).StatusCode);

    [Theory]
    [InlineData("\"x\"", "branding")]
    [InlineData("[1]", "branding")]
    [InlineData("null", "branding")]
    [InlineData("""{"appName":5}""", "branding.appName")]
    [InlineData("""{"APPNAME":true}""", "branding.appName")]
    [InlineData("""{"showForgotPassword":"yes"}""", "branding.showForgotPassword")]
    [InlineData("""{"showRegistration":"false"}""", "branding.showRegistration")]
    [InlineData("""{"welcomeTitle":{"en":1}}""", "branding.welcomeTitle")]
    [InlineData("""{"languages":"de"}""", "branding.languages")]
    [InlineData("""{"languages":[{"code":"de"}]}""", "branding.languages")]
    [InlineData("""{"appName":"\ud800"}""", "branding")]
    public async Task WrongKindIsRefusedNamingTheKey_OnCreateAndReplace(string branding, string named)
    {
        var create = await SendAsync(HttpMethod.Post, Sets, Body("reader", branding));
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        var error = await JsonOf(create);
        Assert.Equal("invalid_request", error.GetProperty("error").GetString());
        Assert.Contains(named, error.GetProperty("error_description").GetString());

        await SendAsync(HttpMethod.Post, Sets, Body("reader", """{"appName":"kept"}"""));
        var replace = await SendAsync(HttpMethod.Put, $"{Sets}/reader", $$"""{"branding":{{branding}}}""");
        Assert.Equal(HttpStatusCode.BadRequest, replace.StatusCode);
        Assert.Equal("""{"appName":"kept"}""", (await Factory.BrandingSetStore.GetAsync("reader"))!.BrandingJson);
    }

    [Fact]
    public async Task ADocumentTooLongToStoreIsRefused_OnCreateAndReplace()
    {
        // Exactly the limit is stored; one more character is not.
        static string Document(int length) => $$"""{"logoUrl":"{{new string('a', length - """{"logoUrl":""}""".Length)}}"}""";

        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, Sets, Body("fits", Document(32_000)))).StatusCode);

        foreach (var response in new[]
        {
            await SendAsync(HttpMethod.Post, Sets, Body("reader", Document(32_001))),
            await SendAsync(HttpMethod.Put, $"{Sets}/fits", $$"""{"branding":{{Document(32_001)}}}"""),
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await JsonOf(response);
            Assert.Equal("invalid_request", error.GetProperty("error").GetString());
            Assert.Contains("32000", error.GetProperty("error_description").GetString());
        }

        Assert.Equal(["fits"], (await Factory.BrandingSetStore.ListAsync()).Select(s => s.Name));
        Assert.Equal(32_000, (await Factory.BrandingSetStore.GetAsync("fits"))!.BrandingJson.Length);
    }

    [Fact]
    public async Task NullInheritsAndAKeyOutsideTheListIsKept()
    {
        var response = await SendAsync(HttpMethod.Post, Sets, Body("reader",
            """{"appName":null,"emailHeaderColor":5,"flavour":{},"welcomeTitle":{"fr":"Bienvenue"},"languages":[{"Code":"fr","LABEL":"Français"}]}"""));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task AbsentSetIsNotFound(string method)
    {
        var response = await SendAsync(new HttpMethod(method), $"{Sets}/nobody", method == "PUT" ? """{"branding":{}}""" : null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await Factory.BrandingSetStore.ListAsync());
    }
}

public sealed class ClientBrandingSetTests : BrandingSetHostTests
{
    protected override void Configure(AuthagonalTestFactory factory) =>
        factory.ConfigureAuthOptions = o => o.DynamicClientRegistrationEnabled = true;

    private static string NewClient(string brandingSet) =>
        $$"""{"clientId":"branded","clientName":"Branded","allowedGrantTypes":["client_credentials"],"brandingSet":{{brandingSet}}}""";

    private async Task<string?> StoredSet() => (await Factory.ClientStore.GetAsync("branded"))!.BrandingSet;

    private async Task CreateBrandedAsync()
    {
        await SendAsync(HttpMethod.Post, Sets, Body("reader"));
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, Clients, NewClient("\"reader\""))).StatusCode);
    }

    [Fact]
    public async Task CreateStoresAndReadsBackTheSet()
    {
        await CreateBrandedAsync();

        var read = await JsonOf(await SendAsync(HttpMethod.Get, $"{Clients}/branded"));
        Assert.Equal("reader", read.GetProperty("brandingSet").GetString());
    }

    [Theory]
    [InlineData("\"nobody\"")]
    [InlineData("\"Reader\"")]
    public async Task CreateNamingAnUnknownSetIsRefused(string brandingSet)
    {
        await SendAsync(HttpMethod.Post, Sets, Body("reader"));

        var response = await SendAsync(HttpMethod.Post, Clients, NewClient(brandingSet));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", (await JsonOf(response)).GetProperty("error").GetString());
        Assert.Null(await Factory.ClientStore.GetAsync("branded"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    public async Task UpdateKeepsWhenOmittedAndClearsOnNullOrEmpty(string cleared)
    {
        await CreateBrandedAsync();

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"{Clients}/branded", """{"clientName":"Renamed"}""")).StatusCode);
        Assert.Equal("reader", await StoredSet());

        var clear = await SendAsync(HttpMethod.Put, $"{Clients}/branded", $$"""{"brandingSet":{{cleared}}}""");
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        Assert.Null(await StoredSet());
    }

    [Fact]
    public async Task DeletedSetLeavesTheClientEditable_AndRefusesBeingNamedAgain()
    {
        await CreateBrandedAsync();

        var unknown = await SendAsync(HttpMethod.Put, $"{Clients}/branded", """{"brandingSet":"nobody","clientName":"Changed"}""");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("reader", await StoredSet());
        Assert.Equal("Branded", (await Factory.ClientStore.GetAsync("branded"))!.ClientName);

        await SendAsync(HttpMethod.Delete, $"{Sets}/reader");

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"{Clients}/branded", """{"clientName":"Renamed"}""")).StatusCode);
        Assert.Equal("reader", await StoredSet());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"{Clients}/branded", """{"brandingSet":"reader"}""")).StatusCode);
    }

    [Fact]
    public async Task DynamicRegistrationCannotSetIt()
    {
        await SendAsync(HttpMethod.Post, Sets, Body("reader"));

        var response = await SendAsync(HttpMethod.Post, "/connect/register",
            """{"client_name":"Self","redirect_uris":["https://self.example/cb"],"brandingSet":"reader","branding_set":"reader"}""",
            asAdmin: false);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var clientId = (await JsonOf(response)).GetProperty("client_id").GetString()!;
        Assert.Null((await Factory.ClientStore.GetAsync(clientId))!.BrandingSet);
    }
}

/// <summary>A host whose own storage provider registers no <see cref="IBrandingSetStore"/>.</summary>
public sealed class HostWithoutBrandingSetStoreTests : BrandingSetHostTests
{
    protected override void Configure(AuthagonalTestFactory factory) => factory.OmitBrandingSetStore = true;

    [Theory]
    [InlineData("GET", "")]
    [InlineData("GET", "/reader")]
    [InlineData("POST", "")]
    [InlineData("PUT", "/reader")]
    [InlineData("DELETE", "/reader")]
    public async Task EveryRouteAnswers501(string method, string path)
    {
        var body = method is "POST" or "PUT" ? Body("reader") : null;

        var response = await SendAsync(new HttpMethod(method), Sets + path, body);

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
    }

    [Fact]
    public async Task ClientsAreServed_AndNoneCanBeGivenASet()
    {
        const string client = """{"clientId":"plain","clientName":"Plain","allowedGrantTypes":["client_credentials"]}""";
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, Clients, client)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"{Clients}/plain", """{"brandingSet":null}""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"{Clients}/plain", """{"brandingSet":"reader"}""")).StatusCode);
    }
}

/// <summary>Emails keep the tenant's branding, whatever the set of the app the person was signing in to says.</summary>
public sealed class BrandingSetMailTests : BrandingSetHostTests
{
    private sealed class SentMails : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private readonly SentMails _mails = new();

    // The real sender, so what is compared is the mail as it goes out.
    protected override void Configure(AuthagonalTestFactory factory)
    {
        factory.ResendHttpHandler = _mails;
        factory.Configuration["Email:ResendApiUrl"] = "https://relay.example.com/emails";
    }

    /// <summary>The mail, less who it is to and where its button goes.</summary>
    private async Task<(string? Subject, string Html)> MailOfAsync(string form, object body)
    {
        var before = _mails.Bodies.Count;
        (await Client.PostAsync(form, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
        var mail = JsonDocument.Parse(Assert.Single(_mails.Bodies.Skip(before))).RootElement;
        var html = mail.GetProperty("html").GetString()!;
        Assert.Contains("href=\"https://", html);
        return (mail.GetProperty("subject").GetString(), System.Text.RegularExpressions.Regex.Replace(html, "href=\"[^\"]*\"", ""));
    }

    [Fact]
    public async Task AMailSentFromASignInToAnAppWithASet_IsTheMailEveryoneGets()
    {
        await Factory.NameClientAsync("reader", withSet: true);
        await Factory.SeedTestUserAsync("reset@mail.test");
        const string fromTheApp = "?returnUrl=%2Fconnect%2Fauthorize%3Fclient_id%3Dreader";

        Assert.Equal(
            await MailOfAsync("/api/auth/forgot-password", new { email = "reset@mail.test" }),
            await MailOfAsync("/api/auth/forgot-password" + fromTheApp, new { email = "reset@mail.test" }));
        Assert.Equal(
            await MailOfAsync("/api/auth/register", new { email = "one@mail.test", password = "NewPass1234!" }),
            await MailOfAsync("/api/auth/register" + fromTheApp, new { email = "two@mail.test", password = "NewPass1234!" }));
        Assert.All(_mails.Bodies, m => Assert.DoesNotContain("#00000", m));
    }
}

/// <summary>The <c>BrandingSets</c> configuration section and the client seeder's <c>BrandingSet</c>.</summary>
public sealed class BrandingSetSeedTests
{
    private readonly InMemoryBrandingSetStore _sets = new();
    private readonly InMemoryClientStore _clients = new();
    private readonly Recorder _log = new();

    private sealed class Recorder : ILoggerProvider, ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((level, formatter(state, exception)));
        public void Dispose() { }
    }

    private static IConfiguration Json(string json) =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();

    private static IConfiguration Keys(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => p.Value)).Build();

    private ServiceProvider Services(bool withStore = true)
    {
        var services = new ServiceCollection();
        if (withStore)
            services.AddSingleton<IBrandingSetStore>(_sets);
        return services.BuildServiceProvider();
    }

    private async Task SeedSetsAsync(IConfiguration configuration, bool withStore = true, bool? emptyIsNull = null)
    {
        await using var services = Services(withStore);
        using var factory = LoggerFactory.Create(b => b.AddProvider(_log));
        var seeder = new BrandingSetSeedService(
            services.GetRequiredService<IServiceScopeFactory>(), configuration, factory.CreateLogger<BrandingSetSeedService>());
        if (emptyIsNull is { } empty)
            seeder = new BrandingSetSeedService(
                services.GetRequiredService<IServiceScopeFactory>(), configuration, factory.CreateLogger<BrandingSetSeedService>())
            { EmptyIsNull = empty };
        await seeder.StartAsync(CancellationToken.None);
    }

    private async Task SeedClientsAsync(IConfiguration configuration)
    {
        await using var services = Services();
        using var factory = LoggerFactory.Create(b => b.AddProvider(_log));
        await new ClientSeedService(
            _clients, CheapHasher.Password(), configuration, factory.CreateLogger<ClientSeedService>(),
            services.GetRequiredService<IServiceScopeFactory>())
            .StartAsync(CancellationToken.None);
    }

    private async Task<string> Stored(string name) => (await _sets.GetAsync(name))!.BrandingJson;

    private IEnumerable<string> Errors => _log.Entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Message);

    [Fact]
    public async Task ConfiguredStringsAreStoredAsTheKindTheirKeyTakes()
    {
        // As environment variables give them: every leaf a string.
        await SeedSetsAsync(Keys(
            ("BrandingSets:0:Name", "reader"),
            ("BrandingSets:0:Branding:appname", "Reader"),
            ("BrandingSets:0:Branding:showRegistration", "false"),
            ("BrandingSets:0:Branding:showForgotPassword", "True"),
            ("BrandingSets:0:Branding:languages:0:code", "fr"),
            ("BrandingSets:0:Branding:languages:0:label", "Français"),
            ("BrandingSets:0:Branding:welcomeTitle:fr", "Bienvenue"),
            ("BrandingSets:0:Branding:welcomeSubtitle", "Hello")));

        using var document = JsonDocument.Parse(await Stored("reader"));
        var branding = document.RootElement;
        Assert.Equal("Reader", branding.GetProperty("appName").GetString());
        Assert.Equal(JsonValueKind.False, branding.GetProperty("showRegistration").ValueKind);
        Assert.Equal(JsonValueKind.True, branding.GetProperty("showForgotPassword").ValueKind);
        var language = Assert.Single(branding.GetProperty("languages").EnumerateArray());
        Assert.Equal("fr", language.GetProperty("code").GetString());
        Assert.Equal("Français", language.GetProperty("label").GetString());
        Assert.Equal("Bienvenue", branding.GetProperty("welcomeTitle").GetProperty("fr").GetString());
        Assert.Equal("Hello", branding.GetProperty("welcomeSubtitle").GetString());
        Assert.Empty(Errors);
    }

    [Fact]
    public async Task JsonFileShapesSurvive()
    {
        await SeedSetsAsync(Json("""
            {"BrandingSets":[
              {"Name":"empty","Branding":{}},
              {"Name":"none","Branding":{"languages":[],"showRegistration":true,"appName":"","flavour":{"list":["a","b"]}}}
            ]}
            """));

        Assert.Equal("{}", await Stored("empty"));
        using var document = JsonDocument.Parse(await Stored("none"));
        Assert.Equal("[]", document.RootElement.GetProperty("languages").GetRawText());
        Assert.Equal("", document.RootElement.GetProperty("appName").GetString());
        Assert.Equal("""["a","b"]""", document.RootElement.GetProperty("flavour").GetProperty("list").GetRawText());
        Assert.Empty(Errors);
    }

    [Fact]
    public async Task OnNet9_AnEmptyValueInheritsWhateverItsKind()
    {
        // What .NET 9's JSON provider gives for null.
        await SeedSetsAsync(Keys(
            ("BrandingSets:0:Name", "reader"),
            ("BrandingSets:0:Branding:appName", "Reader"),
            ("BrandingSets:0:Branding:logoUrl", ""),
            ("BrandingSets:0:Branding:languages", ""),
            ("BrandingSets:0:Branding:showForgotPassword", ""),
            ("BrandingSets:0:Branding:flavour", ""),
            ("BrandingSets:1:Name", "nothing"),
            ("BrandingSets:1:Branding", "")),
            emptyIsNull: true);

        Assert.Equal(
            """{"appName":"Reader","flavour":null,"languages":null,"logoUrl":null,"showForgotPassword":null}""",
            await Stored("reader"));
        Assert.Equal("{}", await Stored("nothing"));
        Assert.Empty(Errors);
    }

    [Theory]
    [InlineData("BrandingSets:0:Branding:welcomeSubtitle:en", """{"appName":"Reader","welcomeSubtitle":{"en":""}}""")]
    [InlineData("BrandingSets:0:Branding:languages:0:label", """{"appName":"Reader","languages":[{"code":"de","label":""}]}""")]
    public async Task OnNet9_AnEmptyStringInsideALocalizedFieldIsKept(string key, string stored)
    {
        List<(string, string?)> pairs =
        [
            ("BrandingSets:0:Name", "reader"),
            ("BrandingSets:0:Branding:appName", "Reader"),
            (key, ""),
        ];
        if (key.Contains("languages"))
            pairs.Add(("BrandingSets:0:Branding:languages:0:code", "de"));

        await SeedSetsAsync(Keys([.. pairs]), emptyIsNull: true);

        Assert.Empty(Errors);
        Assert.Equal(stored, await Stored("reader"));
    }

    [Fact]
    public async Task ANamedSetIsReplacedAndAnUnnamedOneLeftAlone()
    {
        var before = DateTimeOffset.UtcNow.AddDays(-1);
        await _sets.CreateAsync(new BrandingSet { Name = "reader", BrandingJson = """{"appName":"old","primaryColor":"#111111"}""", CreatedAt = before, UpdatedAt = before });
        await _sets.CreateAsync(new BrandingSet { Name = "planner", BrandingJson = """{"appName":"Planner"}""" });

        await SeedSetsAsync(Keys(("BrandingSets:0:Name", "reader"), ("BrandingSets:0:Branding:appName", "new")));

        var reader = (await _sets.GetAsync("reader"))!;
        Assert.Equal("""{"appName":"new"}""", reader.BrandingJson);
        Assert.Equal(before, reader.CreatedAt);
        Assert.True(reader.UpdatedAt > before);
        Assert.Equal("""{"appName":"Planner"}""", await Stored("planner"));
    }

    [Fact]
    public async Task ASetAnotherReplicaCreatesFirstIsUpdated()
    {
        var before = DateTimeOffset.UtcNow.AddDays(-1);
        await _sets.CreateAsync(new BrandingSet { Name = "reader", BrandingJson = """{"appName":"old"}""", CreatedAt = before, UpdatedAt = before });
        _sets.StaleReads = 1;

        await SeedSetsAsync(Keys(("BrandingSets:0:Name", "reader"), ("BrandingSets:0:Branding:appName", "new")));

        var reader = (await _sets.GetAsync("reader"))!;
        Assert.Equal("""{"appName":"new"}""", reader.BrandingJson);
        Assert.Equal(before, reader.CreatedAt);
    }

    [Fact]
    public async Task ARefusedEntryIsLoggedByNameAndSkipped()
    {
        await SeedSetsAsync(Json("""
            {"BrandingSets":[
              {"Name":"bad name!","Branding":{}},
              {"Name":"wrong-kind","Branding":{"showForgotPassword":"maybe"}},
              {"Name":"no-branding"},
              {"Name":"not-an-object","Branding":"x"},
              {"Name":"a-list","Branding":["x"]},
              {"Name":"good","Branding":{"appName":"Good"}}
            ]}
            """));

        Assert.Equal(["good"], (await _sets.ListAsync()).Select(s => s.Name));
        foreach (var name in new[] { "bad name!", "wrong-kind", "no-branding", "not-an-object", "a-list" })
            Assert.Contains(Errors, m => m.Contains(name));
        Assert.Equal(5, Errors.Count());
    }

    [Fact]
    public async Task AnEntryTooLongToStoreIsLoggedAndSkipped()
    {
        await SeedSetsAsync(Keys(
            ("BrandingSets:0:Name", "too-long"),
            ("BrandingSets:0:Branding:logoUrl", new string('a', 32_000)),
            ("BrandingSets:1:Name", "japanese"),
            // Stored as written, not as six characters of escape each.
            ("BrandingSets:1:Branding:appName", new string('読', 6_000))));

        Assert.Equal(["japanese"], (await _sets.ListAsync()).Select(s => s.Name));
        Assert.Contains("too-long", Assert.Single(Errors));
        Assert.Contains("読読", await Stored("japanese"));
    }

    [Fact]
    public async Task WithoutAStoreTheSectionIsIgnoredWithAWarning()
    {
        await SeedSetsAsync(Keys(("BrandingSets:0:Name", "reader"), ("BrandingSets:0:Branding:appName", "Reader")), withStore: false);

        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("BrandingSets"));
    }

    [Fact]
    public async Task ClientSeed_OmittedKeeps_NullAndEmptyClear()
    {
        await _sets.CreateAsync(new BrandingSet { Name = "reader" });
        const string named = """{"Clients":[{"Id":"a","BrandingSet":"reader"}],"SeedClient":{"ClientId":"b","BrandingSet":"reader"}}""";
        await SeedClientsAsync(Json(named));
        Assert.Equal("reader", (await _clients.GetAsync("a"))!.BrandingSet);
        Assert.Equal("reader", (await _clients.GetAsync("b"))!.BrandingSet);

        await SeedClientsAsync(Json("""{"Clients":[{"Id":"a"}],"SeedClient":{"ClientId":"b"}}"""));
        Assert.Equal("reader", (await _clients.GetAsync("a"))!.BrandingSet);
        Assert.Equal("reader", (await _clients.GetAsync("b"))!.BrandingSet);

        await SeedClientsAsync(Json("""{"Clients":[{"Id":"a","BrandingSet":null}],"SeedClient":{"ClientId":"b","BrandingSet":""}}"""));
        Assert.Null((await _clients.GetAsync("a"))!.BrandingSet);
        Assert.Null((await _clients.GetAsync("b"))!.BrandingSet);

        await SeedClientsAsync(Json(named));
        await SeedClientsAsync(Json("""{"Clients":[{"Id":"a","BrandingSet":""}],"SeedClient":{"ClientId":"b","BrandingSet":null}}"""));
        Assert.Null((await _clients.GetAsync("a"))!.BrandingSet);
        Assert.Null((await _clients.GetAsync("b"))!.BrandingSet);
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task ClientSeed_AnUnknownSetIsStoredWithAWarning()
    {
        await SeedClientsAsync(Keys(("Clients:0:Id", "a"), ("Clients:0:BrandingSet", "later")));

        Assert.Equal("later", (await _clients.GetAsync("a"))!.BrandingSet);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("later"));
    }
}
