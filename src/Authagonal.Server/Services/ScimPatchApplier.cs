using System.Text.Json;
using System.Text.RegularExpressions;
using Authagonal.Core.Models;

namespace Authagonal.Server.Services;

/// <summary>
/// A PATCH operation that cannot be applied as written.
/// </summary>
/// <remarks>
/// The applier returned void and silently dropped anything it did not recognise, so the endpoint
/// answered 200 OK for operations it had not performed. For a deprovisioning PATCH that means the
/// IdP records the user as disabled while the account stays live — the failure mode is invisible on
/// both sides. Carrying a scimType lets the endpoint answer with the error RFC 7644 §3.12 defines.
/// </remarks>
public sealed class ScimPatchException(string scimType, string detail) : Exception(detail)
{
    public string ScimType { get; } = scimType;
}

public static partial class ScimPatchApplier
{
    public sealed record PatchOperation(string Op, string? Path, JsonElement? Value);

    // SCIM value-path filter carrying the member id in the PATH, e.g. members[value eq "abc-123"].
    // This is Okta's deprovisioning shape; without parsing it a "remove member" is silently ignored.
    [GeneratedRegex("^value\\s+eq\\s+\"(?<id>[^\"]*)\"$", RegexOptions.IgnoreCase)]
    private static partial Regex MemberValueFilter();

    /// <summary>
    /// Applies user PATCH operations. Returns the operations that could NOT be honoured, so the caller can
    /// answer 400 instead of 200.
    /// </summary>
    /// <remarks>
    /// <c>remove</c> was not handled at all — it fell through the <c>replace or add</c> test and was silently
    /// discarded — and an unrecognised path did nothing while the response still said 200. The
    /// ServiceProviderConfig advertises <c>patch.supported = true</c>, so a client had every reason to
    /// believe a clear-attribute or unknown-path operation had been applied when it had not. Silent success
    /// on a write is the failure mode that matters: a directory believes it deprovisioned an attribute and
    /// never retries.
    /// </remarks>
    public static IReadOnlyList<string> ApplyToUser(AuthUser user, IReadOnlyList<PatchOperation> operations)
    {
        var unsupported = new List<string>();

        foreach (var op in operations)
        {
            var normalizedOp = op.Op.ToLowerInvariant();
            var path = NormalizePath(op.Path);

            // An attribute belonging to a schema extension this provider does not implement is IGNORED,
            // not refused. See IsUnimplementedSchemaExtension.
            if (IsUnimplementedSchemaExtension(path)) continue;

            RefuseUnwritablePath(normalizedOp, path);

            switch (normalizedOp)
            {
                case "replace" or "add":
                    if (op.Value is null)
                    {
                        unsupported.Add($"{op.Op} {op.Path}: no value supplied");
                        continue;
                    }
                    if (!ApplyUserValue(user, path, op.Value.Value, add: normalizedOp == "add"))
                        unsupported.Add($"{op.Op} {op.Path}: unsupported path");
                    break;

                case "remove":
                    if (!RemoveUserValue(user, path))
                        unsupported.Add($"remove {op.Path}: unsupported path");
                    break;

                default:
                    unsupported.Add($"{op.Op}: unsupported operation");
                    break;
            }
        }

        return unsupported;
    }

