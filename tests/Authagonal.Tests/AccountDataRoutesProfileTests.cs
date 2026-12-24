using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// The profile tells the account page whether data export and account deletion are served: by the routes
/// the host maps, unless configuration says otherwise.
/// </summary>
public sealed class AccountDataRoutesProfileTests
{
    private const string Export = "/api/v1/account/export";
    private const string Erasure = "/api/v1/account/erasure";

    private static async Task<(bool Export, bool Erasure)> ProfileFlagsAsync(
        Action<IEndpointRouteBuilder>? map = null, Action<AuthagonalTestFactory>? configure = null)
    {
        await using var factory = new AuthagonalTestFactory { MapHostEndpoints = map };
        configure?.Invoke(factory);
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.SeedTestDataAsync();
        await factory.SeedTestUserAsync();
        (await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" }))
            .EnsureSuccessStatusCode();

        var profile = await client.GetFromJsonAsync<JsonElement>("/api/auth/profile");
        return (profile.GetProperty("accountExport").GetBoolean(), profile.GetProperty("accountErasure").GetBoolean());
    }

    [Fact]
    public async Task With_no_routes_neither_is_offered()
        => Assert.Equal((false, false), await ProfileFlagsAsync());

    [Fact]
    public async Task Routes_the_host_maps_after_Authagonals_are_offered()
        => Assert.Equal((true, true), await ProfileFlagsAsync(app =>
        {
            app.MapGet(Export, () => Results.Ok());
            app.MapPost(Erasure, () => Results.Ok());
        }));

    [Fact]
    public async Task The_wrong_method_on_the_path_does_not_count()
        => Assert.Equal((false, false), await ProfileFlagsAsync(app =>
        {
            app.MapPost(Export, () => Results.Ok());
            app.MapGet(Erasure, () => Results.Ok());
        }));

    [Fact]
    public async Task A_grouped_route_counts_and_each_is_answered_on_its_own()
        => Assert.Equal((true, false), await ProfileFlagsAsync(app =>
            app.MapGroup("/api/v1/account/").MapGet("/export/", () => Results.Ok())));

    [Fact]
    public async Task A_route_that_takes_any_method_counts()
        => Assert.Equal((false, true), await ProfileFlagsAsync(app => app.Map(Erasure, () => Results.Ok())));

    [Fact]
    public async Task A_catch_all_is_not_taken_for_either_route()
        => Assert.Equal((false, false), await ProfileFlagsAsync(app =>
        {
            app.Map("{**rest}", () => Results.Ok());
            app.MapFallbackToFile("index.html");
        }));

    [Fact]
    public async Task Configuration_forces_either_one_on_or_off()
        => Assert.Equal((true, false), await ProfileFlagsAsync(
            app => app.MapPost(Erasure, () => Results.Ok()),
            factory =>
            {
                factory.Configuration["Auth:ShowAccountExport"] = "true";
                factory.Configuration["Auth:ShowAccountErasure"] = "false";
            }));

    [Fact]
    public async Task The_boot_payload_does_not_carry_them()
    {
        await using var factory = new AuthagonalTestFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Host = new HostString("localhost");

        var payload = await scope.ServiceProvider.GetRequiredService<LoginBootPayloadBuilder>()
            .BuildAsync(context.Request, new JsonObject(), turnstileSiteKey: null, CancellationToken.None);

        Assert.DoesNotContain("account", LoginBootPayloadBuilder.InjectIntoShell("<head></head>", payload)!);
    }
}
