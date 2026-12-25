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
    /// How a record that decides what a sign-in may remove or restore begins. An earlier release stores any
    /// attribute a registration names, up to 64 characters, so these names are longer than that: none can have
    /// been put on an account before the upgrade by whoever registered it.
    /// </summary>
    public const string Record = Prefix + "server_record_no_registration_can_write:";

    public static bool Is(string attribute) => attribute.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
}
