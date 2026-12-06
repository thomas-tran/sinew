using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MediatR;

namespace Sinew;

/// <summary>Registers the MediatR-shaped services on Sinew.</summary>
public static class MediatRCompatibilityExtensions
{
    /// <summary>
    /// Makes <see cref="IMediator"/>, <see cref="ISender"/> and <see cref="IPublisher"/> available and applies the
    /// MediatR configuration. Replaces <c>services.AddMediatR(...)</c>; call it inside <c>AddSinew(o =&gt; ...)</c>.
    /// </summary>
    /// <param name="options">The options passed to <c>AddSinew</c>.</param>
    /// <param name="configure">The MediatR configuration, for example the behaviors in the order they should run.</param>
    /// <returns>The same options.</returns>
    public static SinewOptions UseMediatRCompatibility(this SinewOptions options, Action<MediatRServiceConfiguration>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var configuration = new MediatRServiceConfiguration();
        configure?.Invoke(configuration);

        if (configuration.RequestedPublishStrategy is { } strategy)
        {
            options.DefaultPublishStrategy = strategy;
        }

        options.ConfigureServices(services =>
        {
            services.TryAddScoped<IMediator, Mediator>();
            services.TryAddScoped<ISender>(provider => provider.GetRequiredService<IMediator>());
            services.TryAddScoped<IPublisher>(provider => provider.GetRequiredService<IMediator>());
            configuration.Register(services);
        });
        return options;
    }
}
