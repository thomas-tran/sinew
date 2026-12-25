using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Transport.AzureEventHubs.Tests.Emulator;

/// <summary>Passes TCP connections on to the emulator until the test cuts them. New connections are accepted again after a cut.</summary>
internal sealed partial class CuttableProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Uri _target;
    private readonly Lock _gate = new();
    private readonly List<TcpClient> _open = [];
    private readonly Task _accepting;

    public CuttableProxy(string emulatorConnectionString)
    {
        _target = new Uri(Endpoint().Match(emulatorConnectionString).Groups[1].Value);
        _listener.Start();
        ConnectionString = Endpoint().Replace(emulatorConnectionString, $"Endpoint=sb://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
        _accepting = AcceptAsync();
    }

    /// <summary>The connection string of the emulator, through this proxy.</summary>
    public string ConnectionString { get; }

    /// <summary>Closes every open connection.</summary>
    /// <returns>How many there were.</returns>
    public int Cut()
    {
        TcpClient[] open;
        lock (_gate)
        {
            open = [.. _open];
            _open.Clear();
        }

        foreach (var client in open)
        {
            client.Dispose();
        }

        return open.Length / 2;
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Dispose();
        await _accepting;
        Cut();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                var server = new TcpClient();
                await server.ConnectAsync(_target.Host, _target.Port);
                lock (_gate)
                {
                    _open.AddRange([client, server]);
                }

                _ = CopyAsync(client, server);
                _ = CopyAsync(server, client);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // The proxy was disposed.
        }
    }

    private static async Task CopyAsync(TcpClient from, TcpClient to)
    {
        try
        {
            await from.GetStream().CopyToAsync(to.GetStream());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The connection was cut.
        }

        from.Dispose();
        to.Dispose();
    }

    [GeneratedRegex("Endpoint=([^;]+)")]
    private static partial Regex Endpoint();
}
