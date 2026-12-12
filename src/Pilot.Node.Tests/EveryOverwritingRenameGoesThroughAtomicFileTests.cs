using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A file written beside its target and renamed over it is put in place through <c>AtomicFile.Replace</c>, which tries the rename again while
/// Windows refuses it because something holds the target open for a moment. A bare <c>File.Move(..., overwrite: true)</c> fails on the first
/// refusal: pilot#1250 threw a design update that way, and pilot#1787 lost a click's setting in the cat's settings file while the Settings
/// pane's own watcher was reading it (<c>DesktopCatSectionTests</c> failed on windows-latest). This reads every project under src, the GUI's
/// included, so the next writer cannot forget. It matches the named form (<c>overwrite: true</c>), a positional trailing <c>true</c>, <c>MoveTo</c>
/// with a bool and <c>File.Replace</c>; any <c>overwrite:</c> argument counts, whatever its value. Each allowed file is allowed exactly one such
/// rename, so a second one added beside it is seen. A positional trailing argument that is a variable rather than a literal <c>true</c> is not
/// matched, as no regex can tell it from another bool.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class EveryOverwritingRenameGoesThroughAtomicFileTests
{
    /// <summary>The files that may rename over a target themselves, each with why.</summary>
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        ["Pilot.Contracts/AtomicFile.cs"] = "the one place the rename is made, inside its retry",
        ["Pilot.Contracts/RollingLog.cs"] = "a log's roll, not an atomic write: it runs under the log's lock, where a retry's wait would hold every writer, "
            + "and a refused roll loses only that batch of lines",
        ["Pilot.Node/Sessions/ClaudeTrust.cs"] = "File.Replace keeps the old file as .pilot-bak and re-checks the file's hash first, a swap of Claude's own file that is not a plain atomic write",
    };

    private static readonly Regex OverwritingMove = new(
        @"((?<!\w)File\.Move\s*\([^;]*(overwrite\s*:|,\s*true\s*\))|\.MoveTo\s*\([^;]*(overwrite\s*:|,\s*true\s*\))|(?<!\w)File\.Replace\s*\()",
        RegexOptions.Compiled);

    /// <summary>
    /// A comment, whole-line or trailing (a doc comment's cref names <c>File.Replace(...)</c> without calling it), is not code. A string literal is
    /// matched first and kept, so a <c>//</c> inside one (a URL) does not cut the code after it.
    /// </summary>
    private static readonly Regex StringOrComment = new(@"""(?:[^""\\\r\n]|\\.)*""|//[^\r\n]*", RegexOptions.Compiled);

    private static string StripComments(string source) =>
        StringOrComment.Replace(source, m => m.Value.StartsWith("//", StringComparison.Ordinal) ? "" : m.Value);

    [Theory]
    [InlineData("var x = 1; // File.Move(a, b, overwrite: true);", 0)]
    [InlineData("// File.Replace(a, b, null);", 0)]
    [InlineData("File.Move(a, b, overwrite: true); // why", 1)]
    [InlineData("var u = \"http://x\"; File.Move(a, b, overwrite: true);", 1)]
    [InlineData("var s = \"a\\\"// b\"; File.Move(a, b, overwrite: true);", 1)]
    public void ATrailingCommentIsNotCode(string source, int renames) =>
        OverwritingMove.Matches(StripComments(source)).Count.ShouldBe(renames);

    [Fact]
    public void NoFileUnderSrcRenamesOverATargetExceptThroughAtomicFile()
    {
        var src = CardKindTests.Src.Value;
        var sep = Path.DirectorySeparatorChar;
        var found = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}"))
            .Select(f => (File: Path.GetRelativePath(src, f).Replace('\\', '/'), Source: File.ReadAllText(f)))
            .Where(f => !f.File.Split('/')[0].EndsWith(".Tests", StringComparison.Ordinal))
            .Select(f => (f.File, Count: OverwritingMove.Matches(StripComments(f.Source)).Count))
            .Where(f => f.Count > 0)
            .ToList();
        var names = found.Select(f => f.File).ToList();

        names.Except(Allowed.Keys).ShouldBeEmpty("an overwriting File.Move, MoveTo or File.Replace outside AtomicFile: put the file in place with AtomicFile.Replace");
        // An allowance nothing needs any more is taken out, so the list stays the truth.
        Allowed.Keys.Except(names).ShouldBeEmpty("an allowed file no longer renames over a target: remove it from Allowed");
        // An allowance is for the one rename it names, not for another beside it.
        found.Where(f => f.Count != 1).ShouldBeEmpty("an allowed file renames over a target more than once: only the one rename is allowed, put the others through AtomicFile.Replace");
    }

    /// <summary>The GUI's three writers named in pilot#1787 use it, so a regression there is named by file and not only by count.</summary>
    [Theory]
    [InlineData("Pilot.Ui/BuddySettings.cs", 2)]
    [InlineData("Pilot.Ui/GuiSettingsFile.cs", 1)]
    [InlineData("Pilot.Contracts/HeldGrantFile.cs", 1)]
    public void TheWritersOfPilot1787PutTheirFileInPlaceThroughAtomicFile(string file, int writers)
    {
        var source = File.ReadAllText(Path.Combine(CardKindTests.Src.Value, file));
        Regex.Matches(source, @"AtomicFile\.Replace\(").Count.ShouldBe(writers);
    }
}
