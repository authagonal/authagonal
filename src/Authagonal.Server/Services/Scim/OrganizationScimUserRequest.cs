using System.Text.Json;
using System.Text.RegularExpressions;

namespace Authagonal.Server.Services.Scim;

/// <summary>
/// What one request asks of one person, read out of a POST or PUT body or a PATCH before anything is decided or
/// written: organisation scope decides attribute by attribute which of it reaches the account, so nothing here
/// touches one.
/// </summary>
/// <remarks>
/// <para>
/// A PATCH path, a key of a path-less PATCH object and a top-level member of a body are one thing written three
/// ways, so all three go through <see cref="Assign"/>. Entra sends dotted and filtered paths
/// (<c>emails[type eq "work"].value</c>) as keys of a path-less object too.
/// </para>
/// <para>
/// An attribute this library does not hold is accepted and ignored in every form. Entra stops provisioning a
/// person at the first refusal, and one attribute nobody stores must not leave a leaver active. A value that
/// cannot be read for an attribute that is held is refused.
/// </para>
/// <para>
/// Messages name attributes and never repeat values: they are answered to the caller and may be logged.
/// </para>
/// </remarks>
internal sealed partial class OrganizationScimUserRequest
{
    /// <summary>A string attribute: not mentioned, cleared (a null <see cref="Value"/>) or given a value.</summary>
    internal readonly record struct Sent(bool Given, string? Value)
    {
        internal static Sent As(string? value) => new(true, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";

    private readonly List<ScimRoleEdit> _roles = [];
    private string? _primaryEmail;
    private string? _workEmail;
    private Sent _preferredLanguage;
    private Sent _locale;
    private string? _displayName;
    private string? _formattedName;

    /// <summary>What the directory calls the person. Never cleared: a request without a usable one says nothing.</summary>
    internal string? UserName { get; private set; }

    internal Sent ExternalId { get; private set; }

    /// <summary>Null when the request does not mention it, which changes nothing.</summary>
    internal bool? Active { get; private set; }

    internal Sent GivenName { get; private set; }

    internal Sent FamilyName { get; private set; }

    /// <summary>The primary address, else the work one; null when neither was sent.</summary>
    internal string? Email => _primaryEmail ?? _workEmail;

    /// <summary>The language to write to the person in: <c>preferredLanguage</c>, else <c>locale</c>.</summary>
    internal Sent Language => _preferredLanguage is { Given: true, Value: not null } || !_locale.Given ? _preferredLanguage : _locale;

    /// <summary>What the request does to the person's roles, in order. Empty when it does not mention them.</summary>
    internal IReadOnlyList<ScimRoleEdit> Roles => _roles;

    /// <summary>
    /// Where a missing given name comes from: the first word of <c>displayName</c>, else of <c>name.formatted</c>.
    /// Neither is held for itself.
    /// </summary>
    internal string? WholeGivenName => WholeNameParts().FirstOrDefault();

    /// <summary>Where a missing family name comes from: what follows the first space of the same one.</summary>
    internal string? WholeFamilyName => WholeNameParts().Skip(1).FirstOrDefault();

    private string[] WholeNameParts() =>
        (_displayName ?? _formattedName)?.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries) ?? [];

    /// <summary>Drops the userName sent, so that the one held stays.</summary>
    internal void LeaveUserName() => UserName = null;

    /// <summary>Puts <paramref name="held"/> in place of the externalId sent: a PUT would clear one merely dropped.</summary>
    internal void LeaveExternalId(string? held) => ExternalId = new Sent(true, held);

    /// <summary>What a DELETE asks of the account and nothing more: that the person can no longer use it.</summary>
    internal static OrganizationScimUserRequest TurnOff() => new() { Active = false };

    /// <summary>The body of a POST or a PUT.</summary>
    /// <exception cref="ScimPatchException">The body is not one this reads.</exception>
    internal static OrganizationScimUserRequest FromResource(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new ScimPatchException("invalidSyntax", "The body must be a JSON object.");

        var request = new OrganizationScimUserRequest();
        request.AssignAll(body, ScimRoleEditKind.Set);
        return request;
    }

    /// <summary>The body of a PATCH, its operations applied in order.</summary>
    /// <exception cref="ScimPatchException">The body, or one of its operations, is not one this reads.</exception>
    internal static OrganizationScimUserRequest FromPatch(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || Member(body, "Operations") is not { ValueKind: JsonValueKind.Array } operations)
            throw new ScimPatchException("invalidSyntax", "The body must be a JSON object with an Operations array.");

        var request = new OrganizationScimUserRequest();
        foreach (var operation in operations.EnumerateArray())
            request.Operate(operation);
        return request;
    }

