using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Which processes are the toolchain helpers the stray sweep ends by itself (pilot #2142), over real command lines.</summary>
public sealed class ToolchainHelpersTests
{
    private const string Dotnet = @"""C:\Program Files\dotnet\dotnet.exe""";
    private const string MsVc = @"C:\Program Files\Microsoft Visual Studio\18\Professional\VC\Tools\MSVC\14.52.37025\bin\HostX64\x64";

    [Theory]
    [InlineData("VCTIP.EXE", @"""" + MsVc + @"\VCTIP.EXE""", false)]
    [InlineData("VBCSCompiler.exe", @"VBCSCompiler.exe -pipename:qd8bAHHkPqoN", true)]
    [InlineData("MSBuild.exe", "MSBuild.exe /nologo /nodemode:8", true)]
    [InlineData("dotnet.exe", Dotnet + @" ""C:\Program Files\dotnet\sdk\10.0.302\MSBuild.dll"" /nologo /nodemode:1 /nodeReuse:false", true)]
    [InlineData("dotnet", "dotnet /usr/share/dotnet/sdk/10.0.302/MSBuild.dll -nodemode:1", true)]
    public void A_helper_is_known_by_its_name_and_command_line(string name, string commandLine, bool shared) =>
        ToolchainHelpers.Of(name, () => commandLine).ShouldNotBeNull().Shared.ShouldBe(shared);

    [Theory]
    [InlineData("dotnet.exe", "dotnet build")]
    [InlineData("dotnet.exe", null)]
    [InlineData("MSBuild.exe", "MSBuild.exe Pilot.slnx /m")]
    [InlineData("MSBuild.exe", null)]
    [InlineData("testhost.exe", "testhost.exe --port 5")]
    [InlineData("pwsh.exe", @"pwsh -File find.ps1 vctip.exe")]
    [InlineData("mspdbsrv.exe", "mspdbsrv.exe -start -spawn")]
    public void Anything_else_is_no_helper(string name, string? commandLine) => ToolchainHelpers.Of(name, () => commandLine).ShouldBeNull();
}
