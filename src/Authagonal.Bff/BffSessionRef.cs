using System.Collections;
using System.Security.Cryptography;
using System.Text;

namespace Authagonal.Bff;

/// <summary>
/// How a log names a session. The session id is the session cookie's value, so it is never written; a short hash
/// of it ties the lines about one session together.
/// </summary>
internal static class BffSessionRef
{
    /// <summary>A shorter id is left alone: replacing it would mangle the text around it.</summary>
    private const int MinIdLength = 16;

    /// <summary>How far into what an error holds the id is looked for.</summary>
    private const int MaxDepth = 8;

    public static string Of(string sessionId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..12].ToLowerInvariant();

    /// <summary>
    /// An error from something that was given the session id (a store, cache or lock), as it may be logged:
    /// itself, unless it names the id in its text, its <see cref="Exception.Data"/> or an error inside it, in which
    /// case its text alone, with the reference in the id's place.
    /// </summary>
    public static Exception Scrub(Exception error, string sessionId) =>
        Names(error, sessionId)
            ? new ScrubbedException(Replaced(error.ToString(), sessionId))
            : error;

    private static string Replaced(string text, string sessionId) =>
        sessionId.Length >= MinIdLength ? text.Replace(sessionId, Of(sessionId), StringComparison.Ordinal) : text;

    private static bool Names(Exception error, string sessionId) =>
        sessionId.Length >= MinIdLength && Holds(error, sessionId, 0);

    /// <summary>True when the id is anywhere in <paramref name="value"/> that a log or a handler may read.</summary>
    private static bool Holds(object? value, string id, int depth)
    {
        if (depth > MaxDepth)
            return false;

        bool Inside(object? inner) => Holds(inner, id, depth + 1);
        return value switch
        {
            null => false,
            string text => text.Contains(id, StringComparison.Ordinal),
            byte[] bytes => Encoding.UTF8.GetString(bytes).Contains(id, StringComparison.Ordinal),
            AggregateException many => Inside(many.ToString()) || Inside(many.Data) || many.InnerExceptions.Any(Inside),
            Exception e => Inside(e.ToString()) || Inside(e.Data) || Inside(e.InnerException),
            IDictionary map => map.Keys.Cast<object>().Any(Inside) || map.Values.Cast<object?>().Any(Inside),
            IEnumerable items => items.Cast<object?>().Any(Inside),
            _ => Inside(value.ToString()),
        };
    }

    /// <summary>
    /// Makes a call that is given the session id, to a store, a cache or a lock. A failure is thrown on as it came
    /// unless it names the id, and then as <see cref="Scrub"/> gives it; <paramref name="failed"/> is handed the same.
    /// A cancellation stays one, with the same token; it and <see cref="BffRefreshUnavailableException"/> pass through
    /// untouched unless the cancellation names the id.
    /// </summary>
    public static async Task<T> CallAsync<T>(string sessionId, Func<Task<T>> call, Action<Exception>? failed = null)
    {
        try
        {
            return await call();
        }
        catch (OperationCanceledException ex) when (Names(ex, sessionId))
        {
            var message = Replaced(ex.Message, sessionId);
            throw ex is TaskCanceledException
                ? new TaskCanceledException(message, null, ex.CancellationToken)
                : new OperationCanceledException(message, ex.CancellationToken);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or BffRefreshUnavailableException))
        {
            var error = Scrub(ex, sessionId);
            failed?.Invoke(error);
            if (ReferenceEquals(error, ex))
                throw;
            throw error;
        }
    }

    /// <inheritdoc cref="CallAsync{T}"/>
    public static Task CallAsync(string sessionId, Func<Task> call, Action<Exception>? failed = null) =>
        CallAsync(sessionId, async () =>
        {
            await call();
            return true;
        }, failed);

    private sealed class ScrubbedException(string text) : Exception(text)
    {
        public override string ToString() => Message;
    }
}
