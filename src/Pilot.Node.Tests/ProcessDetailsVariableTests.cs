using System.Diagnostics;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>What the node reads of another process beside its line: one variable of its environment, and the file that it runs.</summary>
public sealed class ProcessDetailsVariableTests
{
    [Fact]
    public void AVariableIsFoundByItsWholeName()
    {
        const string environment = "=C:=C:\\w\0PATH=/bin\0Path2=x\0SCRIPT=pilot review pass \"a=b\"\nend\0EMPTY=\0\0";

        ProcessDetails.VariableIn(environment, "SCRIPT", StringComparison.Ordinal).ShouldBe("pilot review pass \"a=b\"\nend");
        ProcessDetails.VariableIn(environment, "script", StringComparison.OrdinalIgnoreCase).ShouldNotBeNull();
        ProcessDetails.VariableIn(environment, "EMPTY", StringComparison.Ordinal).ShouldBe("");
        ProcessDetails.VariableIn(environment, "PAT", StringComparison.Ordinal).ShouldBeNull();
        ProcessDetails.VariableIn(null, "PATH", StringComparison.Ordinal).ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")] // it starts a real shell
    public async Task ARealProcessShowsItsVariableAndItsFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), "it is not read elsewhere");
        var start = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", "/d /c set /p x=") : new ProcessStartInfo("/bin/sh", ["-c", "read x"]);
        (start.UseShellExecute, start.CreateNoWindow, start.RedirectStandardInput) = (false, true, true);
        var said = "pilot flight review TIA1 pass \"it holds: ä\"\n" + new string('x', 5000);
        start.Environment["PILOT_TEST_SCRIPT"] = said;
        using var process = Process.Start(start).ShouldNotBeNull();
        try
        {
            // A program has its environment once it runs; asked before that, there is none yet.
            await Eventually.Holds(() => ProcessDetails.VariableOf(process.Id, "PILOT_TEST_SCRIPT") is not null, () => "the shell shows no such variable", TestContext.Current.CancellationToken);
            ProcessDetails.VariableOf(process.Id, "PILOT_TEST_SCRIPT").ShouldBe(said);
            ProcessDetails.VariableOf(process.Id, "PILOT_TEST_OTHER").ShouldBeNull();
            Path.GetFileNameWithoutExtension(ProcessDetails.PathOf(process.Id).ShouldNotBeNull()).ShouldBeOneOf("cmd", "sh", "dash", "bash", "busybox");
            Path.IsPathRooted(ProcessDetails.PathOf(process.Id)).ShouldBeTrue();
        }
        finally
        {
            process.StandardInput.Close();
            process.Kill();
        }
    }
}
