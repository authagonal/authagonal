using System.Reflection;

namespace Authagonal.Tests.Infrastructure;

/// <summary>A store double that hands every call to a function, for injecting a failure or a race into one.</summary>
public class Intercept<T> : DispatchProxy where T : class
{
    private Func<MethodInfo, object?[], Func<object?>, object?> _call = null!;
    private T _inner = null!;

    /// <summary><paramref name="call"/> gets the method, its arguments and the call on <paramref name="inner"/>.</summary>
    public static T Around(T inner, Func<MethodInfo, object?[], Func<object?>, object?> call)
    {
        var proxy = Create<T, Intercept<T>>();
        var self = (Intercept<T>)(object)proxy;
        self._inner = inner;
        self._call = call;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        _call(targetMethod!, args!, () =>
        {
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
            {
                throw inner;
            }
        });
}
