namespace Authagonal.Core.Models;

/// <summary>
/// One provisioning transaction's mark on a person's account in an app, written before it confirms. It is what
/// keeps another transaction, one that fails beside it, from deleting that account.
/// </summary>
public sealed class ProvisionHold
{
    public required string UserId { get; set; }
    public required string AppId { get; set; }
    public required string TransactionId { get; set; }
    public DateTimeOffset HeldAt { get; set; }

    /// <summary>Whether the transaction has succeeded; while it has not, it is still under way.</summary>
    public bool Settled { get; set; }
}
