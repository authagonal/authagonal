namespace Authagonal.Server.Services.Scim;

/// <summary>
/// A request that is answered with a SCIM error instead of being carried out. Thrown rather than returned
/// because the last checks run inside the write itself, against the rows as they are by then.
/// </summary>
internal sealed class ScimRefusal(int status, string? scimType, string detail) : Exception(detail)
{
    internal int Status { get; } = status;

    internal string? ScimType { get; } = scimType;

    /// <summary>The seconds to name in <c>Retry-After</c>, or null to send none.</summary>
    internal int? RetryAfterSeconds { get; private init; }

    internal static ScimRefusal Invalid(string detail) => new(400, "invalidValue", detail);

    internal static ScimRefusal Taken(string detail) => new(409, "uniqueness", detail);

    internal static ScimRefusal NotFound(string userId) => new(404, "invalidValue", $"User '{userId}' not found");

    /// <summary>
    /// Not done, for a reason that may have passed by the next time: a directory keeps a 503 and sends the request
    /// again, where it reports a 400. One wording for every cause, because the causes are the host's.
    /// </summary>
    internal static ScimRefusal Unavailable(int? retryAfterSeconds = null) =>
        new(503, null, "The request could not be completed. Send it again later.") { RetryAfterSeconds = retryAfterSeconds };
}
