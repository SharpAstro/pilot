using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>What a script or a line of one is shown as (#2127): runs by their kind and size, long lines cut, everything else untouched.</summary>
public sealed class ScriptTextTests
{
    private static string Base64(int characters, int seed = 1)
    {
        var bytes = new byte[characters / 4 * 3];
        new Random(seed).NextBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    [Fact]
    public void ARunOfTheBoundaryLengthIsReplacedAndOneShorterIsNot()
    {
        var shorter = Base64(200)[..199];
        ScriptText.Collapse($"x '{shorter}' y").ShouldBe($"x '{shorter}' y");
        ScriptText.Collapse($"x '{Base64(200)}' y").ShouldBe("x '‹base64, 200 characters›' y");
    }

    [Fact]
    public void TheKindIsSaidAndOnlyTheRunIsReplaced()
    {
        var hex = Convert.ToHexString(new byte[150]);
        ScriptText.Collapse($"h={hex};").ShouldBe("h=‹hex, 300 characters›;");
        var url = Base64(400).Replace('+', '-').Replace('/', '_');
        ScriptText.Collapse($"u=\"{url}\"").ShouldBe("u=\"‹base64url, 400 characters›\"");
        ScriptText.Collapse($"tool --data={Base64(400)} && rm -rf build").ShouldBe("tool --data=‹base64, 400 characters› && rm -rf build");
    }

    [Fact]
    public void TwoRunsOnOneLineAreEachReplaced()
    {
        ScriptText.Collapse($"a {Base64(240, 1)} b {Base64(400, 2)} c")
            .ShouldBe("a ‹base64, 240 characters› b ‹base64, 400 characters› c");
    }

    [Fact]
    public void AWrappedBlockIsOneMarkerAndTheLinesRoundItStay()
    {
        var wrapped = Base64(76 * 6).Chunk(76).Select(c => new string(c)).ToArray();
        var script = string.Join('\n', ["base64 -d > job.zip <<'EOF'", .. wrapped, "EOF", "./job.sh"]);
        ScriptText.Collapse(script).ShouldBe("base64 -d > job.zip <<'EOF'\n‹base64, 456 characters›\nEOF\n./job.sh");

        var shown = ScriptText.Show(script, 9);
        shown.Rows.Select(r => (r.First, r.Last)).ShouldBe([(1, 1), (2, 7), (8, 8), (9, 9)]);
        shown.HiddenCharacters.ShouldBe(456);
    }

    [Fact]
    public void ThreeEncodedLinesAreNotABlock()
    {
        var three = string.Join('\n', Base64(76 * 3).Chunk(76).Select(c => new string(c)));
        ScriptText.Collapse(three).ShouldBe(three);
    }

    [Fact]
    public void ALongPathOrAListOfThemIsNotARun()
    {
        var path = "/" + string.Join('/', Enumerable.Range(0, 30).Select(i => $"src_dir-{i}"));
        path.Length.ShouldBeGreaterThan(ScriptText.RunLength);
        ScriptText.Collapse($"ls {path}").ShouldBe($"ls {path}");
        var list = string.Join('\n', Enumerable.Range(0, 6).Select(i => $"src/Pilot_Node/Flights/Script_Gate-part_{i}/more/of/it"));
        ScriptText.Collapse(list).ShouldBe(list);
    }

    [Fact]
    public void ALongLineKeepsItsHeadAndTailAndSaysItsLength()
    {
        var line = "pwsh -Command \"" + string.Concat(Enumerable.Repeat("Write-Host hello; ", 100)) + "\"; ./job.ps1";
        var cut = ScriptText.CutLine(line);
        cut.ShouldStartWith("pwsh -Command \"Write-Host");
        cut.ShouldEndWith("./job.ps1");
        cut.ShouldContain($"‹… line of {line.Length:N0} characters, cut …›");
        cut.Length.ShouldBeLessThan(300);
        ScriptText.Cut(line).Hidden.ShouldBe(line.Length - 140);
    }

    [Fact]
    public void TextAlreadyShortenedIsLeftAsItIs()
    {
        var collapsed = ScriptText.Collapse($"x {Base64(400)}");
        ScriptText.Collapse(collapsed).ShouldBe(collapsed);
        var words = string.Concat(Enumerable.Repeat("word ", 40)) + Base64(400) + new string(' ', 1) + string.Concat(Enumerable.Repeat("more ", 40));
        var cut = ScriptText.CutLine(words);
        ScriptText.CutLine(cut).ShouldBe(cut);
    }

    [Fact]
    public void ACutNeverEndsInsideAMarker()
    {
        for (var before = 60; before < 140; before++)
        {
            var cut = ScriptText.CutLine($"{new string('.', before)}{Base64(400)}{new string('.', 200)}");
            cut.Count(c => c == '‹').ShouldBe(cut.Count(c => c == '›'), cut);
            ScriptText.CutLine(cut).ShouldBe(cut);
        }
    }

    [Fact]
    public void AShortScriptIsShownWholeAndALongOneInItsWindow()
    {
        var shown = ScriptText.Show("a\r\nb\r\n", 2);
        shown.Rows.Select(r => r.Text).ShouldBe(["a", "b"]);
        shown.HiddenCharacters.ShouldBe(0);
        var lines = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"echo {i}"));
        var window = ScriptText.Show(lines, 50);
        (window.LinesBefore, window.Rows.Count, window.LinesAfter).ShouldBe((39, 40, 21));
        window.HiddenCharacters.ShouldBeGreaterThan(0);
    }
}
