using System.Security.Cryptography;

namespace Pilot.Node.Remote;

/// <summary>
/// The tickets that a device needs for its commands. The relay cannot read or change what it passes on, but it could hold a command back and deliver it when it is not meant any more. So the node puts a
/// ticket into each of its answers, and a command has to bring one that is still good: given out within the last two minutes, and not used yet. The one that is used ends those given out before it, so a
/// command that was held back does not come through after a later one.
/// <para>Only this machine's clock counts, and the time that it was asleep as well. A device whose ticket is too old is told so with a new one, and asks again.</para>
/// </summary>
internal sealed class RemoteTickets(TimeProvider time)
{
    /// <summary>How long one is good.</summary>
    public static readonly TimeSpan GoodFor = TimeSpan.FromMinutes(2);

    /// <summary>What a device is told that brings none that is good. Its next try has a new one, so it may ask again by itself.</summary>
    public const string TooLate = "it came too late, or for the second time: ask again";

    private const int Most = 64;

    private readonly Lock _gate = new();
    private readonly List<(string Ticket, DateTimeOffset At, long Ticks)> _given = [];

    /// <summary>A new one.</summary>
    public string Give()
    {
        var ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        lock (_gate)
        {
            if (_given.Count == Most)
            {
                _given.RemoveAt(0);
            }
            _given.Add((ticket, time.GetUtcNow(), time.GetTimestamp()));
        }
        return ticket;
    }

    /// <summary>Whether <paramref name="ticket"/> is good. It is used up by that, and those given out before it are too.</summary>
    public bool Take(string? ticket)
    {
        lock (_gate)
        {
            var at = _given.FindIndex(given => given.Ticket == ticket);
            if (at < 0)
            {
                return false;
            }
            var (_, since, ticks) = _given[at];
            _given.RemoveRange(0, at + 1);
            // Two clocks: the one of the day, which goes on while the machine is asleep, and one that nobody can set back.
            var age = time.GetUtcNow() - since;
            return age >= TimeSpan.Zero && age <= GoodFor && time.GetElapsedTime(ticks) <= GoodFor;
        }
    }
}

/// <summary>How much a device may ask for: <paramref name="atOnce"/>, and from then on one more for each <paramref name="every"/>.</summary>
internal sealed class RemotePace(int atOnce, TimeSpan every, TimeProvider time)
{
    private readonly Lock _gate = new();
    private double _left = atOnce;
    private long _at = time.GetTimestamp();

    /// <summary>Whether it may ask for one more now.</summary>
    public bool Take()
    {
        lock (_gate)
        {
            var now = time.GetTimestamp();
            _left = Math.Min(atOnce, _left + time.GetElapsedTime(_at, now) / every);
            _at = now;
            if (_left < 1)
            {
                return false;
            }
            _left--;
            return true;
        }
    }
}
