using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What the node sets on a flight PR on GitHub: the <c>pilot/review</c> status and the <c>pilot:</c> labels.</summary>
public static class PilotMarks
{
    public const string StatusContext = "pilot/review";

    public const string LabelPrefix = "pilot: ";

    public const string Reviewing = LabelPrefix + "reviewing";

    public const string Changes = LabelPrefix + "changes";

    public const string Passed = LabelPrefix + "passed";

    /// <summary>
    /// A review's verdict is in, and a leg (or, on a PR no flight owns, a fixer, on it or about to start) is making its changes or notes: the PR changes
    /// again before it merges (#1436).
    /// </summary>
    public const string Fixing = LabelPrefix + "fixing";

    /// <summary>A review passed a PR no flight owns and left points, and no fixer is on them (pilot #2021): the node still has them to make, so the PR is not ready to queue.</summary>
    public const string Points = LabelPrefix + "points";

    /// <summary>
    /// A review asked for changes and a leg of the flight finished after its verdict: the findings were answered and no review has read the answer yet
    /// (pilot #469: tianwen #1873 read changes after its fix was pushed, and the owner took it for an open request).
    /// </summary>
    public const string Addressed = LabelPrefix + "addressed";

    public const string Conflicts = LabelPrefix + "conflicts";

    public const string Queued = LabelPrefix + "queued";

    /// <summary>Put on a flight's issue or PR by a person: its starts bypass the Opus cap and the repo hold (still counted as Opus).</summary>
    public const string Priority = LabelPrefix + "priority";

    /// <summary>Put on any open PR by a person to have pilot look at it again, whoever worked on it; the node takes it off once it has.</summary>
    public const string Recheck = LabelPrefix + "recheck";

    /// <summary>The labels the node reads from a person; each is made in a repo when the node labels a flight item there. A later one is added here.</summary>
    public static readonly string[] ReadFromPeople = [Priority, Recheck, Hold, HumanVerification, SiblingSource, SkipReview];

    /// <summary>
    /// Put on a PR by a person: the node does not review it on its own, whatever its repo's review mode. A person's label, so the <c>pilot:</c> label swap
    /// leaves it (see <see cref="LabelsToRemove"/>).
    /// </summary>
    public const string SkipReview = LabelPrefix + "skip-review";

    /// <summary>
    /// The one rule of the <c>pilot:</c> label swap: of the labels a PR carries, the <c>pilot:</c> ones other than <paramref name="label"/> come off, except
    /// <see cref="SkipReview"/>, a person's. <see cref="Recheck"/> still goes, as the recheck consumes it.
    /// </summary>
    public static IEnumerable<string> LabelsToRemove(IEnumerable<string> existing, string label) =>
        existing.Where(l => l.StartsWith(LabelPrefix, StringComparison.Ordinal) && l != label && l != SkipReview).ToArray();

    /// <summary>
    /// The owner's hold on a flight (#771), on its issue only: every node reads it from GitHub on its repo sweep. Never put on a PR,
    /// since a PR's <c>pilot: </c> labels are replaced as a set by a review's label change.
    /// </summary>
    public const string Hold = LabelPrefix + "hold";

    /// <summary>
    /// Put on a design's issue by the node that has the design open for editing (PIL1171), with that node's <see cref="NodeLabel"/>: another node shows the design read only,
    /// 'being edited on &lt;node&gt;'. A new label, because <see cref="Reviewing"/> says a PR is being read and one label must not mean two things.
    /// </summary>
    public const string Editing = DesignLockText.EditingLabel;

    /// <summary>What the comment that says a flight was put on hold starts with, so a sweep finds the newest one pilot wrote.</summary>
    public const string HoldCommentStart = "pilot: on hold";

    /// <summary>What the comment that says a flight was released from its hold starts with: a hold comment older than the newest of these is spent.</summary>
    public const string OffHoldCommentStart = "pilot: off hold";

    /// <summary>Put on a flight's issue by a person: the flight's live behaviour needs a person's check, so its briefs say how to note such checks and the node files each as an issue for the controller.</summary>
    public const string HumanVerification = LabelPrefix + "human verification";

    /// <summary>
    /// Put on a flight's issue by a person: the exception to building on the published packages. The flight's node jobs in a plane
    /// compile the sibling clones' source (<c>UseLocalSiblings=true</c>) and hold them while they build (PIL802).
    /// </summary>
    public const string SiblingSource = LabelPrefix + "sibling source";

