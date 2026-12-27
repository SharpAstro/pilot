using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Which process is the shared compiler server and what counts as a build that may be its client (pilot #2164), over real command lines.</summary>
public sealed class CompilerServerTests
{
    private static readonly DateTimeOffset Began = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);

    private const string Dotnet = @"""C:\Program Files\dotnet\dotnet.exe""";
    private const string MsBuildWorker = @"""C:\Program Files\dotnet\dotnet.exe"" ""C:\Program Files\dotnet\sdk\10.0.302\MSBuild.dll"" /nologo /nodemode:1 /nodeReuse:false";

    [Theory]
    [InlineData("VBCSCompiler.exe", @"""C:\sdk\Roslyn\bincore\VBCSCompiler.exe"" -pipename:qd8bAHHkPqoN", true)]
    [InlineData("VBCSCompiler", "/usr/share/dotnet/sdk/VBCSCompiler -pipename:qd8bAHHkPqoN", true)]
    [InlineData("dotnet.exe", Dotnet + @" ""C:\Program Files\dotnet\sdk\10.0.302\Roslyn\bincore\VBCSCompiler.dll"" -pipename:abc", true)]
    [InlineData("dotnet", "dotnet exec /usr/share/dotnet/sdk/8.0.100/Roslyn/bincore/VBCSCompiler.dll -pipename:abc", true)]
    [InlineData("dotnet.exe", "dotnet build", false)]
    [InlineData("dotnet.exe", null, false)]
    [InlineData("spinner.exe", "spinner.exe VBCSCompiler.dll", false)]
    public void The_compiler_server_is_known_by_its_image_or_its_dll(string name, string? commandLine, bool server) =>
        CompilerServer.Is(name, () => commandLine).ShouldBe(server);

    [Theory]
    [InlineData("dotnet.exe", Dotnet + @" build src\Pilot.slnx -c Release", true)]
    [InlineData("dotnet.exe", "dotnet publish -c Release", true)]
    [InlineData("dotnet.exe", "dotnet msbuild /t:Build", true)]
    [InlineData("dotnet.exe", "dotnet test Pilot.Node.Tests -c Release", true)]
    [InlineData("dotnet.exe", "dotnet test Pilot.Node.Tests -c Release --no-build", false)]
    [InlineData("dotnet.exe", "dotnet run --project MCPs/ProjectsAdminMCP", true)]
    [InlineData("MSBuild.exe", "MSBuild.exe Pilot.slnx /m", true)]
    [InlineData("MSBuild.exe", "MSBuild.exe /nologo /nodemode:8", false)]
    [InlineData("dotnet.exe", MsBuildWorker, false)]
    [InlineData("dotnet.exe", null, false)]
    [InlineData("python.exe", "python build.py dotnet build", false)]
    [InlineData("csc.exe", "csc.exe @out.rsp", true)]
    [InlineData("vbc.exe", null, true)]
    [InlineData("dotnet.exe", Dotnet + @" exec ""C:\sdk\Roslyn\bincore\csc.dll"" @out.rsp", true)]
    [InlineData("dotnet", "dotnet /usr/share/dotnet/sdk/Roslyn/bincore/vbc.dll @out.rsp", true)]
    [InlineData("dotnet.exe", "dotnet app.cs", true)]
    [InlineData("dotnet.exe", "dotnet app.cs --no-build", false)]
    public void A_build_is_alive_by_its_command_line(string name, string? commandLine, bool alive) =>
        Alive((100, 1, name, Began, commandLine)).ShouldBe(alive);

    [Theory]
    [InlineData("conhost.exe", null, true)]
    [InlineData("MSBuild.exe", "MSBuild.exe /nologo /nodemode:8", true)]
    [InlineData("dotnet.exe", MsBuildWorker, true)]
    [InlineData("csc.exe", "csc.exe @out.rsp", true)]
    [InlineData("VBCSCompiler.exe", "VBCSCompiler.exe -pipename:abc", true)]
    [InlineData("ProjectsAdminMCP.exe", "ProjectsAdminMCP.exe", false)]
    [InlineData("dotnet.exe", "dotnet exec ProjectsAdminMCP.dll", false)]
    [InlineData("testhost.exe", "testhost.exe --port 5", false)]
    public void A_run_is_past_its_build_once_it_has_a_child_that_is_no_build_tool(string child, string? childLine, bool stillBuilding) =>
        Alive((100, 1, "dotnet.exe", Began, "dotnet run --project x"), (101, 100, child, Began.AddSeconds(5), childLine)).ShouldBe(stillBuilding);

    [Theory]
    [InlineData("conhost.exe", null, true)]
    [InlineData("app.exe", "app.exe", false)]
    public void A_dotnet_file_run_is_past_its_build_like_a_dotnet_run(string child, string? childLine, bool stillBuilding) =>
        Alive((100, 1, "dotnet.exe", Began, "dotnet app.cs"), (101, 100, child, Began.AddSeconds(5), childLine)).ShouldBe(stillBuilding);

    [Fact]
    public void A_process_older_than_a_run_is_not_its_child()
    {
        // The pid of a parent that ended was taken by this run: what names it as parent started before it.
        Alive((100, 1, "dotnet.exe", Began, "dotnet run"), (101, 100, "spinner.exe", Began.AddHours(-1), "spinner.exe")).ShouldBeTrue();
    }

    [Fact]
    public void A_build_counts_however_many_programs_it_has_started() =>
        Alive((100, 1, "dotnet.exe", Began, "dotnet build"), (101, 100, "tool.exe", Began.AddSeconds(5), "tool.exe")).ShouldBeTrue();

    private static bool Alive(params (int Pid, int Parent, string Name, DateTimeOffset Start, string? Line)[] processes) =>
        CompilerServer.BuildAlive(
            [.. processes.Select(p => new ProcessEntry(p.Pid, p.Parent, p.Name))],
            pid => processes.Single(p => p.Pid == pid).Line,
            pid => processes.Single(p => p.Pid == pid).Start);
}