    /// <summary>
    /// Clears a user attribute. Only attributes with a meaningful empty state are removable: RFC 7644
    /// §3.5.2.2 aside, clearing <c>userName</c> or <c>active</c> would leave the resource unusable, so those
    /// are refused rather than silently ignored.
    /// </summary>
    private static bool RemoveUserValue(AuthUser user, string? path)
    {
        switch (path?.ToLowerInvariant())
        {
            case "name.givenname":
                user.FirstName = null;
                return true;
            case "name.familyname":
                user.LastName = null;
                return true;
            case "displayname":
                user.FirstName = null;
                user.LastName = null;
                return true;
            case "externalid":
                user.ExternalId = null;
                return true;
            case "preferredlanguage" or "locale":
                user.Locale = null;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Applies group PATCH operations. Returns the operations that could NOT be honoured, so the caller can
    /// answer 400 instead of 200.
    /// </summary>
    /// <remarks>
    /// The user side was given this contract and the group side was not: the switch below had no
    /// <c>default:</c> arm, so an unknown verb, an add/replace carrying no value, and a remove aimed at
    /// anything other than <c>members</c> all fell out of it untouched while the endpoint answered 200 with
    /// the resource. Group membership drives role assignment through <c>IScimGroupRoleMappingStore</c>, so a
    /// membership operation reported as applied but dropped leaves a departed user holding the group's mapped
    /// roles at the next token issuance — and the IdP, having been told 200, never retries it.
    /// </remarks>
    public static IReadOnlyList<string> ApplyToGroup(ScimGroup group, IReadOnlyList<PatchOperation> operations)
    {
        var unsupported = new List<string>();

        foreach (var op in operations)
        {
            var normalizedOp = op.Op.ToLowerInvariant();
            var path = NormalizePath(op.Path);

            // An attribute belonging to a schema extension this provider does not implement is IGNORED,
            // not refused. See IsUnimplementedSchemaExtension.
            if (IsUnimplementedSchemaExtension(path)) continue;

            RefuseUnwritablePath(normalizedOp, path);

            switch (normalizedOp)
            {
                case "add" when IsMembersPath(path) && op.Value is not null:
                    AddGroupMembers(group, op.Value.Value);
                    break;

                case "replace" when IsMembersPath(path):
                    // Full membership replacement ("set members"): drop the current set, add the supplied
                    // one. Previously this fell through to ApplyGroupValue, which handles only
                    // displayName/externalId — so a replace-members PATCH was silently dropped.
                    group.MemberUserIds.Clear();
                    if (op.Value is not null)
                        AddGroupMembers(group, op.Value.Value);
                    break;

                case "replace" or "add":
                    if (op.Value is null)
                    {
                        unsupported.Add($"{op.Op} {op.Path}: no value supplied");
                        continue;
                    }
                    if (!ApplyGroupValue(group, path, op.Value.Value))
                        unsupported.Add($"{op.Op} {op.Path}: unsupported path");
                    break;

                case "remove":
                    // Three member-removal shapes must all deprovision (or a removed user keeps mapped
                    // roles at next token issuance):
                    //   (1) path = members[value eq "id"]   → Okta: id encoded in the path filter (no value)
                    //   (2) path = members, value=[{value}] → Entra: id(s) in the value array
                    //   (3) path = members, no value        → remove ALL members
                    var filterId = ExtractMemberIdFromPath(path);
                    if (filterId is not null)
                    {
                        group.MemberUserIds.Remove(filterId);
                    }
                    else if (IsMembersPath(path))
                    {
                        if (op.Value is not null)
                            RemoveGroupMembers(group, op.Value.Value);
                        else
                            group.MemberUserIds.Clear();
                    }
                    else if (!RemoveGroupValue(group, path))
                    {
                        unsupported.Add($"remove {op.Path}: unsupported path");
                    }
                    break;

                default:
                    unsupported.Add($"{op.Op}: unsupported operation");
                    break;
            }
        }

        return unsupported;
    }

    /// <summary>
    /// Clears a group attribute. Only <c>externalId</c> has a meaningful empty state — clearing
    /// <c>displayName</c> would leave the group unnameable (RFC 7643 §4.2 makes it required), so that is
    /// refused rather than silently ignored, matching how <c>userName</c> and <c>active</c> are treated.
    /// </summary>
    private static bool RemoveGroupValue(ScimGroup group, string? path)
    {
        switch (path?.ToLowerInvariant())
        {
            case "externalid":
                group.ExternalId = null;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Refuses the two shapes RFC 7644 §3.5.2 gives their own scimType, so the client can tell them from
    /// "I do not recognise that attribute".
    /// </summary>
    /// <remarks>
    /// Both used to be reported as <c>invalidPath</c>. A connector reading scimType cannot then distinguish
    /// a typo in its attribute mapping (retry with a corrected path) from an attempt to write a
    /// server-assigned attribute such as <c>id</c> or <c>meta</c> (never retry — the value is not the
    /// client's to set), and the RFC names <c>noTarget</c> and <c>mutability</c> for exactly that.
    /// </remarks>
    private static void RefuseUnwritablePath(string normalizedOp, string? path)
    {
        if (normalizedOp == "remove" && string.IsNullOrEmpty(path))
            throw new ScimPatchException("noTarget", "A remove operation requires a path.");

        var attribute = path?.ToLowerInvariant();
        if (attribute is "id" or "meta" or "groups" || attribute?.StartsWith("meta.", StringComparison.Ordinal) == true)
            throw new ScimPatchException("mutability", $"'{path}' is read-only and is assigned by the server.");
    }

    private static bool ApplyUserValue(AuthUser user, string? path, JsonElement value, bool add)
    {
        switch (path?.ToLowerInvariant())
        {
            case "username":
                if (ReadString(value, "userName") is { Length: > 0 } login)
                    SetEmail(user, login);
                break;
            case "emails" or "emails[type eq \"work\"].value":
                if (ReadEmails(value) is { } email)
                    SetEmail(user, email);
                break;
            case "name.givenname":
                user.FirstName = ReadString(value, "name.givenName");
                break;
            case "name.familyname":
                user.LastName = ReadString(value, "name.familyName");
                break;
            case "displayname":
                ApplyDisplayName(user, ReadString(value, "displayName"));
                break;
            case "active":
                ApplyActive(user, value);
                break;
            case "externalid":
                user.ExternalId = ReadString(value, "externalId");
                break;
            case "preferredlanguage" or "locale":
                user.Locale = Locales.Normalize(ReadString(value, path));
                break;
            case null or "":
                // Value might be the full resource — apply individual fields
                if (value.ValueKind == JsonValueKind.Object)
                {
                    ApplyUserFromObject(user, value, add);
                    return true;
                }
                return false;
            default:
                return false;
        }

        return true;
    }

    // Shared by the path and pathless forms. Anything that is not a boolean is refused: ignored, it would be
    // answered 200 for an account left as it was; guessed at, a typo would deactivate it.
    private static void ApplyActive(AuthUser user, JsonElement value)
    {
        if (!TryReadBoolean(value, out var active))
            throw new ScimPatchException("invalidValue", "active must be a boolean.");
        user.IsActive = active;
    }

    /// <summary>
    /// A string attribute's value, or null for JSON null. Anything else is refused rather than passed over.
    /// </summary>
    private static string? ReadString(JsonElement value, string attribute) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        _ => throw new ScimPatchException("invalidValue", $"{attribute} must be a string."),
    };

    /// <summary>A JSON boolean, or the string form some provisioning clients send ("True", "False").</summary>
    private static bool TryReadBoolean(JsonElement value, out bool result)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            result = value.GetBoolean();
            return true;
        }

        result = false;
        return value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out result);
    }

