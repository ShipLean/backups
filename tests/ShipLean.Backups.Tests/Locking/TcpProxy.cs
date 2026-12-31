using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace ShipLean.Backups.Tests.Locking;

// Stands between a lock and the Postgres server, so that a test can do to the network what it can't ask of the server.
internal sealed class TcpProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentBag<Socket> _sockets = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly string _host;
    private readonly int _port;
    private volatile bool _silent;
    private volatile bool _holdCloses;

    private TcpProxy(string host, int port)
    {
        _host = host;
        _port = port;
        _listener.Start();
        _ = AcceptAsync();
    }

    public static TcpProxy To(string connectionString)
    {
        var server = new NpgsqlConnectionStringBuilder(connectionString);
        return new TcpProxy(server.Host!, server.Port);
    }

    // The same connection string, by way of this proxy.
    public string Through(string connectionString) => new NpgsqlConnectionStringBuilder(connectionString)
    {
        Host = IPAddress.Loopback.ToString(),
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
    }.ConnectionString;

    // Nothing more gets through either way, and every socket stays open. New connections are accepted and never answered.
    public void GoSilent() => _silent = true;

    // From now on the server is not told when a client closes its end: it still sees the session.
    public void HoldCloses() => _holdCloses = true;

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        foreach (var socket in _sockets)
        {
            socket.Dispose();
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        var stop = _stop.Token;
        while (!stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptSocketAsync(stop);
            _sockets.Add(client);
            if (!_silent)
            {
                var server = new Socket(SocketType.Stream, ProtocolType.Tcp);
                _sockets.Add(server);
                await server.ConnectAsync(_host, _port, stop);
                _ = ForwardAsync(client, server, stop);
                _ = ForwardAsync(server, client, stop);
            }
        }
    }

    private async Task ForwardAsync(Socket from, Socket to, CancellationToken stop)
    {
        var buffer = new byte[8192];
        int read;
        while ((read = await from.ReceiveAsync(buffer, stop)) > 0)
        {
            if (_silent)
            {
                return;
            }

            await to.SendAsync(buffer.AsMemory(0, read), stop);
        }

        if (!_silent && !_holdCloses)
        {
            to.Shutdown(SocketShutdown.Send);
        }
    }
}
