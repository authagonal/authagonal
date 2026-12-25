namespace Authagonal.Core.Stores;

/// <summary>
/// <see cref="IUserStore.RecordFailedLoginAsync"/> could not write the failure, because too many writers were
/// changing the same record at once. The account's count does not include this attempt.
/// </summary>
public sealed class FailedLoginNotRecordedException : Exception
{
    public FailedLoginNotRecordedException(string userId, int attempts)
        : base($"The failed login for user {userId} was not recorded after {attempts} attempts.") { }
}
