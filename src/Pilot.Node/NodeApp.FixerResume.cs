using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>
    /// Gives a PrReviews what its fixer resume once needs (pilot #1309): the session ledger, which says whether a fixer ended on its own or was
    /// stopped, and the resume hook. Set here, beside the hook, so NodeApp.Services.cs keeps one statement per line. The node's StartGate too
    /// (pilot #1439): its outage says whether the account limit is open, so no reviewer or fixer starts on it and a paused fixer is read as paused.
    /// </summary>
    private static PrReviews WithFixerResume(PrReviews reviews, IServiceProvider services)
    {
        reviews.Ledger = services.GetRequiredService<SessionLedger>();
        reviews.Gate = services.GetRequiredService<StartGate>();
        reviews.ResumeFixer = (id, text, ct) => ResumeFixerAsync(services, id, text, ct);
        // The same say tells a PR's authoring session that holds its branch what the review asks (pilot #684).
        reviews.TellSession = reviews.ResumeFixer;
        return reviews;
    }

    /// <summary>
    /// Says a text to a PR fixer's session through the node's own say path (SessionMessenger, never a bare resume); null when delivered, else why not.
    /// Never to a session wound down, as LegWatch.SayAsync: it is to be gone, not woken.
    /// </summary>
    private static async Task<string?> ResumeFixerAsync(IServiceProvider services, string id, string text, CancellationToken cancellationToken)
    {
        if (WindDown.Is(services.GetRequiredService<NodeState>(), services.GetRequiredService<SessionLedger>(), id))
        {
            return $"session {id} is wound down, so it is not woken";
        }
        var said = await services.GetRequiredService<SessionMessenger>().SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(id), Args = [text], Who = LegWatch.Who }, cancellationToken);
        return said.Ok ? null : said.Error ?? "no reason given";
    }
}
