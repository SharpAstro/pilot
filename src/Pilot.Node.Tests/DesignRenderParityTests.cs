using System.Security.Cryptography;
using Pilot.Node.Designs;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1703: the seven designs on the DE1 store, drawn and checked again from fixtures under <c>Fixtures/Designs/Parity/&lt;id&gt;/</c>, must come out
/// as they did when the hashes were recorded: DIR.Lib 11.112 drawing with SharpAstro.Fonts 2.0.1201 (the hinter that moves no glyph point along x, pilot #1628; DIR.Lib 11.124 carries Fonts 2.0.1411, the same code), so the font must match on both sides. The check lines equal <c>check.txt</c> and each PNG's SHA-256 (of the file bytes
/// <see cref="DesignChecker.Render"/> writes) equals its line in <c>renders.sha256</c>, with no PNG missing or extra. Setting the environment variable
/// <c>PILOT_RECORD_DESIGN_PARITY=1</c> writes <c>check.txt</c> and <c>renders.sha256</c> into the source fixture folders instead of asserting; a changed
/// hash is never re-recorded to make this pass, since the point is that a DIR.Lib bump leaves every design's render byte-identical.
/// The exceptions are changes the library meant and names, renewed once both versions were drawn and every changed pixel was accounted for: <c>home.png</c> of
/// tianwen-2550 with DIR.Lib 14.6 (#2059), and five pictures of tianwen-1640 with 14.11, whose text fields stood a pixel below or right of their row
/// when it began between two pixels, and stand in it since 14.9 (#2192).
///
/// What this proves: DIR.Lib 11.112 to 11.124 draws every design byte-identically on one font. The hashes were recorded on 11.112 with SharpAstro.Fonts 2.0.1201
/// (commit 6a51b415, made before the pin change) and come out equal to the 11.124 ones. What it does not prove, and what changes on DE1: before this flight the
/// live node drew designs with Fonts 2.0.1171 (11.112's dependency; only Pilot.Ui took 2.0.1201), and after it draws with 2.0.1411, the v40-style hinter the GUI
/// uses (pilot #1628). So every design with text is redrawn on DE1 once the node updates, and its renders are not byte-identical to the ones stored there.
/// </summary>
public sealed class DesignRenderParityTests
{
    public const string RecordVariable = "PILOT_RECORD_DESIGN_PARITY";

    public static TheoryData<string> Designs() =>
    [
        "DSN-1", "DSN-2", "DSN-3", "DSN-5",
        "GH-SharpAstro-pilot-1358", "GH-SharpAstro-tianwen-1640", "GH-SharpAstro-tianwen-2550",
    ];

    [Theory]
    [MemberData(nameof(Designs))]
    public void ADesignRendersAndChecksAsRecorded(string id)
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Designs", "Parity", id);
        var prototype = Path.Combine(fixture, "prototype.json");
        File.Exists(prototype).ShouldBeTrue(prototype);

        var problems = DesignChecker.Problems(prototype);
        var document = DesignChecker.Load(prototype, out var loadProblems);
        document.ShouldNotBeNull(string.Join("; ", loadProblems));
        var folder = Path.Combine(Path.GetTempPath(), "design-parity-" + Guid.NewGuid().ToString("N"));
        try
        {
            DesignChecker.Render(document, folder, "parity");
            var hashes = Directory.EnumerateFiles(folder, "*.png")
                .Select(f => (Name: Path.GetFileName(f), Hash: Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f)))))
                .OrderBy(h => h.Name, StringComparer.Ordinal)
                .Select(h => $"{h.Hash}  {h.Name}")
                .ToArray();

            if (Environment.GetEnvironmentVariable(RecordVariable) == "1")
            {
                var source = Path.Combine(SourceRoot(), "src", "Pilot.Node.Tests", "Fixtures", "Designs", "Parity", id);
                File.WriteAllText(Path.Combine(source, "check.txt"), string.Concat(problems.Select(p => p + "\n")));
                File.WriteAllText(Path.Combine(source, "renders.sha256"), string.Concat(hashes.Select(h => h + "\n")));
                return;
            }

            Lines(Path.Combine(fixture, "check.txt")).ShouldBe(problems, "the check lines of " + id);
            Lines(Path.Combine(fixture, "renders.sha256")).ShouldBe(hashes, "the PNG hashes of " + id);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    private static string[] Lines(string file) => File.Exists(file)
        ? File.ReadAllText(file).Split('\n', StringSplitOptions.RemoveEmptyEntries)
        : throw new FileNotFoundException("not recorded: " + file);

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Pilot.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("no folder holding src/Pilot.slnx above the test's directory");
    }
}