    private static void SetEmail(AuthUser user, string email)
    {
        user.Email = email;
        user.NormalizedEmail = email.ToUpperInvariant();
    }

    /// <summary>The display name is not stored: it is read as the first and last name.</summary>
    private static void ApplyDisplayName(AuthUser user, string? display)
    {
        if (string.IsNullOrEmpty(display))
            return;

        var parts = display.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        user.FirstName = parts.Length > 0 ? parts[0] : null;
        user.LastName = parts.Length > 1 ? parts[1] : null;
    }

    /// <summary>
    /// A pathless value: every attribute a path can name is applied, and the others are not stored here.
    /// </summary>
    private static void ApplyUserFromObject(AuthUser user, JsonElement obj, bool add)
    {
        // What a read of the resource currently shows as displayName.
        var fullName = $"{user.FirstName} {user.LastName}".Trim();
        var shownName = fullName.Length > 0 ? fullName : user.Email;

        if (TryGetAttribute(obj, "active", out var active))
            ApplyActive(user, active);

        var login = TryGetAttribute(obj, "userName", out var userName) ? ReadString(userName, "userName") : null;
        ApplyEmails(user, obj, login, add);

        var hasGivenName = TryGetNamePart(obj, "givenName", out var givenName);
        if (hasGivenName)
            user.FirstName = givenName;
        var hasFamilyName = TryGetNamePart(obj, "familyName", out var familyName);
        if (hasFamilyName)
            user.LastName = familyName;

        if (TryGetAttribute(obj, "displayName", out var displayName))
        {
            // The name sub-attributes are preferred to it. One that is already what is shown is left alone:
            // splitting it again could move a word from one part of the name to the other.
            var display = ReadString(displayName, "displayName");
            if (!hasGivenName && !hasFamilyName && display != shownName)
                ApplyDisplayName(user, display);
        }

        if (TryGetAttribute(obj, "externalId", out var extId) && ReadString(extId, "externalId") is { } externalId)
            user.ExternalId = externalId;

        // Prefer preferredLanguage; fall back to locale when only that is sent.
        var preferred = TryGetAttribute(obj, "preferredLanguage", out var prefLang)
            ? ReadString(prefLang, "preferredLanguage")
            : null;
        var locale = TryGetAttribute(obj, "locale", out var loc) ? ReadString(loc, "locale") : null;
        if ((preferred ?? locale) is { } language)
            user.Locale = Locales.Normalize(language);
    }

