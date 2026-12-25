namespace Authagonal.Core.Services;

/// <summary>
/// The one place an email address is split into local part and domain.
/// </summary>
/// <remarks>
/// There were two conventions in the tree. The storage layer and the auto-confirm check took
/// everything after the LAST '@' (matching <c>UserEmailDomainEntity.DomainOf</c>, which is what the
/// domain blind index answers "all users @acme.com" from). Every forced-SSO gate — password login,
/// passkey login, passkey enrolment, and the authorize login_hint — took everything after the FIRST.
/// <para>
/// For an address with two '@' the two disagree, and the SSO gate is the one that fails open:
/// <c>bob@x@corp.com</c> yields <c>x@corp.com</c> there, which matches no registered SSO domain, so
/// forced SSO simply does not fire — while the rest of the system files the account under
/// <c>corp.com</c>. Registration accepted such addresses (it required only that '@' appear somewhere)
/// and SCIM create did not validate the shape at all. Those gates are load-bearing: the passkey one
/// carries a comment saying a local passkey "must NOT sidestep it (and its 2FA / conditional access /
/// deprovisioning)".
/// </para>
/// </remarks>
public static class EmailDomain
{
    /// <summary>
    /// The form a domain is compared and keyed in: upper-cased, then lower-cased (both invariant).
    /// </summary>
    /// <remarks>
    /// Users are looked up by the upper-cased address, so two spellings that reach the same account have
    /// to reach the same domain here. Lower-casing alone does not do that: U+017F upper-cases to
    /// <c>S</c> but is its own lower case. An ASCII domain comes out simply lower-cased.
    /// </remarks>
    public static string Normalize(string domain)
    {
        ArgumentNullException.ThrowIfNull(domain);
        return domain.ToUpperInvariant().ToLowerInvariant();
    }

    /// <summary>
    /// The key a row saved by an earlier version, which only lower-cased, may still be under; null when
    /// that is the same as <see cref="Normalize"/>.
    /// </summary>
    /// <remarks>
    /// Only the domain as it was spelled gives it: for an already normalised one, such as <see cref="Of"/>
    /// returns and the SSO gates pass to the store, it is null. A lookup therefore does not reach such a row
    /// on their behalf, and the rows are moved at startup instead.
    /// </remarks>
    public static string? EarlierKey(string domain)
    {
        var lowered = domain.ToLowerInvariant();
        return string.Equals(lowered, Normalize(domain), StringComparison.Ordinal) ? null : lowered;
    }

    /// <summary>
    /// The <see cref="Normalize">normalised</see> domain of <paramref name="email"/>, or null when it
    /// carries none.
    /// </summary>
    public static string? Of(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;

        var at = email.LastIndexOf('@');
        if (at < 0 || at == email.Length - 1) return null;

        return Normalize(email[(at + 1)..]);
    }

    /// <summary>
    /// True when <paramref name="email"/> has exactly one '@' with a non-empty local part and domain.
    /// </summary>
    /// <remarks>
    /// An address with two or more '@' has a domain that is ambiguous by construction, which is what
    /// let one part of the system read it as a different domain from another. Rejecting it at every
    /// creation path removes the ambiguity rather than trying to agree on how to resolve it.
    /// </remarks>
    public static bool HasUnambiguousDomain(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;

        var at = email.IndexOf('@');
        return at > 0 && at == email.LastIndexOf('@') && at < email.Length - 1;
    }
}
