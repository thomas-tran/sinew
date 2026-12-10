using System;
using System.Threading.Tasks;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;

[assembly: AssemblyFixture(typeof(Sinew.Transport.RabbitMq.Tests.RabbitMqFixture))]

namespace Sinew.Transport.RabbitMq.Tests;

/// <summary>
/// One RabbitMQ broker for the whole test assembly. The image tag is pinned so a new upstream release cannot change test results. Needs a
/// running Docker daemon; run without these tests using <c>--filter-not-trait "Category=Integration"</c>.
/// </summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    /// <summary>The pinned image.</summary>
    public const string Image = "rabbitmq:4.1.8";

    // Built inside InitializeAsync, not in a field initializer: Build() already asks Docker for its endpoint, and where Docker cannot be
    // reached it throws. In a field initializer that throw would fail every test of the assembly, including the ones that need no container.
    private RabbitMqContainer? _container;
    private Exception? _startFailure;

    /// <summary>The AMQP URI of the broker.</summary>
    public Uri Uri => _startFailure is null
        ? new Uri(_container!.GetConnectionString())
        : throw new InvalidOperationException("The RabbitMQ container did not start, so this integration test cannot run. Start Docker, or run without these tests using --filter-not-trait \"Category=Integration\".", _startFailure);

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new RabbitMqBuilder(Image).Build();
            await _container.StartAsync();
        }
        catch (Exception e)
        {
            _startFailure = e;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>A queue name no other test uses, so tests share the broker without sharing state.</summary>
    /// <returns>A fresh queue name.</returns>
    public static string NewQueueName() => "t-" + Guid.NewGuid().ToString("N");

    /// <summary>Options with short retry steps, so retry cases finish in seconds.</summary>
    /// <param name="configure">Changes the options further.</param>
    /// <returns>The options.</returns>
    public static RabbitMqOptions FastOptions(Action<RabbitMqOptions>? configure = null)
    {
        var options = new RabbitMqOptions { HandlerFailureDelay = TimeSpan.FromMilliseconds(200) };
        options.RetryDelays.Clear();
        options.RetryDelays.Add(TimeSpan.FromSeconds(1));
        options.RetryDelays.Add(TimeSpan.FromSeconds(2));
        options.RetryDelays.Add(TimeSpan.FromSeconds(5));
        configure?.Invoke(options);
        return options;
    }

    /// <summary>A connection factory for the broker, with automatic recovery on.</summary>
    /// <returns>The factory.</returns>
    public ConnectionFactory Factory() => new() { Uri = Uri };

    /// <summary>Opens a plain channel next to the transport, to inspect and write raw messages.</summary>
    /// <returns>The connection and the channel; dispose the connection to close both.</returns>
    public async Task<(IConnection Connection, IChannel Channel)> OpenRawAsync()
    {
        var connection = await Factory().CreateConnectionAsync();
        return (connection, await connection.CreateChannelAsync());
    }
}
