using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// RA-941: the object a shared test app's <typeparamref name="T"/> calls go
/// to. A test class that builds one <see cref="Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory{TEntryPoint}"/>
/// per class (instead of one per test) registers <typeparamref name="T"/> with
/// <see cref="SwappableServiceExtensions.AddSwappable{T}"/>, then each test sets
/// <see cref="Override"/> to its own substitute or fake, as it used to pass one
/// to its own app. With no override, calls go to <see cref="Default"/>: the
/// app's own registration.
/// </summary>
public sealed class ServiceSlot<T>
    where T : class
{
    private Lazy<T>? _default;

    /// <summary>The object calls go to; null sends them to <see cref="Default"/>.</summary>
    public T? Override { get; set; }

    /// <summary>
    /// The app's own <typeparamref name="T"/>, created once on first use (or
    /// null if the app registers none). Only available once the app's
    /// container has resolved <typeparamref name="T"/>.
    /// </summary>
    public T? Default => _default?.Value;

    internal T Current =>
        Override
        ?? Default
        ?? throw new InvalidOperationException(
            $"No {typeof(T).Name} is set for this test and the app registers none."
        );

    internal void SetDefault(Lazy<T>? value) => _default = value;
}

public static class SwappableServiceExtensions
{
    /// <summary>
    /// Replaces the registration of <typeparamref name="T"/> (an interface)
    /// with a singleton proxy that forwards every call to
    /// <paramref name="slot"/>'s current object. The app's own registration
    /// (or <paramref name="createDefault"/>) becomes the slot's default,
    /// created once; <paramref name="decorateDefault"/> wraps it, for example
    /// to track it.
    /// Whatever the original lifetime, the default becomes one lazy singleton
    /// resolved from the root provider: a transient or scoped registration is
    /// then shared by every caller for the app's lifetime (a scoped one's
    /// dependencies come from the root, not the request scope). Swap only
    /// services that tolerate that, or that every test overrides.
    /// </summary>
    public static IServiceCollection AddSwappable<T>(
        this IServiceCollection services,
        ServiceSlot<T> slot,
        Func<IServiceProvider, T>? createDefault = null,
        Func<T, T>? decorateDefault = null
    )
        where T : class
    {
        var original = services.LastOrDefault(d =>
            d.ServiceType == typeof(T) && !d.IsKeyedService
        );
        createDefault ??= original is null ? null : sp => (T)CreateFrom(original, sp);
        services.RemoveAll<T>();
        services.AddSingleton(sp =>
        {
            slot.SetDefault(
                createDefault is null
                    ? null
                    : new Lazy<T>(() =>
                    {
                        var instance = createDefault(sp);
                        return decorateDefault is null ? instance : decorateDefault(instance);
                    })
            );
            return SwappableProxy<T>.Create(slot);
        });
        return services;
    }

    private static object CreateFrom(ServiceDescriptor descriptor, IServiceProvider sp) =>
        descriptor.ImplementationInstance
        ?? descriptor.ImplementationFactory?.Invoke(sp)
        ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!);
}

/// <summary>Forwards every interface call to a <see cref="ServiceSlot{T}"/>'s current object.</summary>
public class SwappableProxy<T> : DispatchProxy
    where T : class
{
    private ServiceSlot<T> _slot = null!;

    internal static T Create(ServiceSlot<T> slot)
    {
        var proxy = Create<T, SwappableProxy<T>>();
        ((SwappableProxy<T>)(object)proxy)._slot = slot;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        try
        {
            return targetMethod!.Invoke(_slot.Current, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