    /// <summary>
    /// The prefix of the label that says which node flies an issue or story. Deliberately not starting with
    /// <see cref="LabelPrefix"/> (<c>pilot: </c>), whose labels are a PR's and are replaced as a set: a node label must
    /// survive a review's label change.
    /// </summary>
    public const string NodeLabelPrefix = "pilot node: ";

    /// <summary>
    /// The prefix of a label that says what an issue or story needs of the node that flies it (<c>pilot needs: data/star-removal</c>, #255). Plain like
    /// <see cref="NodeLabelPrefix"/>, not starting with <see cref="LabelPrefix"/>, so a review's label change does not replace it.
    /// </summary>
    public const string NeedsLabelPrefix = "pilot needs: ";

    /// <summary>The need a <c>pilot needs:</c> label names (<c>gpu</c>, <c>data/star-removal=C:/temp/e2</c>), or null when it is no needs label.</summary>
    public static string? NeedOf(string label) =>
        label.StartsWith(NeedsLabelPrefix, StringComparison.Ordinal) && label.Length > NeedsLabelPrefix.Length ? label[NeedsLabelPrefix.Length..].Trim() : null;

    /// <summary>
    /// Put on an issue (or idea) from the Ideas pane to keep it at the top of its section. It is a GitHub label, not node state, so every
    /// node and machine sees it. Deliberately plain, not starting with <see cref="LabelPrefix"/> (<c>pilot: </c>), whose labels are a
    /// PR's and are replaced as a set by a review's label change: a pin must survive that.
    /// </summary>
    public const string Pinned = "pinned";

    /// <summary>
    /// Put on an idea's issue to say it needs a design before it flies. A GitHub label so every node sees it; plain, like <see cref="Pinned"/>,
    /// so a review's label change does not replace it.
    /// </summary>
    public const string NeedsDesign = "needs design";

    /// <summary>Whether <paramref name="labels"/> hold <see cref="NeedsDesign"/> (any case).</summary>
    public static bool IsNeedsDesign(IEnumerable<string>? labels) => labels is not null && labels.Contains(NeedsDesign, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="labels"/> hold <see cref="Pinned"/> (any case).</summary>
    public static bool IsPinned(IEnumerable<string>? labels) => labels is not null && labels.Contains(Pinned, StringComparer.OrdinalIgnoreCase);

    /// <summary>The label for the node with machine prefix <paramref name="code"/>.</summary>
    public static string NodeLabel(string code) => NodeLabelPrefix + code;

    /// <summary>The node code a label names, or null when it is no node label.</summary>
    public static string? NodeOf(string label) =>
        label.StartsWith(NodeLabelPrefix, StringComparison.Ordinal) && label.Length > NodeLabelPrefix.Length ? label[NodeLabelPrefix.Length..].Trim() : null;

    /// <summary>The colour (hex, no #) and description a label is made with in a repo that has none.</summary>
    public static (string Color, string Description) LabelStyle(string label) => NodeOf(label) is not null ? ("1d76db", "the pilot node that flies this item") : label switch
    {
        Reviewing => ("fbca04", "pilot's reviewer is reading this PR"),
        Changes => ("d93f0b", "pilot's review asks for changes"),
        Passed => ("0e8a16", "pilot's review passed on its reviewed head"),
        Fixing => ("e4e669", "pilot is making the changes or notes its review left"),
        Points => ("f9d0c4", "pilot's review passed and left points no fixer is on yet"),
        Addressed => ("bfdadc", "the changes pilot's review asked for were made; no review has read them yet"),
        Conflicts => ("b60205", "this PR conflicts with its base"),
        Queued => ("5319e7", "this PR waits in the merge queue"),
        Recheck => ("1d76db", "ask pilot to look at this PR again"),
        Pinned => ("fbca04", "pinned to the top of its section in pilot's Ideas pane"),
        NeedsDesign => ("c2e0c6", "an idea that needs a design before it flies; pilot starts the design from it"),
        SkipReview => ("cfd3d7", "pilot does not review this PR by itself"),
        Priority => ("e99695", "pilot: its starts bypass the Opus cap and the repo hold"),
        Editing => ("fbca04", "a pilot node has this design open for editing"),
        Hold => ("b60205", "the owner holds this flight: no pilot node acts on it"),
        HumanVerification => ("c5def5", "a person must check this flight's live behaviour; pilot files those checks as issues"),
        SiblingSource => ("bfd4f2", "this flight builds on the sibling clones' source, not the published packages"),
        _ => ("ededed", "set by pilot"),
    };
}
