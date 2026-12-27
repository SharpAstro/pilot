using System.Text;
using DIR.Lib;
using Pilot.Ui;
using SharpAstro.Fonts.Rendering;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// What the faces of <see cref="WindowFonts"/> cost (pilot #2217): a font file is mapped and opened once in a process, so the first character drawn from a
/// face costs a part of its file and never a copy of it, and a mapped file can still be replaced, as an update does while the window, the buddy and the node
/// run. Each test works on its own copy of a face, so no other test in the process has it open. Allocations are the calling thread's alone, so tests run
/// beside these ones do not count.
/// </summary>
public sealed class FontFaceMemoryTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pilot-faces-").FullName;

    private static string Ui => SessionsCapture.FontPath;

    private static string Mono => Path.Combine(Path.GetDirectoryName(Ui) ?? "", "DejaVuSansMono.ttf");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A face stays mapped while the process runs, and not every file system deletes a mapped file: a temp folder left behind fails no test.
        }
    }

    // A copy of a face under this test's folder; the #N of a face of a collection stays on the name.
    private string Copy(string face, string name = "")
    {
        _ = FontFaceId.TryParse(face, out var path, out _);
        var copy = Path.Combine(_dir, name + Path.GetFileName(path));
        File.Copy(path, copy);
        return copy + face[path.Length..];
    }

    private static void Draw(RgbaImageRenderer renderer, FontFallbackResolver fonts, Rune rune) =>
        renderer.DrawText(rune.ToString(), fonts.TryResolveFont(rune).ShouldNotBeNull(), 48f, new RGBAColor32(255, 255, 255, 255),
            new RectInt(new PointInt(96, 96), new PointInt(0, 0)));

    // What the first look-up and drawing of the character allocate through a chain over the UI face and the face, after the same code ran on another face.
    private long Allocated(string ui, string face, Rune rune)
    {
        using var renderer = new RgbaImageRenderer(96, 96);
        Draw(renderer, WindowFonts.Chain(Mono, "", [Copy(Ui, "warm-")]).ShouldNotBeNull(), new Rune('∮'));

        var fonts = WindowFonts.Chain(ui, "", [face]).ShouldNotBeNull();
        Array.Clear(renderer.Surface.Pixels);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Draw(renderer, fonts, rune);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        fonts.TryResolveFont(rune).ShouldBe(face);
        // A draw that drew nothing would allocate little too.
        renderer.Surface.Pixels.ShouldContain(b => b != 0);
        GC.KeepAlive(fonts);
        return allocated;
    }

    // The machine's own faces: a runner with none for the character has nothing to measure.
    [Theory]
    [InlineData("你")]
    [InlineData("한")]
    public void TheFirstCharacterOfAScriptFaceCostsAPartOfItsFile(string character)
    {
        var rune = Rune.GetRuneAt(character, 0);
        var face = FontResolver.ResolveSystemScriptFonts().FirstOrDefault(f => new FontFallbackResolver(Ui, [f]).TryResolveFont(rune) == f);
        if (face is null)
        {
            return;
        }

        var copy = Copy(face);
        _ = FontFaceId.TryParse(copy, out var file, out _);
        var length = new FileInfo(file).Length;
        var allocated = Allocated(Ui, copy, rune);

        output.WriteLine($"{character} {Path.GetFileName(face)}: the file is {length:N0} bytes, {allocated:N0} bytes allocated");
        allocated.ShouldBeLessThan(length / 4);
    }

    // The same where the machine has no script face, over the bundled faces: the monospace one lacks ∮, which the UI face has.
    [Fact]
    public void TheFirstCharacterOfABundledFaceCostsAPartOfItsFile()
    {
        var copy = Copy(Ui);
        var length = new FileInfo(copy).Length;
        var allocated = Allocated(Mono, copy, new Rune('∮'));

        output.WriteLine($"∮ {Path.GetFileName(copy)}: the file is {length:N0} bytes, {allocated:N0} bytes allocated");
        // Half of this small file, so not even one copy of it: its tables are a larger part of it than a script face's are. Measured: 216 KB of 757 KB,
        // and 2.3 MB on DIR.Lib 14.14, which read the file for the look-up and again for the drawing.
        allocated.ShouldBeLessThan(length / 2);
    }

    // ReleaseInstall.Swap renames each file of the install aside and copies the new one to its place while the window, the buddy and the node draw from it.
    [Fact]
    public void AMappedFaceCanBeRenamedAsideAndReplacedByANewFile()
    {
        // Two characters the face has and the monospace one lacks: one asked before the file is replaced, one first asked after.
        var (mono, sans) = (new FontFallbackResolver(Mono, []), new FontFallbackResolver(Ui, []));
        var runes = Enumerable.Range(0x2200, 0x100).Select(c => new Rune(c)).Where(r => sans.CanRender(r) && !mono.CanRender(r)).Take(2).ToArray();
        runes.Length.ShouldBe(2);

        var copy = Copy(Ui);
        var fonts = WindowFonts.Chain(Mono, "", [copy]).ShouldNotBeNull();
        using var renderer = new RgbaImageRenderer(96, 96);
        Draw(renderer, fonts, runes[0]);

        // Windows refuses to overwrite a mapped file, which a face read into memory would allow: without this the rest passes for a face that is not mapped.
        if (OperatingSystem.IsWindows())
        {
            Should.Throw<IOException>(() => File.WriteAllBytes(copy, []));
        }

        File.Move(copy, copy + ".old");
        File.Copy(Ui, copy);

        fonts.TryResolveFont(runes[1]).ShouldBe(copy);
        Array.Clear(renderer.Surface.Pixels);
        Draw(renderer, fonts, runes[1]);
        renderer.Surface.Pixels.ShouldContain(b => b != 0);
    }
}
