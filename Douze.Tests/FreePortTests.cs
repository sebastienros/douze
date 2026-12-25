using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Douze.Tests;

public class FreePortTests
{
    [Fact]
    public void AnotherPortIsUsedWhenTheProbedOneIsTaken()
    {
        var ports = new List<int>();
        TcpListener? other = null;

        try
        {
            using var listener = FreePort.Listen(port =>
            {
                ports.Add(port);

                if (other == null)
                {
                    // Takes the port between the probe and the start.
                    other = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                    other.Start();
                }

                var listener = new HttpListener();
                listener.Prefixes.Add($"http://localhost:{port}/");
                listener.Start();
                return listener;
            });

            Assert.True(listener.IsListening);
            Assert.True(ports.Count > 1);
            Assert.Equal($"http://localhost:{ports[^1]}/", Assert.Single(listener.Prefixes));
        }
        finally
        {
            other?.Dispose();
        }
    }

    [Fact]
    public void AServerThatNeverStartsFails()
    {
        Assert.Throws<DouzeException>(() => FreePort.Listen<object>(_ => throw new DouzeException("cannot listen")));
    }
}
