using System.CommandLine;
using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    /// <summary>The cards, rings first then for-you, newest first within each; with <paramref name="all"/> the closed ones and Handled too.</summary>
    internal static string Cards(SnapshotEvent snapshot, bool all = false)
    {
        var cards = snapshot.Cards
            .Where(c => (all || c.State == CardState.Open) && c.Held is null)
            .OrderBy(c => c.State)
            .ThenBy(c => c.Bin)
            .ThenByDescending(c => c.RungAt)
            .ToList();
        if (cards.Count == 0)
        {
            return all ? "No cards.\n" : "No open cards.\n";
        }
        var text = new System.Text.StringBuilder();
        foreach (var card in cards)
        {
            Card(text, card, whole: false);
        }
        return text.ToString();
    }

    /// <summary><c>pilot card show</c>: one card, open or closed, with its detail and script uncut.</summary>
    internal static string WholeCard(CardRow card)
    {
        var text = new System.Text.StringBuilder();
        Card(text, card, whole: true);
        return text.ToString();
    }

    private static void Card(System.Text.StringBuilder text, CardRow card, bool whole)
    {
        var bin = card.Bin switch { CardBin.Ring => "RING", CardBin.ForYou => "for you", _ => "handled" };
        var closed = card.State == CardState.Closed ? $"  [closed: {card.Outcome}{(card.ClosedBy is { } by ? $", by {by}" : "")}]" : "";
        text.AppendLine($"{card.Id}  {bin}  {card.Title}{closed}");
        if (CardLeg.Of(card) is { } leg)
        {
            text.AppendLine($"      leg {leg}");
        }
        if (card.Summary is { Length: > 0 } summary)
        {
            text.AppendLine($"      {summary}");
        }
        // The questions' options by tag (#953), as the row carries them; the numbered choices below stay for pilot answer.
        if (card.Questions is { Length: > 0 } questions)
        {
            foreach (var line in CardAnswers.Lines(questions))
            {
                text.AppendLine($"      {line}");
            }
        }
        if (card.Detail is { Length: > 0 } detail)
        {
            // A script card's script is collapsed in a list, with where to read the whole (#2127).
            foreach (var line in ((whole ? null : ScriptReviewWords.ShownDetail(card.Id, detail)) ?? detail).Split('\n'))
            {
                text.AppendLine($"      {line}");
            }
        }
        // pilot card show: what the script's encoded text unpacks to, after the whole script, each file under its name (#2127).
        if (whole && card.Decoded is { } decoded)
        {
            foreach (var (head, body) in DecodedParts(decoded))
            {
                text.AppendLine($"      {head}");
                // Indented past the heads, so no line of a file can pass for the next file's name.
                foreach (var line in body)
                {
                    text.AppendLine($"        {line}");
                }
            }
        }
        if (card.Link is { } link)
        {
            text.AppendLine($"      {link}");
        }
        if (card.State == CardState.Open && card.Answering is { } answering)
        {
            // An answer underway (#792): said under the card, as the GUI says it where the buttons are.
            text.AppendLine($"      {answering.Line()}");
        }
        if (card.State == CardState.Open)
        {
            for (var i = 0; i < card.Choices.Length; i++)
            {
                var status = card.Choices[i].Status is { } s ? $" (checks {s})" : "";
                text.AppendLine($"      {i + 1}. {card.Choices[i].Label}{status}: pilot answer {card.Id} {i + 1}");
                // What the choice does next (#953), on its own line under it.
                if (card.Choices[i].Consequence is { Length: > 0 } consequence)
                {
                    text.AppendLine($"         {consequence}");
                }
                // What it costs (#955), on the line after the consequence.
                if (card.Choices[i].Cost is { Length: > 0 } cost)
                {
                    text.AppendLine($"         {cost}");
                }
            }
            text.AppendLine($"      or: pilot dismiss {card.Id}");
        }
    }

    /// <summary>
    /// The decoded files as <c>pilot card show</c> prints them: each one's head line, then its lines. The text is a stranger's, so a control
    /// character in it is written as its code and cannot steer the terminal.
    /// </summary>
    internal static IEnumerable<(string Head, string[] Body)> DecodedParts(CardDecoded decoded)
    {
        foreach (var file in decoded.Files)
        {
            var from = file.RunOn.Length > 0 ? ", run by the script" : "";
            var outside = file.Outside ? ", its name leaves the folder" : "";
            var head = $"Decoded file {file.Name} ({ScriptReviewWords.Bytes(file.Size)}, from line {file.Line}{from}{outside}):";
            if (file.Text is not { } text)
            {
                yield return ($"{head} not read: {file.NotRead}", []);
                continue;
            }
            yield return (head, [.. text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n').Select(ScriptText.Printable)]);
        }
        foreach (var why in decoded.NotRead)
        {
            yield return ($"Not read: {why}", []);
        }
    }

    /// <summary>Hands a <c>pilot:</c> link to the desktop, which starts or raises the GUI.</summary>
    internal delegate Task LinkLauncher(string link);

    private static readonly AsyncLocal<LinkLauncher?> linkLauncherOverride = new();

    /// <summary>A launcher a test sets for its own async flow, so no test starts a process; null is the real one.</summary>
    internal static LinkLauncher? LinkLauncherOverride { get => linkLauncherOverride.Value; set => linkLauncherOverride.Value = value; }

    /// <summary>The real launcher: the shell opens the link on Windows (UseShellExecute), xdg-open on Linux, open on macOS.</summary>
    internal static Task LaunchLink(string link)
    {
        var start = OperatingSystem.IsWindows() ? new System.Diagnostics.ProcessStartInfo(link) { UseShellExecute = true }
            : new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { ArgumentList = { link } };
        using var process = System.Diagnostics.Process.Start(start);
        StarterNumber.KeepIn(process);
        return Task.CompletedTask;
    }

    /// <summary>
    /// <c>pilot card open</c>: launches the card's link when the node holds the card open; says so, and launches nothing, when it is closed
    /// or not on this node. Returns the exit code. <paramref name="node"/> is the other node's name, when <c>--node</c> named one.
    /// </summary>
    internal static async Task<int> CardOpenAsync(NodeClient client, string id, string? node, LinkLauncher launch, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        // One card by id (card-show): no snapshot is built or sent.
        var found = await client.ShowCardAsync(id, cancellationToken);
        if (found.Card is null)
        {
            await error.WriteLineAsync($"pilot: {found.Refusal}");
            return 1;
        }
        return await CardOpenAsync(found.Card, node, launch, output, error);
    }

    /// <summary>Launches <paramref name="card"/>'s link when it is open; says so, and launches nothing, when it is closed.</summary>
    internal static async Task<int> CardOpenAsync(CardRow card, string? node, LinkLauncher launch, TextWriter output, TextWriter error)
    {
        if (card.State != CardState.Open)
        {
            await error.WriteLineAsync($"Card {card.Id} is closed already; nothing is left to do on it.");
            return 1;
        }
        var link = ToastLink.ForCard(card.Id, node);
        try
        {
            await launch(link);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException or IOException)
        {
            // Nothing on this desktop opens pilot: links (no handler registered, no xdg-open): say so, and give the link to open by hand.
            await error.WriteLineAsync($"pilot: could not open {link} ({ex.Message}); open it by hand, or start pilot-gui.");
            return 1;
        }
        await output.WriteLineAsync($"Opened {link}");
        return 0;
    }

    /// <summary>
    /// The node a card link names in <c>?node=</c>: <paramref name="named"/> (from <c>--node</c> or <c>PILOT_NODE</c>) unless the command's node
    /// was resolved to this machine's (<paramref name="here"/>), whichever name it was given by; null for this machine's. Of <c>SE1@host:port</c>, only the name.
    /// </summary>
    internal static string? OtherNodeOf(string? named, bool here) =>
        named is { Length: > 0 } && !here ? (NodeClient.IsEndpoint(named, out _, out var name) && name is not null ? name : named) : null;

    private sealed partial class BuildContext
    {
        // Whether the action's node was resolved to this machine's (NodeTargets.ResolveAsync's Here, or a socket named with no node): set by
        // Action before the command runs, so OtherNode decides "this node" as the connection did, by the node's name or its host's.
        private bool resolvedHere;

        // The other node's name when --node (or PILOT_NODE) names one that is not this machine's, for a card link's ?node=; else null.
        private string? OtherNode(ParseResult p) =>
            OtherNodeOf(p.GetValue(node) ?? (Environment.GetEnvironmentVariable(NodeTargets.EnvironmentVariable) is { Length: > 0 } fromEnv ? fromEnv : null), resolvedHere);

        /// <summary>The <c>card</c> command and its <c>open</c> and <c>show</c> subcommands.</summary>
        internal Command CardCommand()
        {
            var id = Arg("card", "The card's id, as c3 or, on a flight, PIL1410c3");
            var open = Action(new Command("open", "Open the card in the GUI (launches pilot://card/<id>); says so when the card is closed or not on this node") { Arguments = { id } },
                async (p, client, ct) =>
                {
                    // The node's name goes in the link only when --node named one that is not this machine's.
                    return await CardOpenAsync(client, p.GetRequiredValue(id), OtherNode(p), LinkLauncherOverride ?? LaunchLink, output, error, ct);
                });
            var shownId = Arg("card", "The card's id, as c3 or, on a flight, PIL1410c3");
            var show = Action(new Command("show", "Print the whole card, its script uncut; says so when it is not on this node") { Arguments = { shownId } },
                async (p, client, ct) =>
                {
                    var found = await client.ShowCardAsync(p.GetRequiredValue(shownId), ct);
                    if (found.Card is not { } card)
                    {
                        await error.WriteLineAsync($"pilot: {found.Refusal}");
                        return 1;
                    }
                    await WriteAsync(p.GetValue(outputFormat), () => WholeCard(card), links => CardsMarkdown.Whole(card, links, OtherNode(p)));
                    return 0;
                });
            return new Command("card", "Work on one card") { Subcommands = { open, show } };
        }

        /// <summary>Makes the cards, answer, dismiss, and the commands that raise a card (ring, flag, handled).</summary>
        internal (Command, Command, Command, Command, Command, Command, Command) CardCommands()
        {
            // cards
            var all = new Option<bool>("--all") { Description = "Closed cards and Handled lines too" };
            var cards = Action(new Command("cards", "Open cards, rings first") { Options = { all } }, async (p, client, ct) =>
            {
                var everything = p.GetValue(all);
                // The closed cards and Handled lines of --all are history: only then does the node send them.
                var snapshot = await SnapshotAsync(client, ct, history: everything);
                await WriteAsync(p.GetValue(outputFormat), () => Cards(snapshot, all: everything), links => CardsMarkdown.Build(snapshot, everything, links, OtherNode(p)));
                return 0;
            });
            var card = Arg("card", "The card's id, as c3 or, on a flight, PIL1410c3");
            var choice = Words("choice", "The choice's number or label");
            // --why is the message acted on, as for the person's own commands: the watchtower quotes the person's words in its chat
            // with it, and the node takes such an answer or dismissal as theirs. A dismissal's reason stays its own words.
            var answerWords = new Option<string[]>("--words") { Description = "The words a choice that asks for them needs, such as the design card's Answer", Arity = ArgumentArity.OneOrMore, AllowMultipleArgumentsPerToken = true };
            var answer = Action(new Command("answer", "Run the card's choice; the card closes when it is done") { Arguments = { card, choice }, Options = { actingOn, answerWords } },
                (p, client, ct) => Send(client, Verbs.Answer, Verbs.CardTarget(p.GetRequiredValue(card)), [Join(p, choice), .. p.GetValue(answerWords) ?? []], who, ct, p.GetValue(actingOn)));
            var dismissReason = Words("reason", "Why it needs nothing", required: false);
            var dismiss = Action(new Command("dismiss", "Close the card with nothing done") { Arguments = { card, dismissReason }, Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.Dismiss, Verbs.CardTarget(p.GetRequiredValue(card)), p.GetValue(dismissReason) ?? [], who, ct, p.GetValue(actingOn)));

            var subject = Arg("subject", "What it is about: flight/<code>, flight/<code>/<leg>, session/<id>, node or card/<id> (an open card: its words are added to that card, which is rung again, and no second card is raised)");
            var cardTitle = Arg("title", "The card in a line");
            var detail = new Option<string?>("--detail") { Description = "What else is needed to decide" };
            var attachment = new Option<string?>("--attachment") { Description = "An image for the card, shown as a thumbnail that opens full size: the <id>.<ext> of a copy the node holds, or the path of an image file (png, jpg, jpeg, gif, webp or bmp, at most 10 MB) that is uploaded first" };
            var settledBy = new Option<string?>("--settled-by") { Description = "The fact that closes the card by itself: flight:<repo>#<n> (a flight on the issue), merged:<owner/repo>#<n>, closed:<repo>#<n> (the issue) or landed:<CODE>. A fact that holds already raises no card" };
            Command Raise(string verbName, string bin, string description, bool settles = true)
            {
                var command = new Command(verbName, description) { Arguments = { subject, cardTitle }, Options = { detail, attachment } };
                if (settles)
                {
                    command.Options.Add(settledBy);
                }
                return Action(command,
                    async (p, client, ct) =>
                    {
                        string? image = null;
                        if (p.GetValue(attachment) is { Length: > 0 } named)
                        {
                            (image, var problem) = await CardImageAsync(client, named, ct);
                            if (problem is not null)
                            {
                                await error.WriteLineAsync($"pilot: {problem}");
                                return 2;
                            }
                        }
                        return await Send(client, Verbs.Raise, p.GetRequiredValue(subject),
                            p.GetValue(detail) is { } d ? [bin, p.GetRequiredValue(cardTitle), d] : [bin, p.GetRequiredValue(cardTitle)], who, ct, attachment: image,
                            settledBy: settles ? p.GetValue(settledBy) : null);
                    });
            }
            var ring = Raise("ring", "ring", "Raise a card that needs the controller and pushes to them");
            var flag = Raise("flag", "for-you", "Raise a card for the controller, without a push");
            var handled = Raise("handled", "handled", "Log a line on what was handled, born closed", settles: false);

            // PIL1285: an investigator's one outcome. The node records it, rings once for ring, and ends the run.
            var investigatedSubject = Arg("subject", "What the run is about: the flight code, card id or digest its brief names");
            var outcome = Arg("outcome", "issue (an issue and a flight were made), action (one thing done) or ring (the person is needed)");
            var outcomeWhy = Words("why", "Why, naming the evidence; for ring, what was tried and the one thing the person needs to do");
            var investigated = Action(new Command(Verbs.Investigated, "An investigator's one outcome: recorded as a Handled line and a decision, and the run ends") { Arguments = { investigatedSubject, outcome, outcomeWhy } },
                (p, client, ct) => Send(client, Verbs.Investigated, p.GetRequiredValue(investigatedSubject), [p.GetRequiredValue(outcome), .. p.GetValue(outcomeWhy) ?? []], who, ct));

            return (cards, answer, dismiss, ring, flag, handled, investigated);
        }

        /// <summary>
        /// What <c>--attachment</c> names, as the <c>&lt;id&gt;.&lt;ext&gt;</c> the node's raise takes: a file (relative to the working
        /// folder) is checked to be an image of at most <see cref="IdeaImages.MaxBytes"/> and uploaded first; anything else must already be
        /// the id and extension of a copy the node holds. A problem is said in words and nothing is sent.
        /// </summary>
        private async Task<(string? Image, string? Problem)> CardImageAsync(NodeClient client, string named, CancellationToken ct)
        {
            var path = Path.GetFullPath(named, cwd);
            if (!File.Exists(path))
            {
                var dot = named.LastIndexOf('.');
                return dot > 0 && named[..dot].All(char.IsAsciiLetterOrDigit) && TellPicture.Extensions.Contains(named[(dot + 1)..].ToLowerInvariant())
                    ? (named, null)
                    : (null, $"--attachment {named}: there is no such file, and it is not the <id>.<ext> of an image the node holds");
            }
            return await TellPicture.UploadFileAsync(client, path, $"--attachment {named}", ct);
        }
    }
}
