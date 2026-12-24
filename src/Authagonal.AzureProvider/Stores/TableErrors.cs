using Azure;

namespace Authagonal.AzureProvider.Stores;

internal static class TableErrors
{
    /// <summary>
    /// The table service refused a write for its size: one property over 64 KiB
    /// (<c>PropertyValueTooLarge</c>) or the entity as a whole over 1 MiB (<c>EntityTooLarge</c>). A
    /// transaction reports the same codes on its <c>TableTransactionFailedException</c>.
    /// </summary>
    public static bool IsTooLarge(RequestFailedException ex)
        => ex.ErrorCode is "PropertyValueTooLarge" or "EntityTooLarge";
}
