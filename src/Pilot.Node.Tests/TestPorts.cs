using System.Net;
using System.Net.Sockets;

namespace Pilot.Node.Tests;

/// <summary>
/// Ports for what a test starts by number, as a node's LAN port. One that is asked of the system and given back can be anybody's a moment later: it gives the same ones to every outgoing connection and to every
/// test beside this one (#639, #2289). These are from below that range, and each run of the tests has a block of its own.
/// </summary>
internal sealed class TestPorts : IDisposable
{
    // Linux gives out ports from 32768 on, Windows and macOS from 49152 on.
    private const int Lowest = 20_000;
    private const int Blocks = 30;

    /// <summary>How many ports a block has. Its first one is given to nobody.</summary>
    internal const int InBlock = 400;

    private static readonly TestPorts OfThisRun = new();

    // Whoever has a block listens on its first port for as long as it runs, so another run takes another block.
    private readonly TcpListener _own;
    private readonly int _first;
    private int _given;

    public TestPorts()
    {
        for (var block = 0; block < Blocks; block++)
        {
            if (Listen(Lowest + block * InBlock) is { } own)
            {
                (_own, _first) = (own, Lowest + block * InBlock);
                return;
            }
        }
        throw new InvalidOperationException($"every block of ports from {Lowest} on is taken: {Blocks} runs of the tests go on, or something listens there");
    }

    /// <summary>A port on loopback that nobody listens on, and that no test beside this one is given.</summary>
    public static int Free() => OfThisRun.Next();

    /// <summary>The next one of this block. It begins anew after the last, long after the test that had the first is over.</summary>
    internal int Next()
    {
        for (var tries = 1; tries < InBlock; tries++)
        {
            var port = _first + 1 + (int)((uint)(Interlocked.Increment(ref _given) - 1) % (InBlock - 1));
            if (Listen(port) is { } probe)
            {
                probe.Dispose();
                return port;
            }
        }
        throw new InvalidOperationException($"something listens on every port from {_first + 1} to {_first + InBlock - 1}");
    }

    // Null when somebody has it.
    private static TcpListener? Listen(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return listener;
        }
        catch (SocketException)
        {
            listener.Dispose();
            return null;
        }
    }

    public void Dispose() => _own.Dispose();
}
