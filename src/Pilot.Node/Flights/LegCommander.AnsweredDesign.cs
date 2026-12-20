using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class LegCommander
{
    // The flights whose answered design question is sending a leg round now: that go-around may take a done leg, as the answer is the person's word.
    private readonly ConcurrentDictionary<string, byte> _answeredDesign = new(StringComparer.Ordinal);

    /// <summary>
    /// A PR review's design question on a flight's PR, answered: the flight's last leg goes round with <paramref name="why"/> (the
    /// question and its answer), even when it is done. It is the go-around command itself, so the cap on rounds, the held loop and
    /// the taking back of an armed merge all hold. Null when it went round; else why not.
    /// </summary>
    public async Task<string?> AnsweredDesignAsync(string code, string why, string? who, string? personsWord, CancellationToken cancellationToken)
    {
        if (state.Legs(code).OrderBy(l => l.Order).LastOrDefault() is not { } last)
        {
            return $"{code} has no leg to send round";
        }
        _answeredDesign[code] = 0;
        try
        {
            var result = await RunAsync(new CommandRequest
            {
                Verb = Verbs.GoAround,
                Target = Verbs.LegTarget(code, last.Name),
                Args = [why],
                Who = who is { Length: > 0 } ? who : "node",
                PersonsWord = personsWord,
            }, cancellationToken).ToEndAsync(cancellationToken);
            return result.Error;
        }
        finally
        {
            _answeredDesign.TryRemove(code, out _);
        }
    }
}
