using Pilot.Contracts;

namespace Pilot.Gui.Tests;

/// <summary>What a fake chat node answers.</summary>
internal static class ChatPages
{
    /// <summary>
    /// The answer to a read after <paramref name="after"/>, as a node gives it: the feed's whole page with only the entries past
    /// that index. Every other member (PendingQuestion, Choices, Working, Queued, QueuedIds, Asks, Status and the rest) comes back
    /// on each read, because ChatView.Merge takes them from every page: a fake that drops them on a later page clears them at
    /// the follow's next look, which a loaded machine reaches before the test has looked (#1964).
    /// </summary>
    public static ChatPage After(ChatPage page, int after) =>
        page with { Entries = [.. page.Entries.Where(e => e.Index > after)] };
}
