namespace Authagonal.Core.Models;

/// <summary>
/// A compensating <c>DELETE {callback}/users/{userId}</c> that a failed provisioning transaction could not
/// deliver: the app answered neither 2xx nor 404, twice, so the user may still hold an account there that
/// Authagonal rolled back. It is owed until the app answers 2xx or 404, and the owed-compensation retrier
/// sends it again until then.
/// </summary>
/// <remarks>
/// Kept in a store of its own (<see cref="Stores.IOwedCompensationStore"/>), never beside the provision
/// records: an owed delete is the opposite of the user being provisioned into the app, and reading one as a
/// provision record would make the orchestrator skip that app for the user.
/// </remarks>
public sealed class OwedCompensation
{
    public required string UserId { get; set; }
    public required string AppId { get; set; }

    /// <summary>The provisioning transaction whose rollback owes this delete, for the log.</summary>
    public string? TransactionId { get; set; }

    /// <summary>When the delete became owed. A provision record for the same user and app written at or after
    /// this time means the user was provisioned into the app again, and the delete is no longer owed.</summary>
    public DateTimeOffset OwedSince { get; set; }

    /// <summary>How many times the retrier has sent the delete and been refused.</summary>
    public int Attempts { get; set; }

    /// <summary>When the retrier next sends the delete.</summary>
    public DateTimeOffset NextAttemptAt { get; set; }

    /// <summary>What the last attempt got back (a status code or an error message), for the log.</summary>
    public string? LastError { get; set; }

    /// <summary>The partition every owed delete is kept in, so listing them is one partition read.</summary>
    public const string Partition = "owed";

    /// <summary>
    /// The row key of the owed delete for a user and app, the same on every backend. Each part is
    /// percent-escaped, so the separator cannot occur inside either and the key holds none of the characters
    /// Azure Tables refuses in a key (<c>/ \ # ?</c>).
    /// </summary>
    public static string KeyFor(string userId, string appId)
        => Uri.EscapeDataString(appId) + "|" + Uri.EscapeDataString(userId);
}
