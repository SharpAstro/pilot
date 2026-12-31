using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>The tickets of remote commands, which keep one that was held back on the way from being carried out later, and how much a device may ask for.</summary>
public sealed class RemoteTicketsTests
{
    private readonly RemoteTime _time = new(new DateTimeOffset(2026, 12, 31, 14, 20, 0, TimeSpan.Zero));

    [Fact]
    public void ATicketIsGoodOnce()
    {
        var tickets = new RemoteTickets(_time);
        var ticket = tickets.Give();

        tickets.Take(ticket).ShouldBeTrue();
        tickets.Take(ticket).ShouldBeFalse();
        tickets.Take(null).ShouldBeFalse();
        tickets.Take("made up").ShouldBeFalse();
    }

    [Fact]
    public void TheOneThatIsUsedEndsThoseBeforeIt()
    {
        var tickets = new RemoteTickets(_time);
        var (first, second, third) = (tickets.Give(), tickets.Give(), tickets.Give());

        tickets.Take(second).ShouldBeTrue();
        tickets.Take(first).ShouldBeFalse();
        tickets.Take(third).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ItIsGoodForTwoMinutesAsleepOrAwake(bool asleep)
    {
        var tickets = new RemoteTickets(_time);
        void Wait(TimeSpan time)
        {
            if (asleep)
            {
                _time.Sleep(time);
            }
            else
            {
                _time.Pass(time);
            }
        }

        var inTime = tickets.Give();
        Wait(RemoteTickets.GoodFor);
        tickets.Take(inTime).ShouldBeTrue();

        var late = tickets.Give();
        Wait(RemoteTickets.GoodFor + TimeSpan.FromSeconds(1));
        tickets.Take(late).ShouldBeFalse();
    }

    [Fact]
    public void SettingTheClockBackKeepsNoTicketGood()
    {
        var tickets = new RemoteTickets(_time);
        var ticket = tickets.Give();
        _time.Pass(RemoteTickets.GoodFor + TimeSpan.FromSeconds(1));
        _time.SetBack(TimeSpan.FromMinutes(2));

        tickets.Take(ticket).ShouldBeFalse();

        var other = tickets.Give();
        _time.SetBack(TimeSpan.FromSeconds(1));
        tickets.Take(other).ShouldBeFalse();
    }

    [Fact]
    public void ADeviceMayAskForSoMuchAtOnceAndThenForOneMoreNowAndThen()
    {
        var pace = new RemotePace(3, TimeSpan.FromSeconds(10), _time);

        Enumerable.Range(0, 4).Select(_ => pace.Take()).ShouldBe([true, true, true, false]);
        _time.Pass(TimeSpan.FromSeconds(9));
        pace.Take().ShouldBeFalse();
        _time.Pass(TimeSpan.FromSeconds(1));
        pace.Take().ShouldBeTrue();
        pace.Take().ShouldBeFalse();

        // It saves up no more than at the start.
        _time.Pass(TimeSpan.FromHours(1));
        Enumerable.Range(0, 4).Select(_ => pace.Take()).ShouldBe([true, true, true, false]);
    }
}
