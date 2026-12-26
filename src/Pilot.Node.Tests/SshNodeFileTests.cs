using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>ssh-nodes.json: written atomically as the held grants are, an unreadable file holds nothing, and a target ssh could read as an option is refused.</summary>
public sealed class SshNodeFileTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2t", "ssf-" + Guid.NewGuid().ToString("N")[..8]);

    private SshNodeFile File => new(Path.Combine(_folder, "ssh-nodes.json"));

    public void Dispose() => TestDirs.DeleteTree(_folder);

    [Fact]
    public void EntriesRoundTripByName()
    {
        File.Update(e =>
        {
            e.Add(new SshNode("VM2", "me@vm2.example.com", 2222, 50002));
            e.Add(new SshNode("VM1", "vm1-alias", 50001));
            return true;
        });

        var read = File.Read();

        read.Select(n => (n.Name, n.Target, n.RemotePort, n.LocalPort)).ShouldBe([("VM1", "vm1-alias", NodeWire.DefaultLanPort, 50001), ("VM2", "me@vm2.example.com", 2222, 50002)]);
        read[0].Local.ShouldBe("127.0.0.1:50001");
        Directory.GetFiles(_folder).Select(Path.GetFileName).ShouldBe(["ssh-nodes.json"]);
    }

    [Fact]
    public void AMissingFileReadsAsNone()
    {
        File.Read().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"name\": \"VM1\"}")]
    [InlineData("[")]
    public void AnUnreadableFileReadsAsNone(string content)
    {
        Directory.CreateDirectory(_folder);
        System.IO.File.WriteAllText(File.Path, content);

        File.Read().ShouldBeEmpty();
    }

    [Fact]
    public void AnEntryWithARefusedTargetOrNoPortIsLeftOut()
    {
        Directory.CreateDirectory(_folder);
        System.IO.File.WriteAllText(File.Path, """
            [
              { "name": "A", "target": "-oProxyCommand=x", "localPort": 50001 },
              { "name": "B", "target": "ok@host", "localPort": 0 },
              { "name": "C", "target": "ok@host" },
              { "name": "D", "target": "ok@host", "localPort": 50004, "remotePort": "none" },
              { "name": "E", "target": "ok@host", "localPort": "50005" }
            ]
            """);

        File.Read().ShouldHaveSingleItem().ShouldBe(new SshNode("D", "ok@host", 50004));
    }

    [Theory]
    [InlineData("user@host")]
    [InlineData("host-alias")]
    [InlineData("10.0.0.5")]
    public void AGoodTargetIsAccepted(string target) => SshNodeFile.RefusalOf(target).ShouldBeNull();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("-p")]
    [InlineData("host name")]
    [InlineData("host\tname")]
    [InlineData("host\nname")]
    [InlineData("host\u0000name")]
    public void ATargetThatSshCouldReadAsAnOptionIsRefused(string? target) => SshNodeFile.RefusalOf(target).ShouldNotBeNull();

    [Fact]
    public void TheLauncherPutsTheTargetAfterTheDoubleDash()
    {
        var arguments = SshLauncher.Arguments(new SshNode("VM1", "me@vm1", 47731, 50001));

        arguments.ShouldBe(["-N", "-o", "BatchMode=yes", "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3",
            "-L", "127.0.0.1:50001:127.0.0.1:47731", "--", "me@vm1"]);
    }
}