    private void Operate(JsonElement operation)
    {
        if (operation.ValueKind != JsonValueKind.Object
            || Member(operation, "op") is not { ValueKind: JsonValueKind.String } op)
            throw new ScimPatchException("invalidSyntax", "Every operation must be an object with an op.");

        var path = Member(operation, "path") switch
        {
            null or { ValueKind: JsonValueKind.Null } => null,
            { ValueKind: JsonValueKind.String } text => Attribute(text.GetString()!),
            _ => throw new ScimPatchException("invalidPath", "An operation's path must be a string."),
        };
        var value = Member(operation, "value");

        switch (op.GetString()!.Trim().ToLowerInvariant())
        {
            case "add":
                Write(path, value, ScimRoleEditKind.Add);
                break;
            case "replace":
                Write(path, value, ScimRoleEditKind.Set);
                break;
            case "remove":
                Remove(path, value);
                break;
            default:
                throw new ScimPatchException("invalidSyntax", "An operation's op must be add, replace or remove.");
        }
    }

    private void Write(string? path, JsonElement? value, ScimRoleEditKind wholeRoles)
    {
        if (string.IsNullOrEmpty(path))
        {
            if (value is not { ValueKind: JsonValueKind.Object } attributes)
                throw new ScimPatchException("invalidValue", "An operation without a path needs an object as its value.");
            AssignAll(attributes, wholeRoles);
            return;
        }

        RefuseReadOnly(path);
        if (value is not { } given)
        {
            if (IsHeld(path))
                throw new ScimPatchException("invalidValue", $"The operation on {path} has no value.");
            return;
        }

        // In a body an empty one of these is as good as absent; an operation aimed at one asked for a change that
        // cannot be made, and answering 200 would say it was.
        if (path.ToLowerInvariant() is "username" or "active"
            && (given.ValueKind == JsonValueKind.Null || given is { ValueKind: JsonValueKind.String } text && string.IsNullOrWhiteSpace(text.GetString())))
            throw new ScimPatchException("invalidValue", $"{path} needs a value.");

        Assign(path, given, wholeRoles);
    }

    // id, meta and schemas come back in every body a client read from here first, so in an object they are passed
    // over; only an operation aimed at one asks to change it.
    private void AssignAll(JsonElement attributes, ScimRoleEditKind wholeRoles)
    {
        foreach (var attribute in attributes.EnumerateObject())
            Assign(Attribute(attribute.Name), attribute.Value, wholeRoles);
    }

    private void Assign(string path, JsonElement value, ScimRoleEditKind wholeRoles)
    {
        switch (path.ToLowerInvariant())
        {
            case "username":
                UserName = Sent.As(Text(path, value)).Value ?? UserName;
                return;
            case "externalid":
                ExternalId = Sent.As(Text(path, value));
                return;
            case "active":
                Active = Flag(path, value) ?? Active;
                return;
            case "displayname":
                _displayName = Sent.As(Text(path, value)).Value;
                return;
            case "name.formatted":
                _formattedName = Sent.As(Text(path, value)).Value;
                return;
            case "name.givenname":
                GivenName = Sent.As(Text(path, value));
                return;
            case "name.familyname":
                FamilyName = Sent.As(Text(path, value));
                return;
            case "name":
                AssignName(value);
                return;
            case "preferredlanguage":
                _preferredLanguage = Sent.As(Text(path, value));
                return;
            case "locale":
                _locale = Sent.As(Text(path, value));
                return;
            case "emails":
                AssignEmails(value);
                return;
            case "roles":
                _roles.Add(new ScimRoleEdit(wholeRoles, Values(path, value)));
                return;
        }

        if (Filtered(path) is not { } filtered || filtered.Leaf is not (null or "value"))
            return;

        if (filtered.Attribute == "emails")
        {
            var address = Values(path, value).FirstOrDefault();
            if (filtered.Is("primary", "true"))
                _primaryEmail = address ?? _primaryEmail;
            else if (filtered.Is("type", "work"))
                _workEmail = address ?? _workEmail;
            return;
        }

        // One role chosen by a filter is the person's role, whichever verb carries it: Entra adds the primary one
        // when it believes there is none and replaces it otherwise, and means the same both times.
        _roles.Add(new ScimRoleEdit(ScimRoleEditKind.Set, Values(path, value)));
    }