    /// <summary>
    /// The address of a pathless value. <c>userName</c> is preferred to <c>emails</c>, as POST and PUT prefer it,
    /// and an <c>emails</c> of the wrong type is refused either way.
    /// </summary>
    private static void ApplyEmails(AuthUser user, JsonElement obj, string? login, bool add)
    {
        // An add puts entries beside the address the account has, so a secondary one leaves it as it is.
        Func<JsonElement, bool>? eligible = add ? IsAccountAddress : null;

        var given = TryGetAttribute(obj, "emails", out var emails);
        var givenWork = TryGetAttribute(obj, "emails[type eq \"work\"].value", out var workEmail);
        var address = given ? ReadEmails(emails, eligible) : null;
        var workAddress = givenWork ? ReadEmails(workEmail, eligible) : null;

        if (!string.IsNullOrEmpty(login))
        {
            SetEmail(user, login);
            return;
        }

        if (given && givenWork)
            throw new ScimPatchException("invalidValue", "'emails' is given more than once.");

        if ((address ?? workAddress) is { } email)
            SetEmail(user, email);
    }

    /// <summary>An <c>emails</c> entry that is primary, of type <c>work</c>, or of no stated type.</summary>
    private static bool IsAccountAddress(JsonElement entry)
    {
        if (TryGetAttribute(entry, "primary", out var primary)
            && TryReadBoolean(primary, out var isPrimary) && isPrimary)
        {
            return true;
        }

        if (!TryGetAttribute(entry, "type", out var type) || type.ValueKind == JsonValueKind.Null)
            return true;

        return type.ValueKind == JsonValueKind.String
            && (type.GetString() is { Length: 0 } || string.Equals(type.GetString(), "work", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A name sub-attribute, given inside <c>name</c> or under its path (<c>name.givenName</c>).</summary>
    private static bool TryGetNamePart(JsonElement obj, string part, out string? value)
    {
        var found = TryGetAttribute(obj, "name." + part, out var element);
        if (TryGetAttribute(obj, "name", out var name) && name.ValueKind == JsonValueKind.Object
            && TryGetAttribute(name, part, out var nested))
        {
            if (found)
                throw new ScimPatchException("invalidValue", $"'name.{part}' is given more than once.");
            (found, element) = (true, nested);
        }

        value = found ? ReadString(element, "name." + part) : null;
        return value is not null;
    }

    /// <summary>Writes one group attribute. False means the path is not one this provider supports.</summary>
    private static bool ApplyGroupValue(ScimGroup group, string? path, JsonElement value)
    {
        switch (path?.ToLowerInvariant())
        {
            case "displayname":
                group.DisplayName = ReadString(value, "displayName") ?? group.DisplayName;
                return true;
            case "externalid":
                group.ExternalId = ReadString(value, "externalId");
                return true;
            case null or "":
                // A pathless add/replace carries the resource itself — the shape Entra sends to rename a
                // group — which used to fall through ApplyGroupValue and be lost. Membership is excluded
                // deliberately: in the pathless form "add" and "replace" of a multi-valued attribute mean
                // different things, and guessing either wipes a membership or fails to record one, so that
                // shape is reported instead. The explicit path = "members" form handles both.
                if (value.ValueKind != JsonValueKind.Object)
                    return false;
                if (TryGetAttribute(value, "displayName", out var displayName))
                    group.DisplayName = ReadString(displayName, "displayName") ?? group.DisplayName;
                if (TryGetAttribute(value, "externalId", out var extId) && ReadString(extId, "externalId") is { } externalId)
                    group.ExternalId = externalId;
                return !TryGetAttribute(value, "members", out _);
            default:
                return false;
        }
    }

    /// <summary>
    /// Reads an attribute out of a JSON value by its SCIM name.
    /// </summary>
    /// <remarks>
    /// Attribute names are case insensitive (RFC 7643 §2.1) and may be qualified with their core schema URN
    /// (RFC 7644 §3.10), in a value object exactly as in a path. <see cref="JsonElement.TryGetProperty(string,
    /// out JsonElement)"/> does neither, so the properties are compared here. An object carrying the attribute
    /// twice, under any spelling, is refused with <c>invalidValue</c> (RFC 7644 §3.12): which of the two was
    /// meant cannot be told.
    /// </remarks>
    private static bool TryGetAttribute(JsonElement obj, string name, out JsonElement value)
    {
        var found = false;
        value = default;

        foreach (var property in obj.EnumerateObject())
        {
            if (!string.Equals(NormalizePath(property.Name), name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (found)
                throw new ScimPatchException("invalidValue", $"'{name}' is given more than once.");

            value = property.Value;
            found = true;
        }

        return found;
    }

    private static bool IsMembersPath(string? path)
        => string.Equals(path, "members", StringComparison.OrdinalIgnoreCase);

    // Parses a member value-path filter (members[value eq "id"]) and returns the id, or null when the
    // path isn't that shape.
    private static string? ExtractMemberIdFromPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;

        var open = path.IndexOf('[');
        if (open < 0 || !path.EndsWith(']'))
            return null;

        var attr = path[..open].Trim();
        if (!string.Equals(attr, "members", StringComparison.OrdinalIgnoreCase))
            return null;

        var filter = path[(open + 1)..^1].Trim();
        var match = MemberValueFilter().Match(filter);
        return match.Success ? match.Groups["id"].Value : null;
    }

    private static void AddGroupMembers(ScimGroup group, JsonElement value)
    {
        var memberIds = ExtractMemberIds(value);
        foreach (var id in memberIds)
        {
            if (!group.MemberUserIds.Contains(id))
                group.MemberUserIds.Add(id);
        }
    }

    private static void RemoveGroupMembers(ScimGroup group, JsonElement value)
    {
        var memberIds = ExtractMemberIds(value);
        foreach (var id in memberIds)
        {
            group.MemberUserIds.Remove(id);
        }
    }

    private static List<string> ExtractMemberIds(JsonElement value)
    {
        var ids = new List<string>();

        // Null asserts no members. Anything else that is not an array would name nobody and be answered 200.
        if (value.ValueKind == JsonValueKind.Null)
            return ids;
        if (value.ValueKind != JsonValueKind.Array)
            throw new ScimPatchException("invalidValue", "members must be an array.");

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new ScimPatchException("invalidValue", "Each member must be an object.");
            if (TryGetAttribute(item, "value", out var v) && v.ValueKind == JsonValueKind.String)
                ids.Add(v.GetString()!);
        }

        return ids;
    }

    /// <summary>
    /// The address a PATCH on <c>emails</c> means, which is the PRIMARY one, or null when the value names no
    /// address. A value of the wrong type is refused.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null, an empty string, an empty array and entries with no <c>value</c> name no address. They are not
    /// refused: a PATCH is refused whole, so an <c>active: false</c> beside one would leave a leaver active.
    /// </para>
    /// <para>
    /// This once took the first element of the array. <c>emails</c> is multi-valued and unordered, and POST and
    /// PUT both select on <c>primary</c>, so an IdP sending [work-alias, primary] in that order (the order is
    /// theirs, not the spec's) rewrote the account's userName, its normalized email and its login identity to
    /// an ALIAS. The account then answered to an address its owner may not control, and the real one stopped
    /// resolving.
    /// </para>
    /// </remarks>
    private static string? ReadEmails(JsonElement value, Func<JsonElement, bool>? eligible = null)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.String:
                return value.GetString() is { Length: > 0 } text ? text : null;
            case JsonValueKind.Array:
                break;
            default:
                throw new ScimPatchException("invalidValue", "emails must be a string or an array.");
        }

        string? first = null;
        string? primaryAddress = null;

        // Every entry is read, so that a wrongly typed one is refused wherever it stands.
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new ScimPatchException("invalidValue", "Each emails entry must be an object.");
            if (!TryGetAttribute(item, "value", out var element) || ReadString(element, "emails.value") is not { } address)
                continue;
            if (eligible is not null && !eligible(item))
                continue;

            first ??= address;
            if (TryGetAttribute(item, "primary", out var primary)
                && TryReadBoolean(primary, out var isPrimary) && isPrimary)
            {
                primaryAddress ??= address;
            }
        }

        // No entry claimed primary: fall back to the first, matching what POST and PUT do when the
        // provisioning client marks nothing. An empty value picked here names no address, as in a PUT.
        var picked = primaryAddress ?? first;
        return string.IsNullOrEmpty(picked) ? null : picked;
    }

