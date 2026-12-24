using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Server;
using Authagonal.Server.Endpoints;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

public sealed class DeviceAuthorizationTests : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();

        // Add device_code grant type to the admin client (confidential)
        var client = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.AdminClientId);
        client!.AllowedGrantTypes = ["client_credentials", GrantTypes.DeviceCode];
        client.AllowedScopes = ["openid", "profile", "email", "offline_access", AuthagonalTestFactory.AdminScope];
        client.AllowOfflineAccess = true;
        await _factory.ClientStore.UpsertAsync(client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    // -----------------------------------------------------------------------
    // POST /connect/deviceauthorization
    // -----------------------------------------------------------------------

    [Fact]
    public async Task DeviceAuthorization_ValidClient_ReturnsCodePair()
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
            ["scope"] = "openid profile email"
        });

        var response = await _client.PostAsync("/connect/deviceauthorization", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.NotNull(json.GetProperty("device_code").GetString());
        Assert.NotNull(json.GetProperty("user_code").GetString());
        Assert.NotNull(json.GetProperty("verification_uri").GetString());
        Assert.NotNull(json.GetProperty("verification_uri_complete").GetString());
        Assert.True(json.GetProperty("expires_in").GetInt32() > 0);
        Assert.True(json.GetProperty("interval").GetInt32() > 0);

        // User code format: XXXX-XXXX
        var userCode = json.GetProperty("user_code").GetString()!;
        Assert.Matches(@"^[A-Z0-9]{4}-[A-Z0-9]{4}$", userCode);
    }

    /// <summary>
    /// The complete URI names the client only when that client has a set, which is all the page wants it for,
    /// and following it opens the page under that set. The URI for typing the code names nobody.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeviceAuthorization_CompleteUri_LeadsToThePageOfTheClientsSet(bool withSet)
    {
        await _factory.NameClientAsync(AuthagonalTestFactory.AdminClientId, withSet);
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
            ["scope"] = "openid"
        });
        var json = await (await _client.PostAsync("/connect/deviceauthorization", form)).Content.ReadFromJsonAsync<JsonElement>();
        var userCode = json.GetProperty("user_code").GetString()!;
        var carried = $"?user_code={userCode}" + (withSet ? $"&client_id={AuthagonalTestFactory.AdminClientId}" : "");

        Assert.Equal($"{AuthagonalTestFactory.TestIssuer}/device", json.GetProperty("verification_uri").GetString());
        var complete = json.GetProperty("verification_uri_complete").GetString()!;
        Assert.Equal($"{AuthagonalTestFactory.TestIssuer}/device{carried}", complete);

        var landing = (await _client.GetAsync(new Uri(complete).PathAndQuery)).Headers.Location!.ToString();
        Assert.Equal($"/login/device{carried}", landing);
        Assert.Equal(withSet ? LoginPageBranding.SetAppName : LoginPageBranding.TenantAppName, await _factory.AppNameAtAsync(landing));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("?user_code=ABCD-EFGH", "?user_code=ABCD-EFGH")]
    [InlineData("?client_id=reader", "?client_id=reader")]
    [InlineData("?client_id=a%26b%3Dc&user_code=A%20B", "?user_code=A%20B&client_id=a%26b%3Dc")]
    [InlineData("?user_code=&client_id=%20&other=1", "")]
    public async Task Device_PassesOnTheCodeAndTheClient_AndNothingElse(string query, string passedOn)
    {
        var response = await _client.GetAsync("/device" + query);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/login/device" + passedOn, response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task DeviceAuthorization_UnknownClient_Returns401()
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "nonexistent",
            ["scope"] = "openid"
        });

        var response = await _client.PostAsync("/connect/deviceauthorization", form);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task DeviceAuthorization_ClientWithoutDeviceGrant_Returns400()
    {
        // test-client only has authorization_code + refresh_token
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["scope"] = "openid"
        });

        var response = await _client.PostAsync("/connect/deviceauthorization", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // -----------------------------------------------------------------------
    // POST /connect/token — device_code grant (polling)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task DeviceCodeGrant_BeforeApproval_ReturnsAuthorizationPending()
    {
        var deviceCodes = await RequestDeviceCodes();

        var tokenForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = deviceCodes.DeviceCode,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret
        });

        var response = await _client.PostAsync("/connect/token", tokenForm);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("authorization_pending", json.GetProperty("error").GetString());
    }

    [Fact]
    public async Task DeviceCodeGrant_PollingTooFast_ReturnsSlowDown()
    {
        // RFC 8628 §3.5 (F45): a second poll within the advertised interval must earn slow_down.
        var deviceCodes = await RequestDeviceCodes();

        FormUrlEncodedContent Poll() => new(new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = deviceCodes.DeviceCode,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret
        });

        var first = await _client.PostAsync("/connect/token", Poll());
        var firstJson = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("authorization_pending", firstJson.GetProperty("error").GetString());

        // Immediately poll again — inside the 5s interval.
        var second = await _client.PostAsync("/connect/token", Poll());
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        var secondJson = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("slow_down", secondJson.GetProperty("error").GetString());
    }

    /// <summary>
    /// A device grant is bound to the session that approved it, exactly as an interactive grant is.
    /// </summary>
    /// <remarks>
    /// The token endpoint called <c>BuildSubjectAsync(user, client)</c> with every optional argument defaulted,
    /// because <c>DeviceCodeData</c> had nowhere to carry them. So a device grant silently lost three controls:
    /// the upstream IdP's session bound (which clamps both the access token's <c>exp</c> and the refresh
    /// grant's <c>ExpiresAt</c>), <c>RevalidateOnRefresh</c> (which needs the connection id to re-ask the
    /// upstream on every rotation), and <c>sid</c>.
    /// <para>
    /// <c>sid</c> is the observable one without an IdP fixture, and its absence was not cosmetic:
    /// <c>DiscoveryEndpoint</c> claims "the OP puts <c>sid</c> in every ID token and in every Logout Token",
    /// and <c>SessionTermination</c> sent this client a logout token carrying the BROWSER's sid — an
    /// identifier the device RP never received and is entitled by OIDC Back-Channel Logout §2.6 to reject.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task DeviceCodeGrant_IdToken_CarriesTheApprovingSessionsSid()
    {
        await _factory.SeedTestUserAsync();
        var deviceCodes = await RequestDeviceCodes();

        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        // The sid the approving browser holds, read from its own session view.
        var session = await (await _client.GetAsync("/api/auth/session")).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync("/api/auth/device/approve",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["user_code"] = deviceCodes.UserCode })))
            .StatusCode);

        var tokenResponse = await _client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = GrantTypes.DeviceCode,
                ["device_code"] = deviceCodes.DeviceCode,
                ["client_id"] = AuthagonalTestFactory.AdminClientId,
                ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
            }));
        tokenResponse.EnsureSuccessStatusCode();

        var tokens = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
        var idToken = tokens.GetProperty("id_token").GetString()!;

        var payload = PayloadOf(idToken);
        Assert.True(payload.TryGetProperty("sid", out var sid), "the device id_token carried no sid");
        Assert.False(string.IsNullOrEmpty(sid.GetString()));

        // And it is the APPROVING session's sid, not a fresh one — otherwise back-channel logout still
        // cannot correlate the device.
        if (session.TryGetProperty("sessionId", out var browserSid) && browserSid.ValueKind == JsonValueKind.String)
            Assert.Equal(browserSid.GetString(), sid.GetString());
    }

    /// <summary>
    /// The carried session state survives serialization — the record is stored as JSON between the approval
    /// and the poll, through a source-generated context.
    /// </summary>
    [Fact]
    public async Task DeviceCodeData_RoundTripsTheSessionState()
    {
        var data = new DeviceCodeData
        {
            UserCode = "WDJB-MJHT",
            ClientId = "tv",
            Scopes = ["openid"],
            IsApproved = true,
            SubjectId = "user-1",
            SessionId = "sid-1",
            SessionMaxExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            AuthTime = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpstreamConnectionId = "acme-entra",
        };

        var json = JsonSerializer.Serialize(data, AuthagonalJsonContext.Default.DeviceCodeData);
        var read = JsonSerializer.Deserialize(json, AuthagonalJsonContext.Default.DeviceCodeData)!;

        Assert.Equal("sid-1", read.SessionId);
        Assert.Equal("acme-entra", read.UpstreamConnectionId);
        Assert.Equal(data.SessionMaxExpiresAt, read.SessionMaxExpiresAt);
        Assert.Equal(data.AuthTime, read.AuthTime);
    }

    private static JsonElement PayloadOf(string jwt)
    {
        var part = jwt.Split('.')[1];
        var padded = part.Replace('-', '+').Replace('_', '/')
            .PadRight(part.Length + (4 - part.Length % 4) % 4, '=');
        return JsonDocument.Parse(Convert.FromBase64String(padded)).RootElement.Clone();
    }

    [Fact]
    public async Task DeviceCodeGrant_AfterApproval_ReturnsTokens()
    {
        var user = await _factory.SeedTestUserAsync();
        var deviceCodes = await RequestDeviceCodes();

        // Login as the user
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        // Approve the device code
        var approveForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user_code"] = deviceCodes.UserCode
        });
        var approveResponse = await _client.PostAsync("/api/auth/device/approve", approveForm);
        Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);

        // Now poll for tokens
        var tokenForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = deviceCodes.DeviceCode,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret
        });

        var tokenResponse = await _client.PostAsync("/connect/token", tokenForm);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);

        // RFC 6749 §5.1's MUST. device_code is the one grant handled outside TokenGrantHandlers, so
        // it was the one token set that left /connect/token with no caching headers at all — an
        // intermediary is entitled to apply heuristic freshness to a 200 that says nothing.
        Assert.True(tokenResponse.Headers.CacheControl!.NoStore);
        Assert.Contains(tokenResponse.Headers.Pragma, p => p.Name == "no-cache");

        var tokens = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotNull(tokens.GetProperty("access_token").GetString());
    }

    [Fact]
    public async Task DeviceCodeGrant_InvalidDeviceCode_Returns400()
    {
        var tokenForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = "totally-invalid-code",
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret
        });

        var response = await _client.PostAsync("/connect/token", tokenForm);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task DeviceCodeGrant_WrongClient_Returns400()
    {
        var deviceCodes = await RequestDeviceCodes();

        // Try to exchange with test-client instead of admin-client
        var tokenForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = deviceCodes.DeviceCode,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        });

        var response = await _client.PostAsync("/connect/token", tokenForm);
        // Should fail — either unsupported_grant_type or invalid_grant
        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DeviceApproval_NotAuthenticated_Returns401()
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user_code"] = "ABCD-1234"
        });

        var response = await _client.PostAsync("/api/auth/device/approve", form);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task DeviceApproval_InvalidCode_Returns400()
    {
        await _factory.SeedTestUserAsync();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user_code"] = "ZZZZ-9999"
        });

        var response = await _client.PostAsync("/api/auth/device/approve", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task DeviceApproval_ElevenWrongCodes_Returns429()
    {
        // The user_code brute-force limiter (RFC 8628 §5.1) is a documented security claim with
        // nothing pinning it, so a refactor of this endpoint could drop it and CI would stay green.
        // Ten wrong codes are allowed in a minute; the eleventh must be refused outright.
        await _factory.SeedTestUserAsync();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        for (var attempt = 0; attempt < 10; attempt++)
        {
            var response = await _client.PostAsync("/api/auth/device/approve", WrongCodeForm(attempt));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var eleventh = await _client.PostAsync("/api/auth/device/approve", WrongCodeForm(10));
        Assert.Equal(HttpStatusCode.TooManyRequests, eleventh.StatusCode);

        // The limiter must gate the endpoint, not just the wrong-code path: a VALID code presented
        // once the budget is spent is refused too, otherwise an attacker who found one still wins.
        var codes = await RequestDeviceCodes();
        var withValidCode = await _client.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = codes.UserCode }));
        Assert.Equal(HttpStatusCode.TooManyRequests, withValidCode.StatusCode);
    }

    // -----------------------------------------------------------------------
    // user_code normalisation (RFC 8628 §6.1)
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("as-is")]         // WDJB-MJHT — the form we printed
    [InlineData("lowercase")]     // wdjb-mjht
    [InlineData("no-separator")]  // WDJBMJHT — the dash dropped
    [InlineData("space")]         // WDJB MJHT
    [InlineData("em-dash")]       // WDJB–MJHT, courtesy of smart punctuation
    [InlineData("padded")]        // "  wdjb mjht  "
    public async Task DeviceApproval_PunctuationVariantsOfTheSameCode_AllApprove(string variant)
    {
        await _factory.SeedTestUserAsync();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var codes = await RequestDeviceCodes();
        var bare = codes.UserCode.Replace("-", "");
        var submitted = variant switch
        {
            "as-is" => codes.UserCode,
            "lowercase" => codes.UserCode.ToLowerInvariant(),
            "no-separator" => bare,
            "space" => $"{bare[..4]} {bare[4..]}",
            "em-dash" => $"{bare[..4]}–{bare[4..]}",
            "padded" => $"  {bare[..4].ToLowerInvariant()} {bare[4..].ToLowerInvariant()}  ",
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };

        var response = await _client.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = submitted }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DeviceApproval_CodeWithNoAlphabetCharacters_Returns400()
    {
        // Normalisation is lenient, not blind: a submission that reduces to nothing is still a bad
        // code and must not reach the store as the "device_user:" prefix on its own.
        await _factory.SeedTestUserAsync();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var response = await _client.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = "---- ----" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_user_code", json.GetProperty("error").GetString());
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// The approval screen showed nothing about what was being approved, and
    /// <c>verification_uri_complete</c> pre-fills the code — so approval was one click on an opaque prompt.
    /// That is RFC 8628 §5.4's remote-phishing / illicit-consent-grant shape: an attacker starts a device
    /// flow, sends the victim the complete URI, and the victim authorises the ATTACKER's device against
    /// their own account. This endpoint is what makes informed consent possible.
    /// </summary>
    [Fact]
    public async Task DeviceInfo_DescribesTheRequestingClientAndScopes()
    {
        await _factory.SeedTestUserAsync();
        var deviceCodes = await RequestDeviceCodes();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var response = await _client.GetAsync(
            $"/api/auth/device/info?user_code={Uri.EscapeDataString(deviceCodes.UserCode)}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        // Which application is asking — the client the DEVICE request was made for, not the browser's.
        Assert.Equal(AuthagonalTestFactory.AdminClientId, body.GetProperty("clientId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("clientName").GetString()));
        // ...and for what.
        Assert.True(body.GetProperty("scopes").GetArrayLength() > 0);
    }

    /// <summary>Anonymous callers must not be able to probe codes through the info endpoint.</summary>
    [Fact]
    public async Task DeviceInfo_NotAuthenticated_Returns401()
    {
        var deviceCodes = await RequestDeviceCodes();

        var response = await _client.GetAsync(
            $"/api/auth/device/info?user_code={Uri.EscapeDataString(deviceCodes.UserCode)}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task DeviceInfo_InvalidCode_Returns400()
    {
        await _factory.SeedTestUserAsync();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var response = await _client.GetAsync("/api/auth/device/info?user_code=ZZZZ-9999");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // -----------------------------------------------------------------------
    // F256 — a poll must not be able to roll back a consume
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ApprovingAnAlreadyRedeemedCode_IsRefused()
    {
        await _factory.SeedTestUserAsync();
        var deviceCodes = await RequestDeviceCodes();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var approveForm = new Dictionary<string, string> { ["user_code"] = deviceCodes.UserCode };
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(approveForm))).StatusCode);

        var tokenForm = new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = deviceCodes.DeviceCode,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
        };
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsync("/connect/token", new FormUrlEncodedContent(tokenForm))).StatusCode);

        // The approval write is an unconditional full-row upsert and the row it writes carries
        // ConsumedAt = null, so an approval landing after a consume erases the marker the atomic
        // consume depends on and one approval yields a second token set.
        //
        // Through the API this is already blocked one step earlier — the user_code grant is marked
        // consumed on approval, so a second approval never reaches the device grant. The guard added
        // on the device grant itself is the belt to that brace, for any path that reaches the
        // approval write with a device code rather than a user code. This test pins the outcome both
        // of them exist to produce.
        var reapprove = await _client.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(approveForm));
        Assert.Equal(HttpStatusCode.BadRequest, reapprove.StatusCode);

        var secondToken = await _client.PostAsync("/connect/token", new FormUrlEncodedContent(tokenForm));
        Assert.Equal(HttpStatusCode.BadRequest, secondToken.StatusCode);
    }

    [Fact]
    public async Task ConcurrentApprovalsOfOneUserCode_OnlyOneIsHonoured()
    {
        // The sequential case above is stopped by a read of the user-code grant, and a read is
        // check-then-act: overlapping approvals all see it live, all pass, and all reach the approval
        // write. That write is an unconditional upsert of a row carrying ConsumedAt = null, so a
        // loser landing after the device's poll consumed the code re-arms it for a second token set.
        // The claim on the user code is now the conditional delete, so exactly one caller can proceed.
        await _factory.SeedTestUserAsync();
        var deviceCodes = await RequestDeviceCodes();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            _client.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(
                new Dictionary<string, string> { ["user_code"] = deviceCodes.UserCode }))));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));

        // And the one approval yields exactly one token set: the consumed marker the atomic redemption
        // writes is still there afterwards, not overwritten by a straggler.
        var tokenForm = new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = deviceCodes.DeviceCode,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
        };
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsync("/connect/token", new FormUrlEncodedContent(tokenForm))).StatusCode);

        var redeemed = await _factory.GrantStore.GetAsync($"device:{deviceCodes.DeviceCode}");
        Assert.NotNull(redeemed!.ConsumedAt);
    }

    /// <summary>
    /// The deny handler is the approve handler's sibling and carried the same race.
    /// </summary>
    /// <remarks>
    /// Found by the merge audit, not by a branch: the approve path was given an atomic claim on the
    /// user_code before its write, and deny was left on check-then-act with an unconditional full-row
    /// upsert followed by a non-atomic ConsumeAsync — so the same straggler that could re-arm a device code
    /// through approve could do it through deny, and a deny racing an approve could overwrite the decision.
    /// The consume-afterwards did not help: by the time it ran, the damaging write had happened.
    /// <para>
    /// Weakly non-vacuous, and it is worth saying so: with the claim reverted this test still passes,
    /// because five requests issued on one HttpClient against TestServer end up ordered closely enough that
    /// the first consume lands before the second read. <see cref="ApproveAndDenyRacingOneUserCode_OnlyOneDecisionSticks"/>
    /// is the load-bearing one — it fails when the claim is removed. Same caveat as the SQL rate-limit
    /// counter tests and the MFA single-use claim tests: an ordering the harness happens to impose is not
    /// the absence of a race.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ConcurrentDenialsOfOneUserCode_OnlyOneIsHonoured()
    {
        await _factory.SeedTestUserAsync();
        var deviceCodes = await RequestDeviceCodes();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            _client.PostAsync("/api/auth/device/deny", new FormUrlEncodedContent(
                new Dictionary<string, string> { ["user_code"] = deviceCodes.UserCode }))));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));

        // The decision stands and the user code is spent: a straggler cannot re-arm it.
        Assert.Null(await _factory.GrantStore.GetAsync($"device_user:{deviceCodes.UserCode}"));

        var denied = await _factory.GrantStore.GetAsync($"device:{deviceCodes.DeviceCode}");
        var data = System.Text.Json.JsonSerializer.Deserialize(
            denied!.Data, AuthagonalJsonContext.Default.DeviceCodeData)!;
        Assert.True(data.IsDenied);
        Assert.False(data.IsApproved);
    }

    /// <summary>A deny cannot overwrite an approval that already won the claim, or the reverse.</summary>
    [Fact]
    public async Task ApproveAndDenyRacingOneUserCode_OnlyOneDecisionSticks()
    {
        await _factory.SeedTestUserAsync();
        var deviceCodes = await RequestDeviceCodes();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var form = () => new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = deviceCodes.UserCode });

        var results = await Task.WhenAll(
            _client.PostAsync("/api/auth/device/approve", form()),
            _client.PostAsync("/api/auth/device/deny", form()));

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));

        var grant = await _factory.GrantStore.GetAsync($"device:{deviceCodes.DeviceCode}");
        var data = System.Text.Json.JsonSerializer.Deserialize(
            grant!.Data, AuthagonalJsonContext.Default.DeviceCodeData)!;
        // Exactly one decision, not both and not neither.
        Assert.True(data.IsApproved ^ data.IsDenied);
    }

    [Fact]
    public async Task PendingPoll_DoesNotRewriteTheGrant()
    {
        await _factory.SeedTestUserAsync();
        var deviceCodes = await RequestDeviceCodes();

        var before = await _factory.GrantStore.GetAsync($"device:{deviceCodes.DeviceCode}");
        Assert.NotNull(before);

        await _client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.DeviceCode,
            ["device_code"] = deviceCodes.DeviceCode,
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
        }));

        // The poll persisted a LastPolledAt marker through an unconditional upsert, which is what
        // could land on top of a concurrent consume. The §3.5 interval now rides the rate limiter, so
        // a pending poll leaves the grant untouched — nothing to roll anything back with.
        var after = await _factory.GrantStore.GetAsync($"device:{deviceCodes.DeviceCode}");
        Assert.NotNull(after);
        Assert.Equal(before!.Data, after!.Data);
    }
    // Wrong but well-formed: eight distinct characters drawn from the user_code alphabet (which has
    // no 0/1/I/L), so normalisation can't reject an attempt early and every one of them reaches the
    // store lookup the limiter is protecting.
    private static FormUrlEncodedContent WrongCodeForm(int attempt) =>
        new(new Dictionary<string, string> { ["user_code"] = $"ZZZZ-ZZZ{"ABCDEFGHJKM"[attempt]}" });

    private async Task<DeviceCodes> RequestDeviceCodes()
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = AuthagonalTestFactory.AdminClientId,
            ["client_secret"] = AuthagonalTestFactory.AdminClientSecret,
            ["scope"] = "openid profile email"
        });

        var response = await _client.PostAsync("/connect/deviceauthorization", form);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        return new DeviceCodes(
            json.GetProperty("device_code").GetString()!,
            json.GetProperty("user_code").GetString()!);
    }

    private sealed record DeviceCodes(string DeviceCode, string UserCode);
}
