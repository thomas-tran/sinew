using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>
/// A TCP forwarder between the Azure SDK and Azurite that can cut the network. While it is down it closes every connection, open or new,
/// so the SDK fails the way it does when a storage endpoint becomes unreachable. Nothing of Azurite or the transport is faked.
/// </summary>
internal sealed partial class OutageProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly List<TcpClient> _open = [];
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly Task _accepting;
    private volatile bool _down;
    private int _refused;

    public OutageProxy(string azuriteConnectionString)
    {
        var endpoint = QueueEndpoint().Match(azuriteConnectionString);
        if (!endpoint.Success)
        {
            throw new InvalidOperationException("The Azurite connection string has no http QueueEndpoint.");
        }

        _targetHost = endpoint.Groups["host"].Value;
        _targetPort = int.Parse(endpoint.Groups["port"].Value, System.Globalization.CultureInfo.InvariantCulture);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        ConnectionString = QueueEndpoint().Replace(azuriteConnectionString, $"QueueEndpoint=http://127.0.0.1:{port}/");
        _accepting = AcceptAsync();
    }

    /// <summary>The Azurite connection string with its queue endpoint pointing at this proxy.</summary>
    public string ConnectionString { get; }

    /// <summary>How many connections the proxy closed because it was down.</summary>
    public int Refused => Volatile.Read(ref _refused);

    /// <summary>Cuts the network: open connections are closed and every new one is closed as it arrives.</summary>
    public void Down()
    {
        _down = true;
        lock (_gate)
        {
            foreach (var client in _open)
            {
                client.Dispose();
            }

            _open.Clear();
        }
    }

    /// <summary>Restores the network.</summary>
    public void Up() => _down = false;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        Down();
        try
        {
            await _accepting;
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            if (_down)
            {
                Interlocked.Increment(ref _refused);
                client.Dispose();
                continue;
            }

            _ = ForwardAsync(client);
        }
    }

    private async Task ForwardAsync(TcpClient client)
    {
        using var upstream = new TcpClient();
        try
        {
            await upstream.ConnectAsync(_targetHost, _targetPort, _stop.Token);
            lock (_gate)
            {
                _open.Add(client);
                _open.Add(upstream);
            }

            using var clientStream = client.GetStream();
            using var upstreamStream = upstream.GetStream();
            await Task.WhenAny(clientStream.CopyToAsync(upstreamStream, _stop.Token), upstreamStream.CopyToAsync(clientStream, _stop.Token));
        }
#pragma warning disable CA1031 // A connection that Down() closed, or that Azurite closed, ends here. The SDK sees the close; nothing else needs to.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        finally
        {
            client.Dispose();
        }
    }

    [GeneratedRegex(@"QueueEndpoint=http://(?<host>[^:/;]+):(?<port>\d+)/")]
    private static partial Regex QueueEndpoint();
}
