using System.Diagnostics.CodeAnalysis;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services.OrganizationEvents;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Authagonal.Server;

/// <summary>Registration for organisation, membership and domain events (D-2).</summary>
public static class OrganizationEventServiceCollectionExtensions
{
    /// <summary>
    /// Turn organisation events on: every write to the registered <see cref="IOrganizationStore"/> and
    /// <see cref="IOrganizationMembershipStore"/>, whatever code path makes it, is recorded durably and
    /// then handed to <typeparamref name="TSink"/>, in order, retried until it is taken.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it after <c>AddAuthagonal</c> / <c>AddAuthagonalCore</c> and after the storage provider's
    /// registration: it decorates the last registration of each organisation store, whatever its
    /// lifetime, so a store registered after this call is not captured.
    /// </para>
    /// <para>
    /// It registers the configured <see cref="OrganizationEventOptions"/> as a singleton (its presence is
    /// how other components tell events are on), <typeparamref name="TSink"/> as the scoped
    /// <see cref="IOrganizationEventSink"/>, an in-memory <see cref="IOrganizationEventStore"/> only if no
    /// provider registered one, and the <see cref="OrganizationEventDispatcher"/> hosted service. Without
    /// this call none of that is registered and the stores are left exactly as they were.
    /// </para>
    /// <para>
    /// Events are for a host whose organisation stores resolve the same data outside a request. The dispatcher
    /// resolves the stores in a background scope with no request, so stores that pick their tenant from the
    /// current request would have pending entries resolved against the wrong tenant, or none.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">Either organisation store is not registered yet, or
    /// this method was already called.</exception>
    public static IServiceCollection AddAuthagonalOrganizationEvents<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TSink>(
        this IServiceCollection services, Action<OrganizationEventOptions>? configure = null)
        where TSink : class, IOrganizationEventSink
    {
        ArgumentNullException.ThrowIfNull(services);

        if (services.Any(d => d.ServiceType == typeof(OrganizationEventOptions)))
            throw new InvalidOperationException(
                "AddAuthagonalOrganizationEvents has already been called on this service collection; call it once.");

        var orgIndex = LastIndex(services, typeof(IOrganizationStore));
        var memberIndex = LastIndex(services, typeof(IOrganizationMembershipStore));
        if (orgIndex < 0 || memberIndex < 0)
        {
            var missing = orgIndex < 0 ? nameof(IOrganizationStore) : nameof(IOrganizationMembershipStore);
            throw new InvalidOperationException(
                $"AddAuthagonalOrganizationEvents found no {missing} registration to capture. Call it after " +
                "AddAuthagonal (or AddAuthagonalCore) and after the storage provider's registration, so the " +
                "organisation stores it decorates are already registered.");
        }

        var options = new OrganizationEventOptions();
        configure?.Invoke(options);
        options.Validate();

        services.AddSingleton(options);
        services.TryAddSingleton<IOrganizationEventStore, InMemoryOrganizationEventStore>();
        services.AddSingleton(sp => new OrganizationEventRecorder(
            sp.GetRequiredService<IOrganizationEventStore>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<ILogger<OrganizationEventRecorder>>()));
        services.AddScoped<IOrganizationEventSink, TSink>();

        services[orgIndex] = Decorate<IOrganizationStore>(services[orgIndex],
            (sp, inner, owns) => new EventingOrganizationStore(inner, sp.GetRequiredService<OrganizationEventRecorder>(), owns));
        services[memberIndex] = Decorate<IOrganizationMembershipStore>(services[memberIndex],
            (sp, inner, owns) => new EventingOrganizationMembershipStore(inner, sp.GetRequiredService<OrganizationEventRecorder>(), owns));

        services.AddHostedService(sp => new OrganizationEventDispatcher(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<OrganizationEventRecorder>(),
            options,
            sp.GetService<Core.Clustering.ILeaderElection>(),
            sp.GetRequiredService<ILogger<OrganizationEventDispatcher>>()));

        return services;
    }

    private static int LastIndex(IServiceCollection services, Type serviceType)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == serviceType && !services[i].IsKeyedService) return i;
        }
        return -1;
    }

    /// <summary>
    /// The same registration, same lifetime, with the store it made wrapped. The decorator disposes the
    /// inner store exactly when the container would have: when the container made it (by type or by
    /// factory), not when the host handed it an instance.
    /// </summary>
    private static ServiceDescriptor Decorate<T>(ServiceDescriptor d, Func<IServiceProvider, T, bool, T> wrap)
        where T : class
    {
        Func<IServiceProvider, (T Inner, bool Owns)> make = d switch
        {
            { ImplementationInstance: T instance } => _ => (instance, false),
            { ImplementationFactory: { } factory } => sp => ((T)factory(sp), true),
            { ImplementationType: { } type } => sp => ((T)ActivatorUtilities.CreateInstance(sp, type), true),
            _ => throw new InvalidOperationException($"The {typeof(T).Name} registration cannot be decorated."),
        };
        return ServiceDescriptor.Describe(typeof(T), sp =>
        {
            var (inner, owns) = make(sp);
            return wrap(sp, inner, owns);
        }, d.Lifetime);
    }
}