    private void AssignName(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                GivenName = FamilyName = Sent.As(null);
                _formattedName = null;
                return;
            case JsonValueKind.Object:
                foreach (var part in value.EnumerateObject())
                    if (part.Name.ToLowerInvariant() is "givenname" or "familyname" or "formatted")
                        Assign("name." + part.Name, part.Value, ScimRoleEditKind.Set);
                return;
            default:
                throw new ScimPatchException("invalidValue", "name must be an object.");
        }
    }

    // The whole attribute replaces whatever an earlier operation chose. An element that names neither a type nor
    // primary is read as the work address, as a client-scoped create reads it.
    private void AssignEmails(JsonElement value)
    {
        string? primary = null, work = null;
        foreach (var element in Elements("emails", value))
        {
            var address = ElementValue("emails", element);
            if (address is null)
                continue;

            var isObject = element.ValueKind == JsonValueKind.Object;
            if (isObject && Member(element, "primary") is { } flag && Flag("emails.primary", flag) == true)
                primary ??= address;

            var type = isObject && Member(element, "type") is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
            if (string.IsNullOrEmpty(type) || type.Equals("work", StringComparison.OrdinalIgnoreCase))
                work ??= address;
        }

        if (primary is null && work is null)
            return;
        (_primaryEmail, _workEmail) = (primary, work);
    }

    private void Remove(string? path, JsonElement? value)
    {
        if (string.IsNullOrEmpty(path))
            throw new ScimPatchException("noTarget", "A remove operation needs a path.");
        RefuseReadOnly(path);

        switch (path.ToLowerInvariant())
        {
            case "username" or "active":
                throw new ScimPatchException("mutability", $"{path} cannot be removed.");
            case "externalid":
                ExternalId = Sent.As(null);
                return;
            case "name":
                GivenName = FamilyName = Sent.As(null);
                _formattedName = null;
                return;
            case "displayname":
                _displayName = null;
                return;
            case "name.formatted":
                _formattedName = null;
                return;
            case "name.givenname":
                GivenName = Sent.As(null);
                return;
            case "name.familyname":
                FamilyName = Sent.As(null);
                return;
            case "preferredlanguage":
                _preferredLanguage = Sent.As(null);
                return;
            case "locale":
                _locale = Sent.As(null);
                return;
            case "roles":
                _roles.Add(value is { ValueKind: not JsonValueKind.Null } named
                    ? new ScimRoleEdit(ScimRoleEditKind.Remove, Values(path, named))
                    : new ScimRoleEdit(ScimRoleEditKind.Set, []));
                return;
        }

        // An account always has an address, so taking one away changes nothing.
        if (Filtered(path) is not { Attribute: "roles", Leaf: null or "value" } roles)
            return;
        // Read as anything else, a filter would take roles it does not select.
        _roles.Add(roles.Clauses switch
        {
            [{ Key: "value" } one] => new ScimRoleEdit(ScimRoleEditKind.Remove, [one.Value]),
            [{ Key: "primary" } flag] when bool.TryParse(flag.Value, out var primary) =>
                new ScimRoleEdit(ScimRoleEditKind.Remove, [], primary),
            _ => throw new ScimPatchException("invalidFilter", "Roles can be removed by value eq or by primary eq only."),
        });
    }

    private static void RefuseReadOnly(string path)
    {
        var attribute = path.ToLowerInvariant();
        if (attribute is "id" or "meta" or "groups" || attribute.StartsWith("meta.", StringComparison.Ordinal))
            throw new ScimPatchException("mutability", $"{path} is read-only.");
    }

    private static bool IsHeld(string path) =>
        path.ToLowerInvariant() is "username" or "externalid" or "active" or "displayname" or "name"
            or "name.givenname" or "name.familyname" or "name.formatted" or "preferredlanguage" or "locale" or "emails" or "roles"
        || Filtered(path) is not null;

    // The core schema's URN may stand before any attribute, and alone it is the whole resource.
    private static string Attribute(string path)
    {
        path = path.Trim();
        if (!path.StartsWith(UserSchema, StringComparison.OrdinalIgnoreCase))
            return path;
        return path.Length == UserSchema.Length ? "" : path[UserSchema.Length] == ':' ? path[(UserSchema.Length + 1)..] : path;
    }

    /// <summary>One element of <c>emails</c> or <c>roles</c> chosen by equality, <c>roles[primary eq "true"].value</c>.</summary>
    private sealed record FilteredPath(string Attribute, IReadOnlyList<KeyValuePair<string, string>> Clauses, string? Leaf)
    {
        internal string? Equal(string attribute) =>
            Clauses.Where(c => c.Key == attribute).Select(c => c.Value).FirstOrDefault();

        internal bool Is(string attribute, string value) =>
            string.Equals(Equal(attribute), value, StringComparison.OrdinalIgnoreCase);
    }

    private static FilteredPath? Filtered(string path)
    {
        var bracket = path.IndexOf('[');
        var attribute = bracket < 0 ? "" : path[..bracket].Trim().ToLowerInvariant();
        if (attribute is not ("emails" or "roles"))
            return null;

        var match = ElementPath().Match(path[bracket..]);
        if (!match.Success)
            throw new ScimPatchException("invalidPath", $"The filter in the path on {attribute} is not one this reads.");

        var clauses = Clause().Matches(match.Groups["filter"].Value)
            .Select(c => KeyValuePair.Create(
                c.Groups["name"].Value.ToLowerInvariant(),
                c.Groups["text"].Success ? c.Groups["text"].Value : c.Groups["flag"].Value))
            .ToList();
        return new FilteredPath(attribute, clauses, match.Groups["leaf"] is { Success: true } leaf ? leaf.Value.ToLowerInvariant() : null);
    }

    [GeneratedRegex("""^\[\s*(?<filter>\w+\s+eq\s+(?:"[^"]*"|true|false)(?:\s+and\s+\w+\s+eq\s+(?:"[^"]*"|true|false))*)\s*\](?:\.(?<leaf>\w+))?$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ElementPath();

    [GeneratedRegex("""(?<name>\w+)\s+eq\s+(?:"(?<text>[^"]*)"|(?<flag>true|false))""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Clause();

    private static JsonElement? Member(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    private static string? Text(string path, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        _ => throw new ScimPatchException("invalidValue", $"{path} must be a string."),
    };

    private static bool? Flag(string path, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        JsonValueKind.String when bool.TryParse(value.GetString(), out var flag) => flag,
        // Refused rather than guessed at: a flag read as false turns somebody off.
        _ => throw new ScimPatchException("invalidValue", $"{path} must be true or false."),
    };

    private static IEnumerable<JsonElement> Elements(string path, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray(),
        JsonValueKind.Null => [],
        JsonValueKind.Object or JsonValueKind.String => [value],
        _ => throw new ScimPatchException("invalidValue", $"{path} must be a list."),
    };

    private static string? ElementValue(string path, JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => Member(element, "value") is { } value ? Sent.As(Text(path + ".value", value)).Value : null,
        _ => Sent.As(Text(path, element)).Value,
    };

    private static List<string> Values(string path, JsonElement value) =>
        [.. Elements(path, value).Select(element => ElementValue(path, element)).OfType<string>()];
}
