namespace Authagonal.Core.Stores;

/// <summary>
/// An operation that needs an existing user found none: <see cref="IUserStore.UpdateAsync"/> was asked to
/// write a user that is not there, typically because it was deleted after the caller read it.
/// </summary>
/// <remarks>
/// Deliberately not an <see cref="InvalidOperationException"/>, which callers of the user store catch to mean
/// an email address collision or a concurrent update.
/// </remarks>
public sealed class UserNotFoundException(string userId, Exception? innerException = null)
    : Exception($"User '{userId}' does not exist.", innerException)
{
    public string UserId { get; } = userId;
}
