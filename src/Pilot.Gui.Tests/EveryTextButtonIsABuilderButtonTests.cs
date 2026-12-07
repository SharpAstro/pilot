using System.Text;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// A text button is <c>Layout.Builder.Button</c> (DIR.Lib's one look), never a <c>Builder.Text</c> leaf made clickable with a
/// <c>HitResult.ButtonHit</c>: a hand-made one has its own height, font and padding, so two side by side differ. PIL1288.
/// <para>
/// This is a copy of tianwen's <c>EveryTextButtonIsABuilderButtonTests</c> (TianWen.Lib.Tests), adapted to pilot's own hit
/// calls (<c>.Follows</c> and <c>.Pressable</c> as well as <c>.Clickable</c>) and its one source root, <c>Pilot.Ui</c>; sharing the
/// scanner as a test helper is SharpAstro/DIR.Lib#395, after which this copy is deleted and only the list below stays.
/// </para>
/// <para>
/// For each <c>.Clickable/.Follows/.Pressable(new HitResult.ButtonHit(...), ...)</c> the scan walks the fluent chain back to its
/// root call and reports the site when the root is <c>Builder.Text</c>, inside a local helper too. A site is keyed by file name and the
/// ButtonHit argument as written, with a count where one key repeats in a file. A hit passed in as a variable or a SlotHit is not seen.
/// Pilot.Tui has no views (character-cell rows are drawn by Console.Lib), so it is not scanned.
/// </para>
/// <para>One list, and it can only shrink: <c>NotAButtonSites</c> holds what is not a text button, each entry with the reason.</para>
/// </summary>
[Trait("Category", "Invariant")]
public class EveryTextButtonIsABuilderButtonTests
{
    private static readonly string[] Projects = ["Pilot.Ui"];

    private static readonly string[] Markers = [".Clickable(", ".Follows(", ".Pressable("];

    /// <summary>What is not a text button, as (file, ButtonHit argument as written, why). A repeated pair counts once per line. Only ever deleted from.</summary>
    private const string LINK = "a link-styled text (link ink, hover tint) that opens another page, the browser or a list: not a button";
    private const string GLYPH = "a glyph mark with no label (close, remove, open in the browser, menu): not a text button";
    private const string FOLD = "a disclosure row that folds or unfolds its content: not a button";
    private const string ROW = "a row or cell of a list, table or rail whose press selects, opens or switches it";
    private const string TINT = "a tinted status pill (merge, review, choice): DIR.Lib has no tinted Button look, SharpAstro/DIR.Lib#396";
    private const string CHIP = "a chip that opens a menu or a picker, or picks a choice (a drop-down trigger or a segment in all but name)";

