using System.IO.Compression;
using System.Net;
using System.Text;
using System.Web;
using System.Xml;

namespace Authagonal.Tests.Infrastructure;

/// <summary>One federated sign-in in a new browser, through an OIDC or a SAML connection.</summary>
public static class FederatedSignIn
{
    /// <summary>Returns where the callback sent the browser. A SAML NameID is the email where none is given.</summary>
    public static async Task<string> RunAsync(
        AuthagonalTestFactory factory, OidcMockHandler upstream, string kind, string connectionId, string samlEntityId,
        string? nameId = null)
    {
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        if (kind == "oidc")
        {
            var login = await client.GetAsync($"/oidc/{connectionId}/login?returnUrl=/");
            Assert.True(login.StatusCode == HttpStatusCode.Redirect,
                $"sign-in start -> {(int)login.StatusCode} {await login.Content.ReadAsStringAsync()}");
            var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
            upstream.Nonce = qs["nonce"]!;
            var callback = await client.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(qs["state"]!)}");
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
            return callback.Headers.Location!.ToString();
        }

        var start = await client.GetAsync($"/saml/{connectionId}/login");
        Assert.True(start.StatusCode == HttpStatusCode.Redirect,
            $"sign-in start -> {(int)start.StatusCode} {await start.Content.ReadAsStringAsync()}");
        var query = HttpUtility.ParseQueryString(new Uri(start.Headers.Location!.ToString()).Query);
        using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(deflate, Encoding.UTF8);
        var doc = new XmlDocument();
        doc.LoadXml(await reader.ReadToEndAsync());
        var response = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs", samlEntityId, nameId ?? upstream.Email,
            inResponseTo: doc.DocumentElement!.GetAttribute("ID"), email: upstream.Email);
        var acs = await client.PostAsync($"/saml/{connectionId}/acs",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));
        Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
        return acs.Headers.Location!.ToString();
    }
}
