using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>The node's own press of the cards its rules decide (<see cref="NodePress"/>, pilot #1269).</summary>
    private static void AddNodePress(WebApplicationBuilder builder, LogWriter logWriter)
    {
        // What follows a Trust press on an untrusted card: the starts it blocked, or the watchtower's restart.
        builder.Services.AddSingleton(services => new TrustFollowUp(services.GetRequiredService<LegCommander>(),
            (command, cancellationToken) => services.GetRequiredService<NodeCommands>().RunAsync(command, cancellationToken),
            folder => services.GetRequiredService<NodeSetup>().Trusted(folder)));
        builder.Services.AddSingleton(services =>
        {
            var press = new NodePress(services.GetRequiredService<NodeState>(),
                (command, cancellationToken) => services.GetRequiredService<NodeCommands>().RunAsync(command, cancellationToken), services.GetRequiredService<TimeProvider>())
            {
                Trust = services.GetRequiredService<TrustFollowUp>(),
                Repeated = new RepeatDetector(services.GetRequiredService<NodeState>(), services.GetRequiredService<FailureLedger>(), services.GetRequiredService<TimeProvider>()).IsSecondOccurrence,
                Held = () => services.GetRequiredService<RebootHold>().Stands,
                MayEndStray = key => services.GetService<StraySweep>()?.NodeMayEnd(key) == true,
                WhyNoFixer = async (pr, cancellationToken) =>
                {
                    var reviews = services.GetRequiredService<PrReviews>();
                    return await reviews.WhyNodeNoFixerAsync(pr, cancellationToken);
                },
                WhyNoReview = (pr, cancellationToken) => services.GetRequiredService<PrReviews>().WhyNoReviewAsync(pr, cancellationToken),
                Stale = new StaleRefused(services.GetRequiredService<NodeState>())
                {
                    Time = services.GetRequiredService<TimeProvider>(),
                    PrState = async (pr, cancellationToken) => (await services.GetRequiredService<IGitHub>().PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken)).State,
                    Tell = async (words, cancellationToken) =>
                    {
                        // The node's own word to the current watchtower, as its cards and nudges go: not the person's message.
                        if ((await services.GetRequiredService<Watchtower>().BringUpAsync(persons: false, "the node has something to tell it", cancellationToken)).Target is { } target)
                        {
                            await services.GetRequiredService<SessionMessenger>().SayAsync(
                                new CommandRequest { Verb = Verbs.Say, Target = target, Args = [words], Who = "node" }, cancellationToken);
                        }
                    },
                    StrayGone = key =>
                    {
                        return services.GetService<StraySweep>() is { } sweep && sweep.ProcessGone(key);
                    },
                },
                Error = logWriter,
            };
            services.GetRequiredService<NodeState>().NodeLooked = press.Looked;
            // A card the node presses itself, is never sent to the ring judge.
            services.GetRequiredService<NodeState>().NodePresses = (kind, subject, detail, choices) => press.WouldPress(kind, subject, detail, choices);
            return press;
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<NodePress>());
    }

    /// <summary>What closes a card on the fact that settles it (pilot #2220).</summary>
    private static void AddCardSettler(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(services =>
        {
            var catalog = services.GetRequiredService<RepoCatalog>();
            return new CardFacts(services.GetRequiredService<NodeState>(), services.GetRequiredService<IGitHub>(), catalog.Repos)
            {
                // Asked for when needed: the flights' commander is not made for a card that names no issue.
                FlownByPeer = (path, item, ct) => services.GetRequiredService<FlightCommander>().FlownByPeerAsync(path, item, "", ct),
            };
        });
        builder.Services.AddSingleton(services =>
        {
            var state = services.GetRequiredService<NodeState>();
            var reach = services.GetRequiredService<NodeTraffic>().GitHubReach;
            return new CardSettler(state, new StaleCards(state, services.GetRequiredService<IGitHub>()), services.GetRequiredService<CardFacts>(), services.GetRequiredService<TimeProvider>())
            {
                OutsideHeld = () => NodeTraffic.Shared.GhBudget.HeldUntil() is not null || reach.IsDown,
                Log = line => services.GetRequiredService<RollingLog>().Write(line),
            };
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<CardSettler>());
    }
}
