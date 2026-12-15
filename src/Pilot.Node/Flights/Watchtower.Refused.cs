using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A press or a pilot command of the watchtower that Claude Code refused (the auto mode classifier, a deny rule). The refusal is only
/// in the call's result, and the watchtower can only say so in its chat, which nobody reads at night: a card the ring judge left in For
/// you because "the watchtower can press it" stayed silent for seven hours (COD70, c9919, 2026-11-10). So a refused press moves that card
/// to the ring as a warning that names the button, and any other refused pilot command rings a card of its own.
/// </summary>
public sealed partial class Watchtower
{
    /// <summary>The ringing card of a pilot command of the watchtower that was refused, when it pressed no card's button.</summary>
    public const string RefusedKind = "watchtower-refused";

    /// <summary>What the title of a card whose press was refused starts with, when the card's own title fits after it.</summary>
    public const string RefusedPrefix = "Press refused: ";

    /// <summary>The title of a card whose press was refused when its own title does not fit after <see cref="RefusedPrefix"/>.</summary>
    public const string RefusedTitle = "The watchtower's press was refused";

    // CardLint's longest title: the card's title is never cut, so a longer one is replaced, not shortened.
    private const int MaxTitle = 70;

    /// <summary>
    /// Whether the card rang as a refused press (its title starts with <see cref="RefusedPrefix"/> or is <see cref="RefusedTitle"/>), whatever
    /// its kind. The one test of it: <see cref="StaleRefused"/> and the leg's take-off read it too.
    /// </summary>
    internal static bool IsRefusedPress(CardRow card) => card.Title.StartsWith(RefusedPrefix, StringComparison.Ordinal) || card.Title == RefusedTitle;

    /// <summary>
    /// Whether the node will make a planned card's Start itself, by its sweep (flight code, leg name); null (a watchtower built without it)
    /// means it will not, so a refused press rings as before (#1691).
    /// </summary>
    public Func<string, string, bool>? WillStartItself { get; set; }

