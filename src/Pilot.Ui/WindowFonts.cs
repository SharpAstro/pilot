using System.Collections.Concurrent;
using System.Collections.Immutable;
using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// The GUI's font set, in one place (PIL1966): the UI face first and the platform's emoji face second, as one <see cref="FontFallbackResolver"/>,
/// so a symbol the UI face lacks (⏸ ⏳ ✋) is drawn from the emoji face by coverage while every glyph the UI face has still comes from it.
/// Built with the plain constructor, not <c>FromRoles</c> with an emoji role: that role sends every rune whose default presentation is emoji
/// (☕ ⚡ ⭐ ✅ ❌) to the emoji face even where the UI face has it, which would move glyphs the window draws today.
/// Measured with PageFrameCostTests: the Flights page's repeat frame is the same with it as without (11.4 ms before, 11.3 ms after at 1400 wide).
/// <para>
/// After those two come the machine's own faces for the rest: its symbol face (⎿ ⧉), then its faces for other scripts, Chinese first. A character no
/// face has is drawn as nothing at all, not as a box, so Chinese typed into the chat left the box and the sent row empty. A face is opened the first time a
/// character is looked for in it: its file is mapped, not read, and that one face serves the look-up and the drawing for the whole process (DIR.Lib 14.15).
/// The symbol face is asked before the script faces, so that a symbol it has is drawn from it and opens none of them.
/// A control character is asked of the UI face alone (DIR.Lib 14.12), so a tab in a tool's output opens no other face.
/// </para>
/// </summary>
public static class WindowFonts
{
    private static readonly ConcurrentDictionary<(string Ui, string Emoji), FontFallbackResolver?> Resolvers = new();

    private static readonly ConcurrentDictionary<string, FontFallbackResolver?> WithThePlatformsEmoji = new();

    // The symbol face of each platform: only an installed one is used, and a name that is not costs nothing.
    private static readonly string[] SymbolFamilies = ["Segoe UI Symbol", "Apple Symbols", "Noto Sans Symbols 2", "Noto Sans Symbols"];

    // The machine's faces for what neither the UI face nor the emoji face has, in the order they are asked, and what the log says of them. To find a face by
    // its name, the names in every installed font file are read once a process: some 30 ms, more where the disk's cache is cold.
    private static readonly Lazy<(ImmutableArray<string> Faces, string Said)> Machine = new(static () =>
    {
        try
        {
            ImmutableArray<string> faces = [.. SymbolFamilies.Select(FontResolver.ResolveInstalledFont).OfType<string>().Where(f => f.Length > 0), .. FontResolver.ResolveSystemScriptFonts()];
            return (faces, faces.IsEmpty
                ? "no symbol or script face is installed: Chinese and other text the UI face lacks stays blank"
                : $"symbols and other scripts are drawn from {string.Join(", ", faces.Select(f => Path.GetFileName(f)))}");
        }
        // A folder of fonts that cannot be read costs those characters, not the window.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], $"the installed fonts could not be read, so Chinese and other text the UI face lacks stays blank: {ex.Message}");
        }
    });

    /// <summary>
    /// Finds the machine's faces, and says for the log which they are. A program calls it on another thread as it starts, since the first widget that is
    /// given its font waits for them: a chain never changes under a page that was measured with it.
    /// </summary>
    public static string Find() => Machine.Value.Said;

    /// <summary>
    /// The one resolver for this (UI face, emoji face) pair, kept for the process so its per-codepoint cache and the parsed faces are shared
    /// by every widget and every chrome; null where no UI face is named or the machine has no face beside it.
    /// </summary>
    public static FontFallbackResolver? Resolver(string? uiFace, string? emojiFace) =>
        string.IsNullOrEmpty(uiFace)
            ? null
            : Resolvers.GetOrAdd((uiFace, emojiFace ?? ""), static key => Chain(key.Ui, key.Emoji, Machine.Value.Faces));

    /// <summary>The resolver for <paramref name="uiFace"/> over the emoji face <see cref="FontResolver.ResolveEmojiFont"/> finds, or null where there is none.</summary>
    public static FontFallbackResolver? For(string? uiFace) =>
        string.IsNullOrEmpty(uiFace) ? null : WithThePlatformsEmoji.GetOrAdd(uiFace, static ui => Resolver(ui, FontResolver.ResolveEmojiFont()));

    /// <summary>A resolver over these faces in this order; the ones that are not on disk are left out, and with none left there is no resolver.</summary>
    internal static FontFallbackResolver? Chain(string uiFace, string emojiFace, IEnumerable<string> others)
    {
        var resolver = new FontFallbackResolver(uiFace, [emojiFace, .. others]);
        return resolver.HasFallbacks ? resolver : null;
    }
}
