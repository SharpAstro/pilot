using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What the untrusted-folder cause card's Trust choice (PIL191) needs of the commander's cause lines: the starts a folder blocks, and whether the
/// trust window is open and the starts wait for the folder to read trusted. Both are read and changed under the cause gate, once each.
/// </summary>
public sealed partial class LegCommander
{
    private CauseLines? UntrustedLinesOf(string folder) =>
        _causes.Values.FirstOrDefault(l => l.Kind == StartCauseKind.UntrustedFolder && l.Folder is { } f
            && string.Equals(Path.TrimEndingDirectorySeparator(f), Path.TrimEndingDirectorySeparator(folder), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    /// <summary>The folders whose trust window was opened and whose starts wait for them to read trusted.</summary>
    internal IReadOnlyList<string> FoldersAwaitingTrust()
    {
        lock (_causeGate)
        {
            Adopt();
            return [.. _causes.Values.Select(l => l is { Kind: StartCauseKind.UntrustedFolder, WindowOpen: true, Folder: { } openFolder } ? openFolder : null).OfType<string>()];
        }
    }

    /// <summary>Says on the folder's open cause card that the trust window is open and the starts follow (or that it no longer is).</summary>
    internal void NoteWindowOpen(string folder, bool open)
    {
        lock (_causeGate)
        {
            Adopt();
            if (UntrustedLinesOf(folder) is not { } lines || lines.WindowOpen == open)
            {
                return;
            }
            lines.WindowOpen = open;
            var card = Verbs.RepoTarget(folder);
            if (state.CardsOf(CardKinds.StartCause, card).FirstOrDefault(c => c.State == CardState.Open) is { } shown)
            {
                state.UpdateCard(shown.Id, CauseTitle(lines), CauseDetail(lines), CauseChoices(lines), null, summary: CauseSummary(lines));
            }
        }
    }

    /// <summary>
    /// The Start again choices of every start the folder blocks, taken once: the window flag is cleared with them, so a later look finds
    /// nothing waiting. The lines stay until each start comes up (<see cref="StartCameUp"/>), which closes the card.
    /// </summary>
    internal IReadOnlyList<CardChoice> TakeBlockedStarts(string folder)
    {
        lock (_causeGate)
        {
            Adopt();
            if (UntrustedLinesOf(folder) is not { } lines)
            {
                return [];
            }
            NoteWindowOpen(folder, false);
            return [.. lines.Starts.Select(b => b.Again).OfType<CardChoice>()];
        }
    }
}
