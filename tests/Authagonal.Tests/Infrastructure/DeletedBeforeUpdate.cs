using System.Reflection;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Tests.Infrastructure;

/// <summary>A user store in which one user is deleted just before an update of it lands.</summary>
public class DeletedBeforeUpdate : DispatchProxy
{
    private IUserStore _inner = null!;
    private string _userId = "";

    public static IUserStore Wrap(IUserStore inner, string userId)
    {
        var proxy = Create<IUserStore, DeletedBeforeUpdate>();
        var self = (DeletedBeforeUpdate)(object)proxy;
        self._inner = inner;
        self._userId = userId;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method!.Name == nameof(IUserStore.UpdateAsync) && ((AuthUser)args![0]!).Id == _userId
            ? DeleteThenUpdateAsync((AuthUser)args[0]!, (CancellationToken)args[1]!)
            : method.Invoke(_inner, args);

    private async Task DeleteThenUpdateAsync(AuthUser user, CancellationToken ct)
    {
        await _inner.DeleteAsync(user.Id, ct);
        await _inner.UpdateAsync(user, ct);
    }
}
