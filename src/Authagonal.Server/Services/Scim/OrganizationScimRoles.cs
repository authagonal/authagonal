using Authagonal.Core.Models;
using Microsoft.Extensions.Configuration;

namespace Authagonal.Server.Services.Scim;

/// <summary>What one part of a request does to the roles a directory gives a person.</summary>
internal enum ScimRoleEditKind
{
    /// <summary>These values and no others.</summary>
    Set,

    /// <summary>These values beside the ones already held.</summary>
    Add,

    /// <summary>Not these values.</summary>
    Remove,
}

/// <summary>One change to a person's <c>roles</c>, by the directory's own names for them.</summary>
/// <param name="Primary">
/// For a removal by <c>primary eq</c>, which names it takes: the primary one, or all the others. The values are
/// then found among the roles held, the first one an answer lists being the primary.
/// </param>
internal sealed record ScimRoleEdit(ScimRoleEditKind Kind, IReadOnlyList<string> Values, bool? Primary = null);

/// <summary>
/// The roles an organisation's directory manages on a membership, and how its names for them map to ours.
/// </summary>
/// <remarks>
/// The directory manages the roles its map names and the default role, and nothing else. A role somebody gave
/// the member another way, such as an owner's, is neither removed by a write that does not mention it nor shown
/// to the directory: it has no name for it.
/// </remarks>
internal sealed class OrganizationScimRoles
{
    private readonly IReadOnlyDictionary<string, List<string>> _map;
    private readonly string _defaultRole;
    private readonly bool _mapNamesDefault;
    private readonly HashSet<string> _managed;

    internal OrganizationScimRoles(IReadOnlyDictionary<string, List<string>> map, string defaultRole)
    {
        _map = map;
        _defaultRole = defaultRole;
        _managed = map.Values.SelectMany(roles => roles).ToHashSet(StringComparer.Ordinal);
        _mapNamesDefault = !_managed.Add(defaultRole);
    }

    /// <summary>The mapping in force for <paramref name="organization"/>: its own settings, else the host's.</summary>
    internal static OrganizationScimRoles For(Organization organization, IConfiguration configuration) => new(
        ScimRoleSettings.RoleMap(organization.Scim, configuration),
        ScimRoleSettings.DefaultRole(organization.Scim, configuration));

    /// <summary>
    /// <paramref name="held"/> after <paramref name="edits"/> in order. A member left with no managed role is
    /// given the default one. Values the map lacks change nothing and are handed to
    /// <paramref name="unmapped"/>.
    /// </summary>
    /// <param name="held">The roles the member holds.</param>
    /// <param name="edits">What the request does to them.</param>
    /// <param name="unmapped">Handed each value the map lacks.</param>
    /// <param name="assigned">
    /// The names the directory has assigned, brought up to date by the edits. Null where there is no record of
    /// them: they are then taken to be those <see cref="Shown"/> gives for <paramref name="held"/>.
    /// </param>
    internal List<string> Apply(
        IReadOnlyList<string> held, IReadOnlyList<ScimRoleEdit> edits, Action<string> unmapped, List<string>? assigned = null)
    {
        var roles = held.Distinct(StringComparer.Ordinal).ToList();
        assigned ??= [.. Shown(roles)];
        foreach (var sent in edits)
        {
            var edit = sent.Primary is { } primary ? ByPrimary(roles, primary) : sent;
            var named = Mapped(edit.Values, unmapped);
            switch (edit.Kind)
            {
                case ScimRoleEditKind.Set:
                    assigned.Clear();
                    Assign(assigned, edit.Values);
                    roles.RemoveAll(role => _managed.Contains(role) && !named.Contains(role));
                    break;

                case ScimRoleEditKind.Add:
                    Assign(assigned, edit.Values);
                    // A default the map does not name only stands in for a role, so the first real one replaces it.
                    if (named.Count > 0 && !_mapNamesDefault)
                        roles.Remove(_defaultRole);
                    break;

                case ScimRoleEditKind.Remove:
                    // Two names may give one role: it goes only when no name the member keeps gives it too.
                    assigned.RemoveAll(name => edit.Values.Contains(name, StringComparer.OrdinalIgnoreCase));
                    var kept = assigned
                        .SelectMany(name => _map.TryGetValue(name, out var given) ? given : [])
                        .ToHashSet(StringComparer.Ordinal);
                    roles.RemoveAll(role => named.Contains(role) && !kept.Contains(role));
                    named = [];
                    break;
            }

            roles.AddRange(named.Where(role => !roles.Contains(role, StringComparer.Ordinal)));
        }

        // Once, when every edit is made: a later one may give the role an earlier one left the member without.
        return WithDefault(roles);
    }

    private ScimRoleEdit ByPrimary(IReadOnlyList<string> held, bool primary)
    {
        var shown = Shown(held);
        // The only role somebody has is their primary one, and Entra's removal of it takes all the directory gave.
        return primary && shown.Count <= 1
            ? new ScimRoleEdit(ScimRoleEditKind.Set, [])
            : new ScimRoleEdit(ScimRoleEditKind.Remove, [.. primary ? shown.Take(1) : shown.Skip(1)]);
    }

    /// <summary><paramref name="held"/>, with the default role added when it has no managed one.</summary>
    internal List<string> WithDefault(IReadOnlyList<string> held) =>
        held.Any(_managed.Contains) ? [.. held] : [.. held, _defaultRole];

    /// <summary>
    /// The directory's names for <paramref name="held"/>, in the map's own order and spelling: every name whose
    /// roles are all held, without one whose roles another shown name gives together with more.
    /// </summary>
    internal IReadOnlyList<string> Shown(IReadOnlyList<string> held)
    {
        var names = _map.Where(entry => entry.Value.Count > 0 && entry.Value.All(held.Contains)).ToList();
        return
        [
            .. names
                .Where(entry => !names.Any(other =>
                    other.Value.Count > entry.Value.Count && entry.Value.All(other.Value.Contains)))
                .Select(entry => entry.Key),
        ];
    }

    // In the map's own spelling, whatever the request's. A value the map lacks names nothing.
    private void Assign(List<string> assigned, IReadOnlyList<string> values) =>
        assigned.AddRange(_map.Keys
            .Where(name => values.Contains(name, StringComparer.OrdinalIgnoreCase) && !assigned.Contains(name, StringComparer.OrdinalIgnoreCase))
            .ToList());

    private List<string> Mapped(IReadOnlyList<string> values, Action<string> unmapped)
    {
        var roles = new List<string>();
        foreach (var value in values)
        {
            if (_map.TryGetValue(value, out var given))
                roles.AddRange(given.Where(role => !roles.Contains(role, StringComparer.Ordinal)));
            else
                unmapped(value);
        }

        return roles;
    }
}
