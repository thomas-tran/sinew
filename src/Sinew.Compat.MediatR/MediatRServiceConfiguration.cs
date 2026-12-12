using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sinew;

namespace MediatR;

/// <summary>The settings of <c>UseMediatRCompatibility</c>.</summary>
public sealed class MediatRServiceConfiguration
{
    private readonly List<ServiceDescriptor> _behaviors = [];
    private Type _notificationPublisherType = typeof(ForeachAwaitPublisher);
    private PublishStrategy? _publishStrategy;

    /// <summary>
    /// Accepted so that code that sets it compiles. It has no effect: handlers are registered by the generated module,
    /// as scoped services resolved from the caller's scope.
    /// </summary>
    public ServiceLifetime Lifetime { get; set; } = ServiceLifetime.Transient;

    /// <summary>
    /// How handlers of a notification run: <see cref="ForeachAwaitPublisher"/> (sequential, the default) or
    /// <see cref="TaskWhenAllPublisher"/> (concurrent). Maps onto the default publish strategy of Sinew, which a
    /// <c>[PublishStrategy]</c> attribute on a notification still overrides. Leaving it unset keeps whatever the Sinew options say.
    /// </summary>
    /// <exception cref="ArgumentException">The type is neither of the two publishers; custom publishers are not supported.</exception>
    public Type NotificationPublisherType
    {
        get => _notificationPublisherType;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _publishStrategy = value == typeof(ForeachAwaitPublisher) ? PublishStrategy.Sequential
                : value == typeof(TaskWhenAllPublisher) ? PublishStrategy.Parallel
                : throw new ArgumentException(
                    $"{value} is not supported. Use typeof(ForeachAwaitPublisher) or typeof(TaskWhenAllPublisher); a custom INotificationPublisher cannot be honoured. Choose the strategy per notification with [PublishStrategy] instead.",
                    nameof(value));
            _notificationPublisherType = value;
        }
    }

    /// <summary>The strategy the configuration asked for, or <see langword="null"/> when it never set a publisher.</summary>
    internal PublishStrategy? RequestedPublishStrategy => _publishStrategy;

    /// <summary>
    /// Registers an open generic behavior such as <c>typeof(LoggingBehavior&lt;,&gt;)</c>. Behaviors run in the order they are
    /// registered, the first one outermost. A request that does not satisfy the behavior's generic constraints skips it.
    /// </summary>
    /// <param name="openBehaviorType">An open generic type that implements <see cref="IPipelineBehavior{TRequest, TResponse}"/>.</param>
    /// <param name="serviceLifetime">The lifetime of the behavior.</param>
    /// <returns>The same configuration.</returns>
    /// <exception cref="ArgumentException"><paramref name="openBehaviorType"/> is not an open generic pipeline behavior.</exception>
    public MediatRServiceConfiguration AddOpenBehavior(Type openBehaviorType, ServiceLifetime serviceLifetime = ServiceLifetime.Transient)
    {
        ArgumentNullException.ThrowIfNull(openBehaviorType);
        if (!openBehaviorType.IsGenericTypeDefinition)
        {
            throw new ArgumentException(
                $"{openBehaviorType} is not an open generic type. Pass typeof(MyBehavior<,>); use AddBehavior for a behavior of one request type.",
                nameof(openBehaviorType));
        }

        if (!openBehaviorType.GetInterfaces().Any(IsPipelineBehavior))
        {
            throw new ArgumentException(
                $"{openBehaviorType} does not implement IPipelineBehavior<TRequest, TResponse>, so it cannot be registered as a behavior.",
                nameof(openBehaviorType));
        }

        _behaviors.Add(new ServiceDescriptor(typeof(IPipelineBehavior<,>), openBehaviorType, serviceLifetime));
        return this;
    }

    /// <summary>Registers a behavior for the request and response types of <paramref name="serviceType"/>.</summary>
    /// <param name="serviceType">A closed <see cref="IPipelineBehavior{TRequest, TResponse}"/>.</param>
    /// <param name="implementationType">The behavior class.</param>
    /// <param name="serviceLifetime">The lifetime of the behavior.</param>
    /// <returns>The same configuration.</returns>
    /// <exception cref="ArgumentException"><paramref name="serviceType"/> is not a pipeline behavior, or <paramref name="implementationType"/> is not a class that implements it.</exception>
    public MediatRServiceConfiguration AddBehavior(Type serviceType, Type implementationType, ServiceLifetime serviceLifetime = ServiceLifetime.Transient)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        ArgumentNullException.ThrowIfNull(implementationType);
        if (!IsPipelineBehavior(serviceType))
        {
            throw new ArgumentException($"{serviceType} is not a closed IPipelineBehavior<TRequest, TResponse>.", nameof(serviceType));
        }

        if (implementationType.IsAbstract || !Implements(serviceType, implementationType))
        {
            throw new ArgumentException(
                $"{implementationType} is not a class that implements {serviceType}, so the container could not create it as that behavior.",
                nameof(implementationType));
        }

        _behaviors.Add(new ServiceDescriptor(serviceType, implementationType, serviceLifetime));
        return this;
    }

    /// <summary>Registers a behavior for the request and response types of <typeparamref name="TServiceType"/>.</summary>
    /// <typeparam name="TServiceType">A closed <see cref="IPipelineBehavior{TRequest, TResponse}"/>.</typeparam>
    /// <typeparam name="TImplementationType">The behavior class.</typeparam>
    /// <param name="serviceLifetime">The lifetime of the behavior.</param>
    /// <returns>The same configuration.</returns>
    public MediatRServiceConfiguration AddBehavior<TServiceType, TImplementationType>(ServiceLifetime serviceLifetime = ServiceLifetime.Transient) =>
        AddBehavior(typeof(TServiceType), typeof(TImplementationType), serviceLifetime);

    /// <summary>Registers a behavior class for every <see cref="IPipelineBehavior{TRequest, TResponse}"/> it implements.</summary>
    /// <typeparam name="TImplementationType">The behavior class.</typeparam>
    /// <param name="serviceLifetime">The lifetime of the behavior.</param>
    /// <returns>The same configuration.</returns>
    /// <exception cref="ArgumentException"><typeparamref name="TImplementationType"/> implements no pipeline behavior.</exception>
    public MediatRServiceConfiguration AddBehavior<TImplementationType>(ServiceLifetime serviceLifetime = ServiceLifetime.Transient)
    {
        var services = typeof(TImplementationType).GetInterfaces().Where(IsPipelineBehavior).ToArray();
        if (services.Length == 0)
        {
            throw new ArgumentException(
                $"{typeof(TImplementationType)} does not implement IPipelineBehavior<TRequest, TResponse>, so it cannot be registered as a behavior.");
        }

        foreach (var service in services)
        {
            AddBehavior(service, typeof(TImplementationType), serviceLifetime);
        }

        return this;
    }

    // TryAddEnumerable, as MediatR does: registering the same behavior twice, for example from two UseMediatRCompatibility calls, runs it once.
    internal void Register(IServiceCollection services)
    {
        foreach (var behavior in _behaviors)
        {
            services.TryAddEnumerable(behavior);
        }
    }

    private static bool Implements(Type serviceType, Type implementationType) =>
        serviceType.IsGenericTypeDefinition
            ? implementationType.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == serviceType)
            : serviceType.IsAssignableFrom(implementationType);

    private static bool IsPipelineBehavior(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IPipelineBehavior<,>);
}
