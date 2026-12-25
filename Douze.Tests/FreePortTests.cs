using System.Net;
using Xunit;

namespace Douze.Tests;

public class FreePortTests
{
    [Fact]
    public void AnotherPortIsUsedWhenTheProbedOneIsTaken()
    {
        var ports = new List<int>();
        HttpListener? other = null;

        try
        {
            using var listener = FreePort.Listen(port =>
            {
                ports.Add(port);

                // Another test takes the port between the probe and the start.
                other ??= Start(port);
                return Start(port);
            });

            Assert.True(listener.IsListening);
            Assert.True(ports.Count > 1);
            Assert.Equal($"http://localhost:{ports[^1]}/", Assert.Single(listener.Prefixes));
        }
        finally
        {
            other?.Close();
        }

        static HttpListener Start(int port)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            return listener;
        }
    }

    [Fact]
    public void AServerThatNeverStartsFails()
    {
        Assert.Throws<DouzeException>(() => FreePort.Listen<object>(_ => throw new DouzeException("cannot listen")));
    }
}