    private static readonly (string File, string Hit, string Why)[] NotAButtonSites =
    [
        ("AboutCard.cs", "\"about:close\"", GLYPH),
        ("AboutCard.cs", "\"about:restart\"", GLYPH),
        ("CardsView.cs", "$\"card:{card.Id}:copyid\"", GLYPH),
        ("CardsView.cs", "$\"card:{card.Id}:detail\"", FOLD),
        ("CardsView.cs", "$\"card:{card.Id}:detail\"", FOLD),
        ("CardsView.cs", "$\"toast:{card.Id}:detail\"", FOLD),
        ("CardsView.cs", "$\"card:{card.Id}:leg\"", LINK),
        ("CardsView.cs", "$\"{key}:commit:{commit.Key}\"", LINK),
        ("CardsView.cs", "$\"{key}:idea:{link.Text}\"", LINK),
        ("CardsView.cs", "\"cards:handled\"", FOLD),
        ("CardsView.cs", "action", TINT),
        ("CardsView.cs", "\"watchtower:rc\"", LINK),
        ("DesignsView.cs", "\"designs:versions\"", CHIP),
        ("FleetPages.cs", "action", FOLD),
        ("FleetView.cs", "$\"fleet:{line.Where}:waiting\"", LINK),
        ("FlightsView.Archive.cs", "ArchivedHit", LINK),
        ("FlightsView.Detail.cs", "$\"flight:{line.Code}:wait:{item.Code}\"", LINK),
        ("FlightsView.Detail.cs", "$\"subtask:{code}:{leg}\"", LINK),
        ("FlightsView.Layout.cs", "action", LINK),
        ("FlightsView.Map.cs", "\"map:zoom\"", CHIP),
        ("IdeasView.Board.cs", "$\"ideas:flight:{item.Key}\"", LINK),
        ("IdeasView.Board.cs", "hit + item.Key", GLYPH),
        ("IdeasView.Tree.cs", "$\"ideas:flight:{KeyOf(idea)}\"", LINK),
        ("IdeasView.Views.cs", "$\"ideas:tree-flight:{item.Key}\"", LINK),
        ("LinkedThing.cs", "$\"{hit}-remove:{id}\"", GLYPH),
        ("NewFlightWizard.cs", "\"wizard:close\"", GLYPH),
        ("PullRequestLink.cs", "action", LINK),
        ("PullRequestLink.cs", "action", LINK),
        ("PullRequestLink.cs", "browserAction ?? $\"{action}:browser\"", GLYPH),
        ("PullRequestLink.cs", "browserAction ?? $\"{action}:browser\"", GLYPH),
        ("PullRequestsView.Drawing.cs", "$\"pr:{pr.Url}:flight\"", LINK),
        ("PullRequestsView.Drawing.cs", "$\"pr:{pr.Url}:review\"", LINK),
        ("PullRequestsView.Drawing.cs", "$\"pr:{pr.Url}:{ActionId(action.Kind)}\"", TINT),
        ("PullRequestsView.Drawing.cs", "$\"pr:{pr.Url}\"", LINK),
        ("ReposView.cs", "$\"repo:{line.Key}:new-flight\"", LINK),
        ("ReposView.cs", "$\"repo:{line.Key}:prs\"", LINK),
        ("ReposView.cs", "$\"repo:{repo.Key}:flight:{code}\"", LINK),
        ("ReposView.cs", "$\"repo:{repo.Key}:session:{line.Key}\"", LINK),
        ("ReposView.cs", "\"repos:sync-clear\"", GLYPH),
        ("TerminalRail.cs", "Action(k.Page)", ROW),
        ("TranscriptEntryView.cs", "$\"transcript:fold:{entry.Index}\"", FOLD),
        ("TranscriptEntryView.cs", "action", LINK),
        ("TranscriptPane.cs", "\"transcript:agents\"", CHIP),
    ];

    private static readonly Dictionary<string, int> NotAButton = Tally(NotAButtonSites.Select(e => (e.File, e.Hit)));

