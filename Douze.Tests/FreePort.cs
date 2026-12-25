using System.Net;
using System.Net.Sockets;

namespace Douze.Tests;

/// <summary>
/// Starts the servers of the tests on free ports of the loopback. <see cref="HttpListener"/> cannot listen on port 0, so a
/// port is probed, released, then listened on: anything that needs a port must go through this class, which does it for
/// one server at a time, so that tests running in parallel never get the same port.
/// </summary>
internal static class FreePort
{
    private const int MaxAttempts = 20;

    private static readonly Lock _lock = new();

    /// <summary>
    /// Returns what <paramref name="start"/> started on the port it is given. It is called again with another port when it
    /// cannot listen: another process, or an outgoing connection, can still take the port between the probe and the start.
    /// </summary>
    public static T Listen<T>(Func<int, T> start)
    {
        lock (_lock)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return start(Probe());
                }
                catch (Exception e) when (e is HttpListenerException or DouzeException && attempt < MaxAttempts)
                {
                }
            }
        }
    }

    /// <summary>
    /// Starts a listener on <paramref name="url"/>, the root of a free port of <c>localhost</c>.
    /// </summary>
    public static HttpListener StartHttpListener(out string url)
    {
        (var listener, url) = Listen(static port =>
        {
            // A listener that failed to start is closed: each attempt needs its own.
            var url = $"http://localhost:{port}/";
            var listener = new HttpListener();
            listener.Prefixes.Add(url);
            listener.Start();
            return (listener, url);
        });

        return listener;
    }

    private static int Probe()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
