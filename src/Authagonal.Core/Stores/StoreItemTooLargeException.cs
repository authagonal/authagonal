namespace Authagonal.Core.Stores;

/// <summary>
/// A store refused a write because the record is larger than its storage service accepts. The record was not
/// written; one already stored under the same key is unchanged. The service's own exception is the
/// <see cref="Exception.InnerException"/>.
/// </summary>
/// <remarks>
/// Throwing it is optional: a store that lets the service's exception through answers as it always has.
/// </remarks>
public sealed class StoreItemTooLargeException(string message, Exception? innerException = null)
    : Exception(message, innerException);
