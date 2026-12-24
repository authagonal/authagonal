using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// Stores the branding sets of the <c>BrandingSets</c> configuration section at startup, before clients are
/// seeded. A set the section names has its document replaced; a set it does not name is left alone.
/// </summary>
/// <remarks>
/// The store is asked for when there is something to store, never injected: it is optional, and a host
/// whose own provider registers none has to start.
/// </remarks>
public sealed class BrandingSetSeedService(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<BrandingSetSeedService> logger) : IHostedService
{
    // Text is stored as written: the default encoder's six-character escapes would count against the length limit.
    private static readonly JsonSerializerOptions Unescaped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Whether an empty scalar in the section means null, as it has to on .NET 9, whose JSON provider gives
    /// <c>null</c> as an empty string. .NET 10 keeps the two apart.
    /// </summary>
    internal bool EmptyIsNull { get; init; } =
#if NET9_0
        true;
#else
        false;
#endif

    public async Task StartAsync(CancellationToken ct)
    {
        var entries = configuration.GetSection("BrandingSets").GetChildren().ToList();
        if (entries.Count == 0)
        {
            logger.LogDebug("No branding set seed configuration found");
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IBrandingSetStore>() is not { } store)
        {
            logger.LogWarning("Ignoring the BrandingSets configuration section: this host registers no IBrandingSetStore");
            return;
        }

        foreach (var entry in entries)
        {
            var name = entry["Name"];
            if (BrandingSetRules.RejectName(name) is { } badName)
            {
                logger.LogError("Skipping BrandingSets entry {Index} ('{Name}'): {Reason}", entry.Key, name, badName);
                continue;
            }

            if (ReadBranding(entry) is not { } document)
            {
                logger.LogError("Skipping branding set '{Name}': it has no Branding", name);
                continue;
            }

            using var parsed = JsonDocument.Parse(document);
            if (BrandingSetRules.RejectBranding(parsed.RootElement) is { } badBranding)
            {
                logger.LogError("Skipping branding set '{Name}': {Reason}", name, badBranding);
                continue;
            }

            var existing = await store.GetAsync(name!, ct);
            var now = DateTimeOffset.UtcNow;
            var set = new BrandingSet
            {
                Name = name!,
                BrandingJson = document,
                CreatedAt = existing?.CreatedAt ?? now,
                UpdatedAt = now,
            };

            // A create that loses means another replica made the set since the read, so it is replaced.
            if (existing is null && !await store.CreateAsync(set, ct))
            {
                set.CreatedAt = (await store.GetAsync(name!, ct))?.CreatedAt ?? now;
                await store.UpdateAsync(set, ct);
            }
            else if (existing is not null)
            {
                await store.UpdateAsync(set, ct);
            }
            logger.LogInformation("Seeded branding set {Name}", name);
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>The entry's <c>Branding</c> as a JSON document, or null when the entry has none.</summary>
    private string? ReadBranding(IConfigurationSection entry)
    {
        // Asked of the children, because an empty object binds as a key with no value and no children.
        var branding = entry.GetChildren().FirstOrDefault(c => c.Key.Equals("Branding", StringComparison.OrdinalIgnoreCase));
        if (branding is null) return null;

        var fields = branding.GetChildren().ToList();
        if (fields.Count == 0)
            return ScalarOf(branding) is { } scalar ? JsonValue.Create(scalar).ToJsonString(Unescaped) : "{}";
        if (IsArray(fields))
            return ToNode(branding)!.ToJsonString(Unescaped);

        var document = new JsonObject();
        foreach (var field in fields)
        {
            var known = OrganizationBranding.BrandingSetKeys.TryGetValue(field.Key, out var key);
            var name = known ? key.Name : field.Key;

            // Only a field's own value is read as null: there a null inherits.
            if (!field.GetChildren().Any() && ScalarOf(field) is null)
                document[name] = null;
            else
                document[name] = known ? ToNode(field, key.Kind) : ToNode(field);
        }

        return document.ToJsonString(Unescaped);
    }

    /// <summary>
    /// A configured value as the kind its key takes. Configuration holds only strings, so the kind has to
    /// come from the key; a value that cannot be that kind is passed through for the check to refuse.
    /// </summary>
    private JsonNode? ToNode(IConfigurationSection section, OrganizationBranding.Kind kind)
    {
        var hasChildren = section.GetChildren().Any();
        if (kind == OrganizationBranding.Kind.Boolean && !hasChildren && bool.TryParse(section.Value, out var flag))
            return JsonValue.Create(flag);

        // An empty list in a JSON file arrives as an empty string.
        if (kind == OrganizationBranding.Kind.Languages && !hasChildren && section.Value is { Length: 0 })
            return new JsonArray();

        return ToNode(section);
    }

    /// <summary>A section whose shape is its own: an array when every child is an index, else an object.</summary>
    private JsonNode? ToNode(IConfigurationSection section)
    {
        var children = section.GetChildren().ToList();
        if (children.Count == 0)
            return section.Value is { } scalar ? JsonValue.Create(scalar) : null;

        if (IsArray(children))
            return new JsonArray(children.Select(ToNode).ToArray());

        var node = new JsonObject();
        foreach (var child in children)
            node[child.Key] = ToNode(child);
        return node;
    }

    /// <summary>The section's own value, or null when it has none to give.</summary>
    private string? ScalarOf(IConfigurationSection section) =>
        EmptyIsNull && section.Value is { Length: 0 } ? null : section.Value;

    private static bool IsArray(List<IConfigurationSection> children) =>
        children.All(c => int.TryParse(c.Key, out _));
}
