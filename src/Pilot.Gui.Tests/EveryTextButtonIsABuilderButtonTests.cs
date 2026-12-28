using Shouldly;
using Xunit;
using DIR.Lib.Testing;

namespace Pilot.Gui.Tests;

/// <summary>
/// A text button is <c>Layout.Builder.Button</c> (DIR.Lib's one look), never a <c>Builder.Text</c> leaf made clickable with a
/// <c>HitResult.ButtonHit</c>: a hand-made one has its own height, font and padding, so two side by side differ. PIL1288.
/// <para>
/// The scan is DIR.Lib.Testing's <c>HandMadeTextButtonScan</c> (SharpAstro/DIR.Lib#395, PIL1735); the copy of tianwen's scanner that
/// lived here is gone, with its planted-scanner tests, which are DIR.Lib's now. Only the list below, the project names and the
/// source root stay in pilot.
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
        ("CardsView.cs", "$\"card:{card.Id}:job\"", LINK),
        ("ScriptCodeView.cs", "$\"card:{cardId}:decoded:{part}\"", FOLD),
        ("CardsView.cs", "$\"{key}:commit:{commit.Key}\"", LINK),
        ("CardsView.cs", "$\"{key}:idea:{link.Text}\"", LINK),
        ("CardsView.cs", "\"cards:handled\"", FOLD),
        ("CardsView.cs", "action", TINT),
        ("CardsView.cs", "\"watchtower:rc\"", LINK),
        ("DesignsView.cs", "\"designs:versions\"", CHIP),
        ("FleetPages.cs", "action", FOLD),
        ("FleetView.cs", "$\"fleet:{line.Where}:waiting\"", LINK),
        ("FlightsView.Archive.cs", "ArchivedHit", LINK),
        ("FlightsView.LegBlock.cs", "$\"flight:{line.Code}:wait:{item.Code}\"", LINK),
        ("FlightsView.Detail.cs", "$\"subtask:{code}:{leg}\"", LINK),
        ("FlightsView.Layout.cs", "action", LINK),
        ("FlightsView.Drag.cs", "\"flights:drag:\" + DragKeyOf(line)", GLYPH),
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
        ("ReposView.cs", "$\"repo:{clone.Key}:new-flight\"", LINK),
        ("ReposView.cs", "$\"repo:{line.Key}:prs\"", LINK),
        ("ReposView.cs", "$\"repo:{repo.Key}:flight:{code}\"", LINK),
        ("ReposView.cs", "$\"repo:{repo.Key}:session:{line.Key}\"", LINK),
        ("OutcomeBand.cs", "clearHit", GLYPH),
        ("SettingsView.Groups.cs", "action", FOLD),
        ("TerminalRail.cs", "Action(k.Page)", ROW),
        ("TranscriptEntryView.cs", "$\"transcript:fold:{entry.Index}\"", FOLD),
        ("TranscriptEntryView.cs", "action", LINK),
        ("TranscriptPane.cs", "\"transcript:agents\"", CHIP),
    ];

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

    private static Dictionary<string, int> Allowed() => HandMadeTextButtonScan.Tally(NotAButtonSites.Select(e => (e.File, e.Hit)));

    private static Dictionary<string, int> Counts() => HandMadeTextButtonScan.CountSites(HandMadeTextButtonScan.SourceFiles(SourceRoot(), Projects));

    [Fact]
    public void NoTextButtonIsMadeByHandOutsideTheList() =>
        HandMadeTextButtonScan.Unlisted(Counts(), Allowed()).ShouldBeEmpty(
            "a Builder.Text leaf is made clickable with a ButtonHit. Use Layout.Builder.Button, or, if it is not a text button "
            + "(a list row, a glyph mark, a tinted pill DIR.Lib has no look for), list it in NotAButtonSites with the reason.");

    [Fact]
    public void NoListedEntryIsStale() =>
        HandMadeTextButtonScan.Stale(Counts(), Allowed()).ShouldBeEmpty(
            "lower or delete these entries: the work they stood for is done, and the list may only shrink");

    [Fact]
    public void EveryNotAButtonEntrySaysWhy() =>
        NotAButtonSites.Where(e => e.Why.Length < 12).ShouldBeEmpty("every NotAButtonSites entry says why it is not a button");
}
