using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Authagonal.Server;

/// <summary>
/// Writes the session cookie with the id <see cref="TableTicketStore"/> gave a login. The cookie handler builds the
/// cookie from the id it read from the request cookie, whatever the store did with that session, so the claim
/// holding the old id is replaced on the way into the cookie. Reading is unchanged.
/// </summary>
internal sealed class SessionKeyTicketFormat(
    ISecureDataFormat<AuthenticationTicket> inner,
    IHttpContextAccessor httpContextAccessor) : ISecureDataFormat<AuthenticationTicket>
{
    public string Protect(AuthenticationTicket data) => inner.Protect(Replace(data));
    public string Protect(AuthenticationTicket data, string? purpose) => inner.Protect(Replace(data), purpose);
    public AuthenticationTicket? Unprotect(string? protectedText) => inner.Unprotect(protectedText);
    public AuthenticationTicket? Unprotect(string? protectedText, string? purpose) => inner.Unprotect(protectedText, purpose);

    private AuthenticationTicket Replace(AuthenticationTicket ticket)
    {
        // Matched on the value: the type of the handler's session-id claim is private to it.
        if (httpContextAccessor.HttpContext?.Items[TableTicketStore.ReplacedKeysItem] is not Dictionary<string, string> replaced
            || !ticket.Principal.Claims.Any(c => replaced.ContainsKey(c.Value)))
            return ticket;

        var identity = new ClaimsIdentity(
            ticket.Principal.Claims.Select(c => replaced.TryGetValue(c.Value, out var key)
                ? new Claim(c.Type, key, c.ValueType, c.Issuer)
                : c),
            ticket.Principal.Identity?.AuthenticationType);
        return new AuthenticationTicket(new ClaimsPrincipal(identity), ticket.Properties, ticket.AuthenticationScheme);
    }
}
