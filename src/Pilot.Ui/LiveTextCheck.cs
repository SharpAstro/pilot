using System.Collections.Immutable;
using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The running GUI's run of <see cref="TextOverlap"/>: every page hands it the nodes it arranged, and it checks them once for each
/// page, size and DPI (a steady window is checked once, never each frame), over a bounded number of text leaves. A page whose rows
/// arrive after its first frame at a size is checked again when its words change, but not oftener than <see cref="MinRecheck"/>,
/// and its numbers do not count as words (a ticking "5s ago" is not a change). A page whose text
/// is drawn over text raises one for-you card on its node, at most one for a page in a run, through <see cref="Send"/>; with
/// nothing to send through (no node connected) it is only <see cref="Log"/>ged.
/// </summary>
internal sealed class LiveTextCheck
{
    /// <summary>Text leaves a check reads: a Markdown word is a leaf, and the long chat at 2880x1814 (DPI 1.5) has 1936, so this holds twice that. The check compares only leaves that can meet vertically, so its cost follows the leaves, not their square; a page with more is checked on its first ones.</summary>
    public const int MaxLeaves = 4000;

    /// <summary>The least time between two checks of a page at the same size and DPI: a change of its words looks again, but never each frame.</summary>
    public static readonly TimeSpan MinRecheck = TimeSpan.FromSeconds(5);

    // Where the last check of each page was: the size is the arranged root's, so a resize or a new DPI is a new check at once; a
    // change of the words on it looks again after MinRecheck: a page's first frame at a size is often empty or loading, and its rows
    // arrive later at the same size.
    private readonly Dictionary<string, (int Width, int Height, float Dpi, int Content, DateTimeOffset At)> _checked = [];
    private readonly HashSet<string> _raised = [];
    // The fault (line, size and DPI) each page last logged: a page whose words change every frame says the same fault once, not at every change.
    private readonly Dictionary<string, string> _logged = [];

    /// <summary>The clock the re-check interval reads; a test moves its own.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>The window's size in pixels, as the chrome last drew it: the card names it beside the page's own, which is the window less the rail and the panel. Null where the host gives none.</summary>
    public (int Width, int Height)? Window { get; set; }

    /// <summary>Who the commands say they are from (the host's: the node shows it on the card's Handled line).</summary>
    public string Who { get; set; } = "gui";

    /// <summary>
    /// Takes the raise command and the page as drawn (null when no <see cref="Capture"/> is set or it drew nothing): the host uploads the
    /// picture and sends the raise with it as the card's attachment (#423). Null where there is no node to tell (the check then only logs).
    /// </summary>
    public Action<CommandRequest, PageImage?>? Send { get; set; }

    /// <summary>Draws the faulty page again for the card, from its arranged nodes at the DPI given; null takes no picture.</summary>
    public Func<ImmutableArray<Layout.ArrangedNode<float>>, float, PageImage?>? Capture { get; set; }

    /// <summary>A line for the console, for every fault found.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>How many pages were checked: what a test reads to see that a steady window is not checked again.</summary>
    public int Checks { get; private set; }

    /// <summary>
    /// A page was rendered: its <paramref name="arranged"/> nodes at <paramref name="dpi"/>. Checks them unless this page was already
    /// checked at this size and DPI, and raises its card on the first fault found on a page this run has not raised one for.
    /// </summary>
    public void Observe(string page, ImmutableArray<Layout.ArrangedNode<float>> arranged, float dpi)
    {
        if (arranged.IsDefaultOrEmpty)
        {
            return;
        }
        var root = arranged[0].Bounds;
        var (width, height) = ((int)MathF.Round(root.Width), (int)MathF.Round(root.Height));
        var now = Time.GetUtcNow();
        var content = 0;
        if (_checked.TryGetValue(page, out var last) && last.Width == width && last.Height == height && last.Dpi == dpi)
        {
            // The same size and DPI: only a change of the words, and not within MinRecheck of the last look, looks again. The words
            // are hashed only then, so a steady page costs nothing per frame beyond this lookup.
            if (now - last.At < MinRecheck)
            {
                return;
            }
            if ((content = Content(arranged)) == last.Content)
            {
                // Unchanged: the look is renewed, so a steady page is hashed once per MinRecheck, not at every frame after the first 5 s.
                _checked[page] = last with { At = now };
                return;
            }
        }
        else
        {
            content = Content(arranged);
        }
        _checked[page] = (width, height, dpi, content, now);
        Checks++;

        var faults = TextOverlap.Faults(arranged, maxLeaves: MaxLeaves);
        if (faults.Count == 0)
        {
            _logged.Remove(page);
            return;
        }
        var dpiText = dpi.ToString("0.##", CultureInfo.InvariantCulture);
        var where = Window is { } window
            ? $"window {window.Width}x{window.Height}, page {width}x{height} at DPI {dpiText}"
            : $"page {width}x{height} at DPI {dpiText}";
        var detail = $"{faults[0].Line}{(faults.Count > 1 ? $" (+{faults.Count - 1} more)" : "")}; {where}";
        if (!_logged.TryGetValue(page, out var said) || said != detail)
        {
            _logged[page] = detail;
            Log?.Invoke($"GUI drew text over text on {page}: {detail}");
        }
        if (Send is null || !_raised.Add(page))
        {
            return;
        }
        // Drawn once per page per run (the raise above is), so the CPU pass costs nothing on a steady window.
        PageImage? image = null;
        try
        {
            image = Capture?.Invoke(arranged, dpi);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log?.Invoke($"GUI could not capture the {page} page for its text-over-text card: {ex.Message}");
        }
        Send(new CommandRequest
        {
            Verb = Verbs.Raise,
            Target = Verbs.NodeTarget,
            Args = ["for-you", $"GUI drew text over text on {page}", detail],
            Who = Who,
        }, image);
    }

    // The words of the text leaves a check reads (the first MaxLeaves), and how many there are: what a page says changes when its
    // rows arrive, and the check must look again at the size it already looked at. Digits are left out of the hash: what ticks on a
    // page ("checked 5s ago", "landed 2m ago") is numbers, and must not count as the page changing.
    private static int Content(ImmutableArray<Layout.ArrangedNode<float>> arranged)
    {
        var hash = new HashCode();
        var leaves = 0;
        foreach (var (node, _) in arranged)
        {
            if (node is Layout.Node.Leaf { Content: Layout.Content.Text { Value.Length: > 0 } text } && !string.IsNullOrWhiteSpace(text.Value))
            {
                foreach (var c in text.Value)
                {
                    if (!char.IsAsciiDigit(c))
                    {
                        hash.Add(c);
                    }
                }
                hash.Add('\n');
                if (++leaves >= MaxLeaves)
                {
                    break;
                }
            }
        }
        hash.Add(leaves);
        return hash.ToHashCode();
    }
}
