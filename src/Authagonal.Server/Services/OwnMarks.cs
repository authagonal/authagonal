using System.Text.Json;
using Authagonal.Core.Models;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// Custom attributes that are this server's own record of an account and not something about the person. Only
/// this server writes them: a self-service caller, a federated sign-in's passthrough parameters and a
/// provisioning app's answer cannot, and no provisioning app is sent them.
/// </summary>
internal static class OwnMarks
{
    public const string Prefix = "authagonal:";

    /// <summary>
    /// How a record that decides what a sign-in may remove or restore begins. Since v0.22.0 a registration's
    /// attribute names have been limited to 64 characters, and these names are longer than that: none was put on an
    /// account by whoever registered it on such a release. Releases up to v0.21.0 had no limit.
    /// </summary>
    public const string Record = Prefix + "server_record_no_registration_can_write:";

    public static bool Is(string attribute) => attribute.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The most characters an account's custom attributes may take, as JSON, once a mark is on it. An Azure Table
    /// property holds 32,768 UTF-16 code units, the tightest of the shipped stores' limits, and the JSON is stored
    /// as it is measured here, non-ASCII characters escaped. The margin of 268 is left for what is added to the
    /// account afterwards. A store that holds less says so in <see cref="AuthUser.CustomAttributesRoom"/>.
    /// </summary>
    public const int RoomForAttributes = 32_500;

    /// <summary>
    /// The bound for an account that is being created and has not been read from its store, so that the store has
    /// not said how much room it has: that of the shipped store with the least, Azure Table under a field cipher.
    /// </summary>
    internal const int RoomBeforeItIsRead = 24_000;

    /// <summary>
    /// Puts <paramref name="mark"/> on the account, unless the account's attributes would then be too large: the
    /// save it is part of goes ahead without it.
    /// </summary>
    /// <returns>Whether the account has the mark with this value.</returns>
    public static bool TryAdd(AuthUser account, string mark, string value, ILogger logger)
    {
        if (!Fits(account, mark, value, logger))
            return false;

        account.CustomAttributes[mark] = value;
        return true;
    }

    /// <summary>Whether <see cref="TryAdd"/> would put the mark on the account; logs a warning where it would not.</summary>
    public static bool Fits(AuthUser account, string mark, string value, ILogger logger)
    {
        if (HasRoomFor(account, mark, value))
            return true;

        logger.LogWarning(
            "The custom attributes of {UserId} leave no room to note {Mark}; the account is saved without it",
            account.Id, mark);
        return false;
    }

    /// <summary><see cref="Fits"/>, for a caller that does not save the account without the mark.</summary>
    public static bool HasRoomFor(AuthUser account, string mark, string value)
    {
        var with = new Dictionary<string, string>(account.CustomAttributes, account.CustomAttributes.Comparer)
        {
            [mark] = value,
        };
        var size = JsonSerializer.Serialize(with, AuthagonalJsonContext.Default.DictionaryStringString).Length;
        return size <= (account.CustomAttributesRoom ?? RoomForAttributes);
    }
}