    private void Refused(string command, string reason)
    {
        if (PilotCall(command) is not { } call)
        {
            // Not the node's verb (a git call, a file outside its folder): the watchtower finds another way, and it is not a press.
            return;
        }
        if (reason == PersonSaidNo)
        {
            // The person refused it themselves (or interrupted while it waited on them): they know, and nothing rings.
            return;
        }
        var verb = call.Groups["verb"].Value.ToLowerInvariant();
        // Only pilot's own words: what follows a shell operator (2>&1, && …, | tail) is another command's.
        var rest = OwnWords(call.Groups["rest"].Value);
        var at = TimeZoneInfo.ConvertTime(time.GetUtcNow(), TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.InvariantCulture);
        if (verb == "answer" && AnswerArgs().Match(rest) is { Success: true } answer
            && state.FindCard(answer.Groups["card"].Value) is { State: CardState.Open } card)
        {
            // The choice by its number or its label, as pilot answer takes it; words that name no button name the buttons there are.
            var choice = answer.Groups["choice"].Value.Trim().Trim('"', '\'');
            var label = int.TryParse(choice, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= card.Choices.Length
                ? card.Choices[n - 1].Label
                : card.Choices.FirstOrDefault(c => string.Equals(c.Label, choice, StringComparison.OrdinalIgnoreCase))?.Label;
            // A refused Start the node's sweep makes itself in a moment rings nobody: the ring would vanish when the leg took off (#1691).
            if (card.Kind == LegCommander.PlannedKind && WillStartItself is { } willStart
                && (label is null ? card.Choices : card.Choices.Where(c => c.Label == label)).FirstOrDefault(c => c.Verb == Verbs.StartLeg) is { Target: { } startTarget }
                && startTarget.Split('/') is [_, var startFlight, var startLeg] && willStart(startFlight, startLeg))
            {
                LogStream($"the watchtower's press {label ?? choice} on {card.Id} was refused ({reason}): the node starts {startLeg} itself, so nothing rings");
                return;
            }
            var press = label is not null ? $"press \"{label}\" yourself"
                : card.Choices.Length > 0 ? $"press the button it chose yourself ({string.Join(", ", card.Choices.Select(c => $"\"{c.Label}\""))})"
                : "answer it yourself";
            // The title says so in 70 characters: the prefix before the card's own title when it fits, else before the button, else the
            // plain words; a card refused before keeps the title it was given then. A title that was replaced is kept in the detail.
            var refusedBefore = IsRefusedPress(card);
            var title = refusedBefore ? card.Title
                : (RefusedPrefix + card.Title).Length <= MaxTitle ? RefusedPrefix + card.Title
                : label is not null && $"{RefusedPrefix}\"{label}\"".Length <= MaxTitle ? $"{RefusedPrefix}\"{label}\""
                : RefusedTitle;
            var detail = WithoutLeads(card.Detail);
            var replaced = !refusedBefore && title != RefusedPrefix + card.Title ? $"\n\nThe card was: {card.Title}" : "";
            state.UpdateCard(card.Id, title,
                $"{WhatToDo}{press}. The watchtower pressed it at {at} and {reason} refused it, so nothing moves until you do.{replaced}"
                    + (string.IsNullOrWhiteSpace(detail) ? "" : "\n\n" + detail),
                card.Choices, card.Link,
                // The panel shows the summary, not the detail: it says the refusal, not the kind's usual sentence the watchtower was to act on.
                summary: $"The watchtower's press was refused by Claude Code's permission check, so nothing moves. {char.ToUpperInvariant(press[0])}{press[1..]}.",
                bin: CardBin.Ring);
            LogStream($"the watchtower's press {label ?? choice} on {card.Id} was refused ({reason}): the card rings");
            return;
        }
        // A group's verb names its command too ("pilot flight merge", not "pilot flight"), and the card is one per command and what it acts
        // on: a second flight's refused merge is a card of its own, the same one refused again is the open card.
        var name = Groups.Contains(verb) && SubVerb().Match(rest) is { Success: true } sub ? $"{verb} {sub.Groups["sub"].Value}" : verb;
        var words = rest.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var first = name == verb ? 0 : 1;
        var on = words.Length > first && !words[first].StartsWith('-') ? "/" + words[first].Trim('"', '\'') : "";
        // The Run button runs the refused command as the person's own press (the answer is theirs alone, Standing.IsRefusedRun). The last
        // button is the person having done it another way: the node checks the command's effect before it closes the card and tells the
        // watchtower that is current (the card may wait hours, and the watchtower be replaced meanwhile). A command whose effect the node
        // cannot read has no such button, since a bare "done" is only a claim.
        var reading = RefusedCommand.Read(command);
        var checkable = reading.Command is { } parsed && RefusedEffects.CanCheck(parsed);
        var done = checkable
            ? new CardChoice { Label = DoneCheckedLabel, Verb = Verbs.DoneChecked, Target = Verbs.WatchtowerTarget, Args = RefusedEffects.Encode(reading.Command!) }
            : null;
        var body = new System.Text.StringBuilder();
        List<CardChoice> choices = [];
        var unseen = $"The node cannot see pilot {name} done, so there is no button that says it was: dismiss this card once it is.";
        if (reading.CanPress)
        {
            var run = reading.Command!;
            choices.Add(new CardChoice { Label = $"{RunLabelPrefix}pilot {name}{on.Replace('/', ' ')}", Verb = run.Verb, Target = run.Target, Args = run.Args, Why = run.Why });
            var other = done is null ? $"run it from a terminal. {unseen}" : $"run it from a terminal and press \"{DoneCheckedLabel}\" (the node checks it is done before it closes this card).";
            body.Append($"{WhatToDo}press \"{choices[0].Label}\" to run it as yourself, or {other} It was refused by {reason}, so nothing it was meant to move moves until then.\n\nIt tried, at {at}:\n{command.Trim()}");
        }
        else
        {
            // The command as written, up to its first shell operator, on a line of its own so it can be selected and copied whole.
            var restGroup = call.Groups["rest"];
            var shown = command[call.Index..(restGroup.Index + rest.Length)].Trim();
            var why = reading.Blocked switch
            {
                PressBlock.MoreThanOneCommand => "it is more than one pilot command, and a press runs one",
                PressBlock.NotANodeVerb => $"the node has no button for it ({reading.Detail})",
                _ => $"the node cannot read it back into a command ({reading.Detail})",
            };
            var then = done is null ? $"Run it from a terminal. {unseen}" : $"Run it from a terminal, then press \"{DoneCheckedLabel}\" (the node checks the first command is done before it closes this card).";
            body.Append($"{WhatToDo}it cannot be pressed from here: {why}. {then} It was refused by {reason}, so nothing it was meant to move moves until then.\n\nThe command, at {at}:\n{shown}");
            if (command.Trim() != shown)
            {
                body.Append($"\n\nThe whole line it tried:\n{command.Trim()}");
            }
        }
        if (done is not null)
        {
            choices.Add(done);
        }
        // The title is the command, short; what refused it is in the detail.
        state.RaiseCard(CardBin.Ring, RefusedKind, $"{Verbs.WatchtowerTarget}/refused/{name.Replace(' ', '-')}{on}",
            $"The watchtower could not run pilot {name}",
            body.ToString(),
            choices);
        LogStream($"the watchtower's pilot {name} was refused ({reason}): a card rings");
    }

    /// <summary>The button of a refused command's card whose effect the node can see: the person did it another way, the node checks, and only then the card closes and the watchtower is told to go on.</summary>
    public const string DoneCheckedLabel = "Done another way: check it";

    /// <summary>What the label of a refused command's Run button starts with: the button runs the command as the person's own press.</summary>
    public const string RunLabelPrefix = "Run it: ";

    // TranscriptBook.DenialOf's words for the person's own refusal.
    private const string PersonSaidNo = "you said no";

    // The verbs of pilot whose next word is a command of their own (pilot --help).
    private static readonly HashSet<string> Groups = new(StringComparer.Ordinal)
    {
        "session", "issue", "idea", "ideas", "flight", "leg", "check", "artifact", "review", "job", "watchtower", "node", "settings", "grants", "logs", "strays", "mcp", "orders", "order", "schedules", "schedule",
    };

    // The words up to the first unquoted shell operator (; & | < > or a line break).
    internal static string OwnWords(string rest)
    {
        var quote = '\0';
        for (var i = 0; i < rest.Length; i++)
        {
            var c = rest[i];
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c is ';' or '&' or '|' or '<' or '>' or '\r' or '\n')
            {
                // A redirect's own digit (2>&1) goes with it.
                var end = i > 0 && char.IsDigit(rest[i - 1]) && c == '>' ? i - 1 : i;
                return rest[..end].TrimEnd();
            }
        }
        return rest.TrimEnd();
    }

    // A detail without the paragraphs the node put in front of it: a quiet verdict, a ring's "What to do:", an earlier refusal's. So a
    // press refused twice, or a card the judge already rang, leads with one "What to do:".
    private static string? WithoutLeads(string? detail)
    {
        while (detail is not null && (detail.StartsWith(RingJudge.QuietPrefix, StringComparison.Ordinal) || detail.StartsWith(WhatToDo, StringComparison.Ordinal)))
        {
            detail = detail.IndexOf("\n\n", StringComparison.Ordinal) is var at and >= 0 ? detail[(at + 2)..] : null;
        }
        return detail;
    }

    private const string WhatToDo = "What to do: ";

    // The node's CLI as the command word: at the start, or after an unquoted && ; | & ( or line break (as PowerShell's & "…" calls it).
    // Not a folder named pilot inside another command's words ("git -C C:/…/sharpastro/pilot push" is git's), and not a line of a quoted
    // argument (a "git commit -m" whose body has a line "Pilot is now quiet…", a gh comment's line "pilot answer c1 1").
    internal static Match? PilotCall(string command)
    {
        var quote = '\0';
        for (var i = 0; i < command.Length; i++)
        {
            if ((i == 0 || (quote == '\0' && command[i - 1] is ';' or '&' or '|' or '(' or '\r' or '\n')) && PilotVerb().Match(command, i) is { Success: true } call)
            {
                return call;
            }
            var c = command[i];
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
        }
        return null;
    }

    // The CLI by name or by a path to it, with or without .exe and quotes, and its verb, from where PilotCall puts it: "pilot answer c1 1",
    // & "C:/…/pilot.exe" flight merge PIL1 abc.
    [GeneratedRegex(@"\G\s*(?:&\s*)?(?:""(?:[^""\r\n]*[/\\])?pilot(?:\.exe)?""|'(?:[^'\r\n]*[/\\])?pilot(?:\.exe)?'|(?:[^\s""';&|()]*[/\\])?pilot(?:\.exe)?)\s+(?<verb>[a-z][a-z-]*)(?<rest>[^\r\n]*)", RegexOptions.IgnoreCase)]
    private static partial Regex PilotVerb();

    [GeneratedRegex(@"^\s+(?<sub>[a-z][a-z-]*)(?=\s|$)")]
    private static partial Regex SubVerb();

    // The card and the choice, by its number or its label (quoted or not), before any option.
    [GeneratedRegex(@"^\s+(?<card>" + CardIds.Pattern + @")(?![A-Za-z0-9])\s+(?<choice>""[^""]*""|'[^']*'|\d+\b|[^-\s][^\r\n]*?)(?=\s+--|\s*$)")]
    private static partial Regex AnswerArgs();
}
