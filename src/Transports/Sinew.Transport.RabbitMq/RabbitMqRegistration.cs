using System;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Sinew.Messaging;

namespace Sinew.Transport.RabbitMq;

/// <summary>Registers the RabbitMQ transport with the messaging builder.</summary>
public static class RabbitMqRegistration
{
    /// <summary>
    /// Sends outbox rows through RabbitMQ using an AMQP URI such as <c>amqps://user:password@host:5671/vhost</c>. The URI carries the
    /// credentials, so keep it in a secret store. For other settings (TLS options, SASL, several endpoints), use the overload that takes a connection factory.
    /// Resolve <see cref="RabbitMqTransport"/> to subscribe.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="uri">The AMQP URI.</param>
    /// <param name="configure">Changes the adapter options, or <see langword="null"/> for the defaults.</param>
    /// <param name="name">The transport name. Defaults to <c>rabbitmq</c>.</param>
    /// <returns>The same builder.</returns>
    public static SinewMessagingBuilder UseRabbitMq(
        this SinewMessagingBuilder builder, Uri uri, Action<RabbitMqOptions>? configure = null, string name = "rabbitmq")
    {
        ArgumentNullException.ThrowIfNull(uri);
        return builder.UseRabbitMq(_ => new ConnectionFactory { Uri = uri }, configure, name);
    }

    /// <summary>
    /// Sends outbox rows through RabbitMQ with a connection factory you create. The transport relies on automatic connection recovery and topology
    /// recovery, which the factory has on by default; do not turn them off.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="factory">Creates the factory from the service provider.</param>
    /// <param name="configure">Changes the adapter options, or <see langword="null"/> for the defaults.</param>
    /// <param name="name">The transport name. Defaults to <c>rabbitmq</c>.</param>
    /// <returns>The same builder.</returns>
    public static SinewMessagingBuilder UseRabbitMq(
        this SinewMessagingBuilder builder,
        Func<IServiceProvider, ConnectionFactory> factory,
        Action<RabbitMqOptions>? configure = null,
        string name = "rabbitmq")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        builder.Services.AddSingleton(sp =>
        {
            var options = new RabbitMqOptions();
            configure?.Invoke(options);
            var connectionFactory = factory(sp);
            if (!connectionFactory.AutomaticRecoveryEnabled || !connectionFactory.TopologyRecoveryEnabled)
            {
                throw new InvalidOperationException(
                    "The RabbitMQ transport needs AutomaticRecoveryEnabled and TopologyRecoveryEnabled on the connection factory: without them a dropped connection ends every consumer.");
            }

            return new RabbitMqTransport(
                name,
                connectionFactory,
                options,
                sp.GetService<TimeProvider>(),
                sp.GetService<IMeterFactory>(),
                sp.GetService<ILogger<RabbitMqTransport>>());
        });
        builder.Services.AddSingleton<ITransport>(static sp => sp.GetRequiredService<RabbitMqTransport>());
        return builder;
    }
}
