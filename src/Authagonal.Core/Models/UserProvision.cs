namespace Authagonal.Core.Models;

public sealed class UserProvision
{
    public required string UserId { get; set; }
    public required string AppId { get; set; }
    public DateTimeOffset ProvisionedAt { get; set; }

    /// <summary>
    /// Set while the record is the claim of one provisioning transaction that is not known to have succeeded: it
    /// speaks for an account only if that transaction does. Null on a record that needs no proof.
    /// </summary>
    public string? TransactionId { get; set; }
}
