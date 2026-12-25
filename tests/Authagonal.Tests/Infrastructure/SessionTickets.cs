using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests.Infrastructure;

/// <summary>Reads the session ticket out of a response.</summary>
internal static class SessionTickets
{
    /// <summary>The session ticket a response sets, or null when it sets none.</summary>
    public static AuthenticationTicket? Read(AuthagonalTestFactory factory, HttpResponseMessage response)
    {
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var prefix = options.Cookie.Name + "=";
        var value = response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.LastOrDefault(c => c.StartsWith(prefix, StringComparison.Ordinal))
            : null;
        return value is null ? null : options.TicketDataFormat.Unprotect(Uri.UnescapeDataString(value[prefix.Length..].Split(';')[0]));
    }
}
