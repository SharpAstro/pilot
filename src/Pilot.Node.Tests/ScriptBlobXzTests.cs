using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The real xz reader against the system's own tool (System32's tar.exe on Windows, xz elsewhere).</summary>
[Trait("Category", "Slow")] // starts a real process
public sealed class ScriptBlobXzTests
{
    // A .tar.xz of run.sh, ../up.txt and /abs.txt.
    private const string TarXz =
        "/Td6WFoAAATm1rRGAgAhARwAAAAQz1jM4Cf/AJddADkdSfv8+kngR6CL3vd7tArcqlEu8LH659GzgWFaaH+2YiwN5Wv1USRkTYja6yJBcdSgZcXySVidAE0Dz1hpQPekxKpof9RbtXy1RjRvVimxQtOOB8B56Fwtu37ipzeDgDvbdCVAEFYnq4qbiin8x2fSBrIYMdicsjj5lebEtVh0aJdGwFrtzPCNbLuW9g9kw+5ewLhcAAAAALtqAcV4NKD1AAGzAYBQAAA9BI7jscRn+wIAAAAABFla";

    // An xz of plain text, with no tar in it.
    private const string BareXz = "/Td6WFoAAATm1rRGAgAhARYAAAB0L+WjAQAJanVzdCB0ZXh0CgAAABAap6W3WLoRAAEiChUa4WcftvN9AQAAAAAEWVo=";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<ScriptBlob> DecodeAsync(string literal) =>
        new ScriptBlobDecoder(new ProcessXzReader(TimeProvider.System), TimeProvider.System).DecodeAsync(literal, ScriptBlobEncoding.Base64, Ct);

    [Fact]
    public async Task ATarXzIsReadWithItsNamesAsTheyAre()
    {
        var blob = await DecodeAsync(TarXz);

        blob.Whole.ShouldBeTrue(string.Join(" | ", blob.Reasons));
        blob.Files.Select(f => (f.Name, f.Text, f.Outside)).ShouldBe([("run.sh", "echo hello\n", false), ("../up.txt", "up\n", true), ("/abs.txt", "abs\n", true)]);
    }

    [Fact]
    public async Task ADamagedXzAndABareOneAreNotRead()
    {
        var bytes = Convert.FromBase64String(TarXz);

        foreach (var literal in new[] { Convert.ToBase64String(bytes[..(bytes.Length / 2)]), BareXz })
        {
            var blob = await DecodeAsync(literal);

            blob.Whole.ShouldBeFalse();
            blob.Files.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task OutputPastTheLimitEndsTheTool()
    {
        var read = await new ProcessXzReader(TimeProvider.System).ReadAsync(Convert.FromBase64String(TarXz), 100, ScriptBlobDecoder.MaxTime, Ct);

        read.Data.ShouldBeNull();
        read.Problem.ShouldNotBeNull().ShouldContain("more than 100 bytes");
    }
}
