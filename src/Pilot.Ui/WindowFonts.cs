using System.Collections.Concurrent;
using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// The GUI's font set, in one place (PIL1966): the UI face first and the platform's emoji face second, as one <see cref="FontFallbackResolver"/>,
/// so a symbol the UI face lacks (⏸ ⏳ ✋) is drawn from the emoji face by coverage while every glyph the UI face has still comes from it.
/// Built with the plain constructor, not <c>FromRoles</c> with an emoji role: that role sends every rune whose default presentation is emoji
/// (☕ ⚡ ⭐ ✅ ❌) to the emoji face even where the UI face has it, which would move glyphs the window draws today.
/// Measured with PageFrameCostTests: the Flights page's repeat frame is the same with it as without (11.4 ms before, 11.3 ms after at 1400 wide).
/// </summary>
public static class WindowFonts
{
    private static readonly ConcurrentDictionary<(string Ui, string Emoji), FontFallbackResolver> Resolvers = new();

    /// <summary>
    /// The one resolver for this (UI face, emoji face) pair, kept for the process so its per-codepoint cache and the parsed emoji face are shared
    /// by every widget and every chrome; null where the machine has no emoji face or no UI face is named.
    /// </summary>
    public static FontFallbackResolver? Resolver(string? uiFace, string? emojiFace) =>
        string.IsNullOrEmpty(uiFace) || string.IsNullOrEmpty(emojiFace)
            ? null
            : Resolvers.GetOrAdd((uiFace, emojiFace), static key => new FontFallbackResolver(key.Ui, [key.Emoji]));

    /// <summary>The resolver for <paramref name="uiFace"/> over the emoji face <see cref="FontResolver.ResolveEmojiFont"/> finds, or null where there is none.</summary>
    public static FontFallbackResolver? For(string? uiFace) => Resolver(uiFace, FontResolver.ResolveEmojiFont());
}
