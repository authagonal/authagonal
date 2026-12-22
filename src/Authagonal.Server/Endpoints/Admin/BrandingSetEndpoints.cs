using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;

namespace Authagonal.Server.Endpoints.Admin;

/// <summary>
/// The branding sets a client may name. Every route answers 501 on a host that registers no
/// <see cref="IBrandingSetStore"/>.
/// </summary>
public static class BrandingSetEndpoints
{
    public static IEndpointRouteBuilder MapBrandingSetAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/branding-sets")
            .RequireAuthorization("IdentityAdmin")
            .WithTags("Admin - Branding sets");

        group.MapGet("/", ListBrandingSets);
        group.MapGet("/{name}", GetBrandingSet);
        group.MapPost("/", CreateBrandingSet);
        group.MapPut("/{name}", UpdateBrandingSet);
        group.MapDelete("/{name}", DeleteBrandingSet);

        return app;
    }

    // The store comes from the request's services, not from a handler parameter: it is optional, and a
    // minimal-API parameter nothing registers is read as the body.
    private static IBrandingSetStore? StoreOf(HttpContext http) => http.RequestServices.GetService<IBrandingSetStore>();

    private static async Task<IResult> ListBrandingSets(HttpContext http, CancellationToken ct)
    {
        if (StoreOf(http) is not { } store) return NoStore();

        var sets = await store.ListAsync(ct);
        return TypedResults.Json(
            new BrandingSetListResponse { BrandingSets = sets.Select(ToResponse).ToList() },
            AuthagonalJsonContext.Default.BrandingSetListResponse);
    }

    private static async Task<IResult> GetBrandingSet(string name, HttpContext http, CancellationToken ct)
    {
        if (StoreOf(http) is not { } store) return NoStore();

        var set = await store.GetAsync(name, ct);
        return set is null
            ? Results.NotFound()
            : TypedResults.Json(ToResponse(set), AuthagonalJsonContext.Default.BrandingSetResponse);
    }

    // The body is read as JSON rather than bound to a type, so that a branding of the wrong shape is
    // refused here in this API's error shape.
    private static async Task<IResult> CreateBrandingSet(
        JsonElement body,
        IAuditLogger audit,
        HttpContext http,
        CancellationToken ct)
    {
        if (StoreOf(http) is not { } store) return NoStore();

        string? name;
        JsonElement branding;
        try
        {
            name = Property(body, "name") is { ValueKind: JsonValueKind.String } supplied ? supplied.GetString() : null;
            branding = Property(body, "branding");
        }
        catch (InvalidOperationException)
        {
            return Invalid(NotText);
        }

        if (BrandingSetRules.RejectName(name) is { } badName)
            return Invalid(badName);

        if (BrandingSetRules.RejectBranding(branding) is { } badBranding)
            return Invalid(badBranding);

        var now = DateTimeOffset.UtcNow;
        var set = new BrandingSet { Name = name!, BrandingJson = branding.GetRawText(), CreatedAt = now, UpdatedAt = now };

        // The store decides, not a read before it: two creates at once would both pass the read.
        if (!await store.CreateAsync(set, ct))
            return TypedResults.Json(new ErrorInfoResponse { Error = "branding_set_exists", ErrorDescription = $"Branding set '{name}' already exists" }, AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 409);

        await audit.LogAsync(AdminActor.Of(http), "branding_set.created", "branding_set", set.Name, null, ct);

        return Results.Created($"/api/v1/branding-sets/{set.Name}", ToResponse(set));
    }

    private static async Task<IResult> UpdateBrandingSet(
        string name,
        JsonElement body,
        IAuditLogger audit,
        HttpContext http,
        CancellationToken ct)
    {
        if (StoreOf(http) is not { } store) return NoStore();

        var set = await store.GetAsync(name, ct);
        if (set is null) return Results.NotFound();

        JsonElement branding;
        try
        {
            branding = Property(body, "branding");
        }
        catch (InvalidOperationException)
        {
            return Invalid(NotText);
        }

        if (BrandingSetRules.RejectBranding(branding) is { } badBranding)
            return Invalid(badBranding);

        // A new instance: a store may hand back the object it holds.
        var updated = new BrandingSet
        {
            Name = set.Name,
            BrandingJson = branding.GetRawText(),
            CreatedAt = set.CreatedAt,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        await store.UpdateAsync(updated, ct);
        await audit.LogAsync(AdminActor.Of(http), "branding_set.updated", "branding_set", updated.Name, null, ct);

        return TypedResults.Json(ToResponse(updated), AuthagonalJsonContext.Default.BrandingSetResponse);
    }

    // Allowed while clients name the set: their pages fall back to the tenant's branding.
    private static async Task<IResult> DeleteBrandingSet(
        string name,
        IAuditLogger audit,
        HttpContext http,
        CancellationToken ct)
    {
        if (StoreOf(http) is not { } store) return NoStore();

        if (await store.GetAsync(name, ct) is null) return Results.NotFound();

        await store.DeleteAsync(name, ct);
        await audit.LogAsync(AdminActor.Of(http), "branding_set.deleted", "branding_set", name, null, ct);
        return Results.NoContent();
    }

    // A lone surrogate escape parses and cannot be decoded: reading it throws.
    private const string NotText = "the body holds a key or value that is not valid text";

    /// <summary>A property of the body, matched without regard to case as bound requests are.</summary>
    private static JsonElement Property(JsonElement body, string name)
    {
        var found = default(JsonElement);
        if (body.ValueKind != JsonValueKind.Object) return found;

        foreach (var property in body.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                found = property.Value;
        }

        return found;
    }

    private static BrandingSetResponse ToResponse(BrandingSet set) => new()
    {
        Name = set.Name,
        Branding = ReadDocument(set.BrandingJson),
        CreatedAt = set.CreatedAt,
        UpdatedAt = set.UpdatedAt,
    };

    /// <summary>
    /// The stored document. Only a write around this API can have left one that is not JSON, and that must
    /// not stop the list being read, so it shows as empty.
    /// </summary>
    private static JsonElement ReadDocument(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }
    }

    private static IResult Invalid(string description) =>
        TypedResults.Json(new ErrorInfoResponse { Error = "invalid_request", ErrorDescription = description }, AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 400);

    private static IResult NoStore() =>
        TypedResults.Json(new ErrorInfoResponse { Error = "not_supported", ErrorDescription = "This host registers no branding set store" }, AuthagonalJsonContext.Default.ErrorInfoResponse, statusCode: 501);
}