    /// <summary>
    /// True when the path names an attribute in a schema EXTENSION this provider does not implement, in
    /// which case the operation is ignored instead of refused.
    /// </summary>
    /// <remarks>
    /// <see cref="NormalizePath"/> has already stripped the two core URN prefixes, so a path still
    /// carrying one belongs to a schema we do not serve. The enterprise user extension
    /// (<c>urn:ietf:params:scim:schemas:extension:enterprise:2.0:User</c>) is the case that matters:
    /// Entra and Okta map <c>department</c> and <c>manager</c> through it in their DEFAULT attribute
    /// mappings, and this provider implements core only.
    /// <para>
    /// Refusing was both inconsistent and dangerous. POST and PUT already ignore an enterprise block
    /// silently, because nothing binds those JSON members, so only PATCH objected, and a connector that
    /// created users happily then failed every incremental sync with 400 <c>invalidPath</c>. Worse, a
    /// PATCH is refused WHOLE: one unsupported attribute discarded every other operation in the same
    /// request, so a request carrying both <c>department</c> and <c>active: false</c> left a LEAVER
    /// ACTIVE. Deprovisioning stuck behind an attribute we were never going to store is the failure this
    /// prevents.
    /// </para>
    /// <para>
    /// Deliberately narrow: it only relaxes URN-qualified extension attributes. A misspelled CORE path
    /// (<c>name.givenNam</c>) still returns 400, because that is a mapping mistake the operator needs to
    /// see, and silent success on a write is the failure mode this file exists to avoid.
    /// </para>
    /// </remarks>
    private static bool IsUnimplementedSchemaExtension(string? path) =>
        path is not null && path.StartsWith("urn:", StringComparison.OrdinalIgnoreCase);

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        // Remove "urn:ietf:params:scim:schemas:core:2.0:User:" prefix if present
        const string userSchemaPrefix = "urn:ietf:params:scim:schemas:core:2.0:User:";
        if (path.StartsWith(userSchemaPrefix, StringComparison.OrdinalIgnoreCase))
            return path[userSchemaPrefix.Length..];

        const string groupSchemaPrefix = "urn:ietf:params:scim:schemas:core:2.0:Group:";
        if (path.StartsWith(groupSchemaPrefix, StringComparison.OrdinalIgnoreCase))
            return path[groupSchemaPrefix.Length..];

        // A path that is the bare core schema URN, with no attribute after it, addresses the whole
        // resource — the same thing a client says by omitting the path. Normalizing it to null routes it
        // to the whole-object handler.
        //
        // It matters because of the extension rule in IsUnimplementedSchemaExtension: without this, a
        // path still starting with "urn:" is ignored, and this one would be silently DROPPED rather than
        // applied. That is the one outcome this file refuses to produce — a directory told 200 for a
        // write that did not happen never retries it. It used to answer 400, which was wrong but safe;
        // ignoring it would have been wrong and dangerous.
        if (path.Equals(userSchemaPrefix[..^1], StringComparison.OrdinalIgnoreCase) ||
            path.Equals(groupSchemaPrefix[..^1], StringComparison.OrdinalIgnoreCase))
            return null;

        return path;
    }
}
