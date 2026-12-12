using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// The Flights page's band of PR review and review-fix rounds the node runs outside a flight (pilot #1007).
internal sealed partial class FlightsView<TSurface>
{
    private const float RoundRowHeight = 28f;
    private const float RoundPrWidth = 170f;
    private const float RoundRoundWidth = 64f;
    private const float RoundSessionWidth = 170f;
    private const float RoundStateWidth = 150f;
    private const float RoundNodeWidth = 64f;
    private const float RoundButtonHeight = 24f;
    // How many characters of a session name the button holds before it ends in an ellipsis.
    // Cuts by character count; the layout's own ellipsis is the backstop for wide glyphs or a narrow cell, and the whole name is the tooltip.
    private const int RoundSessionFits = 17;

    /// <summary>The most rounds the band draws under the flights, so a long list cannot push the flights off the page.</summary>
    internal const int MaxRoundRows = 6;

    /// <summary>One row for each round, under a label naming them; null when there are none.</summary>
    private Layout.Node? RoundsBand(FlightsScreen screen)
    {
        if (screen.Rounds.Count == 0)
        {
            return null;
        }
        var rows = new List<Layout.Node>
        {
            Layout.Builder.Text($"PR rounds the node runs · {screen.Rounds.Count}", 12f, Faint).RowH(22f),
        };
        var marked = screen.Rounds.Any(r => r.Node is not null);
        var shown = Math.Min(screen.Rounds.Count, MaxRoundRows);
        for (var i = 0; i < shown; i++)
        {
            rows.Add(RoundRow(screen.Rounds[i], i, marked));
        }
        if (shown < screen.Rounds.Count)
        {
            var more = screen.Rounds.Count - shown;
            rows.Add(Layout.Builder.Text($"and {more} more round{(more == 1 ? "" : "s")}, in pilot status", 12f, Faint).RowH(22f));
        }
        return Layout.Builder.VStack([.. rows]).Pad(Gutter, 6f).WStar().HAuto();
    }

    private Layout.Node RoundRow(PrRoundLine round, int index, bool marked)
    {
        var cells = new List<Layout.Node>();
        if (marked)
        {
            cells.Add(Layout.Builder.Text(round.Node?.Name ?? "", 13f, Body).WFixed(RoundNodeWidth).RowH(RoundRowHeight));
        }
        cells.Add(Layout.Builder.Text(round.Pr, 13f, Bright).WFixed(RoundPrWidth).RowH(RoundRowHeight));
        cells.Add(Whole(Layout.Builder.Text(round.Title, 13f, Body).RowH(RoundRowHeight), round.Title, 0).WStar());
        cells.Add(Layout.Builder.Text(round.Round, 13f, Body).WFixed(RoundRoundWidth).RowH(RoundRowHeight));
        cells.Add(SessionCell(round));
        cells.Add(Layout.Builder.Text(round.State, 13f, round.Fixing ? Held : Flying).WFixed(RoundStateWidth).RowH(RoundRowHeight));
        var row = Layout.Builder.HStack([Layout.Builder.Spacer().Bg(round.Fixing ? Held : Flying).WFixed(ListTable.StripeWidth).HStar(), .. cells])
            .WithGap(8f)
            .Bg((index & 1) == 1 ? RowAltBg : PanelBg)
            .BgHover(RowHoverBg)
            .WithTooltip(round.Whole)
            .RowH(RoundRowHeight);
        // Its PR's row on the Pull requests page, where the host has that page and the node lists the PR.
        var pr = PrRef.Parse(round.Pr);
        if (OnPullRequest is { } open && pr is not null && PullRequestLinks.Lists(PullRequests, pr))
        {
            row = row.Follows(new HitResult.ButtonHit($"round:{round.Node?.Key}:{round.Pr}"), _ => open(pr.Repo, pr.Number));
        }
        return row;
    }

    // The session doing the round: a button naming it that opens its transcript, as a flight's session link does; plain text where the node
    // has no such session row (or the host cannot open one). The button's own hit is the topmost region, so a press on it never reaches the row's PR hit.
    private Layout.Node SessionCell(PrRoundLine round)
    {
        if (round.SessionRow is not { } session || OnSession is not { } open)
        {
            return Whole(Layout.Builder.Text(round.Session, 13f, Body).WFixed(RoundSessionWidth).RowH(RoundRowHeight), round.Session, 0);
        }
        var shown = CardsView<TSurface>.Ellipsize(round.Session, RoundSessionFits);
        var button = Layout.Builder.Button(shown, Layout.ButtonKind.Standard, () => open(session, round.Node), UiThemes.Current,
            tooltip: round.Session, hit: new HitResult.ButtonHit($"round:{round.Node?.Key}:{round.Pr}:session:{session.Id}"));
        // In the middle of the row, whatever the button's own height.
        return Layout.Builder.VStack(Layout.Builder.Spacer().HStar(), button.HFixed(RoundButtonHeight), Layout.Builder.Spacer().HStar()).WFixed(RoundSessionWidth).RowH(RoundRowHeight);
    }
}