    private static Dictionary<string, int> Tally(IEnumerable<(string File, string Hit)> entries)
    {
        var tally = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (file, hit) in entries)
        {
            var key = $"{file}|{hit}";
            tally[key] = tally.GetValueOrDefault(key) + 1;
        }
        return tally;
    }

    /// <summary>One hand-made site: where, and the ButtonHit argument as written.</summary>
    internal readonly record struct Site(int Line, string HitArgument);

    /// <summary>Every hit-making call of <paramref name="source"/> with a <c>new HitResult.ButtonHit(...)</c> whose fluent chain starts at <c>Builder.Text</c>.</summary>
    internal static List<Site> FindHandMadeTextButtons(string source)
    {
        var sites = new List<Site>();
        foreach (var marker in Markers)
        {
            var from = 0;
            while (source.IndexOf(marker, from, StringComparison.Ordinal) is var at and >= 0)
            {
                from = at + marker.Length;
                var open = at + marker.Length - 1;
                var close = MatchForward(source, open);
                if (close < 0)
                {
                    continue;
                }
                var argStart = open + 1;
                while (argStart < close && char.IsWhiteSpace(source[argStart]))
                {
                    argStart++;
                }
                const string hit = "new HitResult.ButtonHit(";
                if (string.CompareOrdinal(source, argStart, hit, 0, hit.Length) != 0)
                {
                    continue;
                }
                var hitOpen = argStart + hit.Length - 1;
                var hitClose = MatchForward(source, hitOpen);
                if (hitClose < 0)
                {
                    continue;
                }
                if (ChainRoot(source, at) is var root && (root == "Text" || (root.StartsWith('@') && LocalIsText(source, root))))
                {
                    var arg = Normalise(source.Substring(hitOpen + 1, hitClose - hitOpen - 1));
                    sites.Add(new Site(1 + source.Take(at).Count(c => c == '\n'), arg));
                }
            }
        }
        return sites;
    }

    /// <summary>
    /// Whether the local named in <paramref name="root"/> ("@name@position") was last assigned, before that position, from a
    /// fluent chain that starts at <c>Builder.Text</c> (<c>var node = Layout.Builder.Text(...)...;</c>, or a later <c>node = ...</c>).
    /// </summary>
    private static bool LocalIsText(string source, string root)
    {
        var parts = root.Split('@');
        var name = parts[1];
        var position = int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
        var assignment = new System.Text.RegularExpressions.Regex(@"(?<![\w.])" + System.Text.RegularExpressions.Regex.Escape(name) + @"\s*=(?![=>])");
        // The assignments before the position, latest first. One that builds on the local itself (pill = pill.Bg(...)) changes nothing about what it is: the one before it decides.
        var before = assignment.Matches(source).Where(m => m.Index < position).OrderByDescending(m => m.Index).ToList();
        foreach (var last in before)
        {
            // The initializer's root call: the last name of the dotted path before its first '('.
            var from = last.Index + last.Length;
            var open = source.IndexOf('(', from);
            if (open < 0)
            {
                return false;
            }
            var path = source.Substring(from, open - from).Trim();
            if (path.Contains(';') || path.Contains('=') || path.Contains('?'))
            {
                return false;
            }
            if (path.Split('.')[0].Trim() == name)
            {
                continue;
            }
            return path.Split('.').Last().Trim() == "Text";
        }
        return false;
    }

    private static string Normalise(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Index of the ')' matching the '(' at <paramref name="open"/>, strings skipped; -1 if none.</summary>
    private static int MatchForward(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            switch (s[i])
            {
                case '"':
                    i = SkipStringForward(s, i);
                    if (i < 0)
                    {
                        return -1;
                    }
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    if (--depth == 0)
                    {
                        return i;
                    }
                    break;
            }
        }
        return -1;
    }

    private static int SkipStringForward(string s, int quote)
    {
        for (var i = quote + 1; i < s.Length; i++)
        {
            if (s[i] == '\\')
            {
                i++;
            }
            else if (s[i] == '"')
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>The name of the call that starts the fluent chain whose last link is the '.' at <paramref name="dot"/>, or "" when it starts at something that is not a call.</summary>
    private static string ChainRoot(string s, int dot)
    {
        var i = dot - 1;
        while (true)
        {
            i = SkipWhitespaceBack(s, i);
            if (i >= 0 && (char.IsLetterOrDigit(s[i]) || s[i] == '_'))
            {
                // The chain starts at a local (node.Follows(...), pill = pill.BgHover(...).Follows(...)): "@name@where it starts", resolved by LocalIsText.
                var identifierStart = i;
                while (identifierStart > 0 && (char.IsLetterOrDigit(s[identifierStart - 1]) || s[identifierStart - 1] == '_'))
                {
                    identifierStart--;
                }
                var beforeIdentifier = SkipWhitespaceBack(s, identifierStart - 1);
                return beforeIdentifier >= 0 && s[beforeIdentifier] == '.' ? "" : $"@{s.Substring(identifierStart, i - identifierStart + 1)}@{identifierStart}";
            }
            if (i < 0 || s[i] != ')')
            {
                return "";
            }
            var open = MatchBackward(s, i);
            if (open < 0)
            {
                return "";
            }
            var end = SkipWhitespaceBack(s, open - 1);
            if (end >= 0 && s[end] == '>')
            {
                var lt = s.LastIndexOf('<', end);
                if (lt < 0)
                {
                    return "";
                }
                end = lt - 1;
            }
            var start = end;
            while (start >= 0 && (char.IsLetterOrDigit(s[start]) || s[start] == '_'))
            {
                start--;
            }
            if (start == end)
            {
                return "";
            }
            var name = s.Substring(start + 1, end - start);
            var before = SkipWhitespaceBack(s, start);
            if (before >= 0 && s[before] == '.')
            {
                var receiver = SkipWhitespaceBack(s, before - 1);
                if (receiver >= 0 && s[receiver] == ')')
                {
                    i = receiver;
                    continue;
                }
                if (receiver >= 0 && (char.IsLetterOrDigit(s[receiver]) || s[receiver] == '_'))
                {
                    // A call on a local (pill.BgHover(...)): the chain starts at the local, unless the receiver is a type or namespace (Builder.Text).
                    var receiverStart = receiver;
                    while (receiverStart > 0 && (char.IsLetterOrDigit(s[receiverStart - 1]) || s[receiverStart - 1] == '_'))
                    {
                        receiverStart--;
                    }
                    var beforeReceiver = SkipWhitespaceBack(s, receiverStart - 1);
                    if (char.IsLower(s[receiverStart]) && !(beforeReceiver >= 0 && s[beforeReceiver] == '.'))
                    {
                        return $"@{s.Substring(receiverStart, receiver - receiverStart + 1)}@{receiverStart}";
                    }
                }
            }
            return name;
        }
    }

    private static int SkipWhitespaceBack(string s, int i)
    {
        while (i >= 0 && char.IsWhiteSpace(s[i]))
        {
            i--;
        }
        return i;
    }

    private static int MatchBackward(string s, int close)
    {
        var depth = 0;
        for (var i = close; i >= 0; i--)
        {
            switch (s[i])
            {
                case '"':
                    i = SkipStringBackward(s, i);
                    if (i < 0)
                    {
                        return -1;
                    }
                    break;
                case ')':
                    depth++;
                    break;
                case '(':
                    if (--depth == 0)
                    {
                        return i;
                    }
                    break;
            }
        }
        return -1;
    }

    private static int SkipStringBackward(string s, int quote)
    {
        for (var i = quote - 1; i >= 0; i--)
        {
            if (s[i] == '"' && (i == 0 || s[i - 1] != '\\'))
            {
                return i;
            }
        }
        return -1;
    }

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Pilot.slnx")))
        {
            dir = dir.Parent;
        }
        dir.ShouldNotBeNull("no folder holding src/Pilot.slnx above the test");
        return Path.Combine(dir.FullName, "src");
    }

    private static IEnumerable<string> SourceFiles(string sourceRoot)
    {
        var sep = Path.DirectorySeparatorChar;
        foreach (var project in Projects)
        {
            var dir = Path.Combine(sourceRoot, project);
            Directory.Exists(dir).ShouldBeTrue($"{project} is not under {sourceRoot}");
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (!file.Contains($"{sep}obj{sep}", StringComparison.Ordinal) && !file.Contains($"{sep}bin{sep}", StringComparison.Ordinal))
                {
                    yield return file;
                }
            }
        }
    }

    private static Dictionary<string, int> CountSites(string sourceRoot)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in SourceFiles(sourceRoot))
        {
            foreach (var site in FindHandMadeTextButtons(File.ReadAllText(file)))
            {
                var key = $"{Path.GetFileName(file)}|{site.HitArgument}";
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }
        return counts;
    }

    [Fact]
    public void NoTextButtonIsMadeByHandOutsideTheList()
    {
        var report = new StringBuilder();
        foreach (var (key, count) in CountSites(SourceRoot()).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var allowed = NotAButton.GetValueOrDefault(key);
            if (count > allowed)
            {
                report.AppendLine($"(\"{key.Replace("|", "\", \"").Replace("\"", "\\\"")}\") = {count} (listed {allowed})");
            }
        }
        report.ToString().ShouldBeEmpty(
            "a Builder.Text leaf is made clickable with a ButtonHit. Use Layout.Builder.Button, or, if it is not a text button "
            + "(a list row, a glyph mark, a tinted pill DIR.Lib has no look for), list it in NotAButtonSites with the reason.");
    }

    [Fact]
    public void NoListedEntryIsStale()
    {
        var counts = CountSites(SourceRoot());
        var stale = NotAButton
            .Where(e => counts.GetValueOrDefault(e.Key) < e.Value)
            .Select(e => $"NotAButtonSites: {e.Key} lists {e.Value}, the scan finds {counts.GetValueOrDefault(e.Key)}")
            .ToArray();
        stale.ShouldBeEmpty("lower or delete these entries: the work they stood for is done, and the list may only shrink");
    }

    [Fact]
    public void EveryNotAButtonEntrySaysWhy() =>
        NotAButtonSites.Where(e => e.Why.Length < 12).ShouldBeEmpty("every NotAButtonSites entry says why it is not a button");

    [Fact]
    public void TheScannerFlagsAPlantedTextButton()
    {
        const string planted = """
            var node = Layout.Builder.Text("Go", 12f, color, TextAlign.Center, TextAlign.Center)
                .Bg(bg).BgHover(Hover(bg))
                .Follows(new HitResult.ButtonHit("X"), _ => Go());
            """;
        FindHandMadeTextButtons(planted).ShouldBe([new Site(3, "\"X\"")]);
    }

    [Fact]
    public void TheScannerFlagsAHelperThatBuildsOne()
    {
        const string planted = """
            Layout.Node Btn(string label, string action, Action<InputModifier> onClick) =>
                Layout.Builder.Text(label, 12f, c, TextAlign.Center, TextAlign.Center)
                    .Bg(bg).Clickable(new HitResult.ButtonHit(action), onClick);
            """;
        FindHandMadeTextButtons(planted).Select(s => s.HitArgument).ShouldBe(["action"]);
    }

    [Fact]
    public void TheScannerFlagsAHandMadeButtonHeldInALocal()
    {
        const string planted = """
            var node = Layout.Builder.Text(label, 12f, text, TextAlign.Center, TextAlign.Center).Pad(10f, 0f).Bg(fill);
            return node
                .WithTooltip(tip)
                .Follows(new HitResult.ButtonHit(action), _ => click());
            """;
        FindHandMadeTextButtons(planted).Select(s => s.HitArgument).ShouldBe(["action"]);

        const string reassigned = """
            Layout.Node pill;
            pill = Layout.Builder.Text(label, 12f, c).Pad(10f, 4f);
            pill = pill.BgHover(h).Follows(new HitResult.ButtonHit(action), _ => click());
            """;
        FindHandMadeTextButtons(reassigned).Select(s => s.HitArgument).ShouldBe(["action"]);
    }

    [Fact]
    public void TheScannerFlagsAPillMadeInOneBranchAndMadeClickableAfterIt()
    {
        // The shape of CardsView.ChoicePill: the local is built in an if and an else, then made clickable from itself.
        const string planted = """
            Layout.Node pill;
            if (wrap)
            {
                pill = Layout.Builder.Grid(3, a, b, c).Pad(0f, 4f).Bg(fill);
            }
            else
            {
                pill = Layout.Builder.Text(working ? $"{label} …" : label, 12f, textColor, TextAlign.Center).Pad(10f, 4f).WAuto().Bg(fill);
            }
            if (action is not null)
            {
                pill = pill.BgHover(tint?.Hover ?? UiThemes.NeutralNow.Hover).Follows(new HitResult.ButtonHit(action), _ => onClick?.Invoke());
            }
            """;
        FindHandMadeTextButtons(planted).Select(s => s.HitArgument).ShouldBe(["action"]);
    }

    [Fact]
    public void TheScannerPassesALocalThatIsABuilderButton()
    {
        const string planted = """
            var node = Layout.Builder.Button("Go", Layout.ButtonKind.Standard, () => Go(), theme);
            node = node.Follows(new HitResult.ButtonHit("X"), _ => Go());
            """;
        FindHandMadeTextButtons(planted).ShouldBeEmpty();
    }

    [Fact]
    public void TheScannerPassesABuilderButton()
    {
        const string planted = """
            var node = Layout.Builder.Button("Go", Layout.ButtonKind.Standard, () => Go(), theme, hit: new HitResult.ButtonHit("X"));
            var other = Layout.Builder.Icon(kind, 12f, c).Clickable(new HitResult.ButtonHit("Y"), _ => Go());
            var row = Layout.Builder.HStack(a, b).Follows(new HitResult.SlotHit<int>(1), null);
            """;
        FindHandMadeTextButtons(planted).ShouldBeEmpty();
    }
}
