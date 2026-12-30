using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Places that no machine has, so no test reads the real home folder or OneDrive.</summary>
internal static class FakePlaces
{
    public static readonly SearchPlaces Windows = new(@"C:\Users\owner", Windows: true,
        OneDrive: @"C:\Users\owner\OneDrive", OneDriveConsumer: @"C:\Users\owner\OneDrive", OneDriveCommercial: @"D:\Cloud\Work")
    { Attributes = AttributesOf };

    public static readonly SearchPlaces Linux = new("/home/owner", Windows: false, OneDrive: "/home/owner/OneDrive") { Attributes = AttributesOf };

    // By the name: "online" has the recall-on-data-access bit and no offline bit, "offline" the offline bit alone, "unreadable" no attributes.
    private static FileAttributes? AttributesOf(string path) =>
        path.Contains("unreadable", StringComparison.Ordinal) ? null
        : path.Contains("online", StringComparison.Ordinal) ? FileAttributes.Archive | (FileAttributes)0x400000
        : path.Contains("offline", StringComparison.Ordinal) ? FileAttributes.Offline
        : FileAttributes.Archive;
}

/// <summary>The search rule of the merge guard's hook (#2256): wide searches, and searches under OneDrive. Pure: nothing is looked up on disk.</summary>
public sealed class SearchGuardTests
{
    private const string Repo = "C:/Users/owner/source/repos/app";

    private static string Input(string command, string tool, string cwd) =>
        new JsonObject { ["tool_name"] = tool, ["tool_input"] = new JsonObject { ["command"] = command }, ["cwd"] = cwd }.ToJsonString();

    private static string? Decide(string command, string tool = "Bash", string cwd = Repo, SearchPlaces? places = null) =>
        MergeGuard.Decide(Input(command, tool, cwd), (_, _) => null, isNodeSession: () => false, places: places ?? FakePlaces.Windows);

    private static void Wide(string? reason, string way)
    {
        reason.ShouldNotBeNull().ShouldContain("a search that wide");
        reason.ShouldContain(way);
        reason.ShouldContain("ask the person");
        reason.ShouldEndWith(MergeGuard.NothingRan);
    }

    [Theory]
    [InlineData("find ~ -name '*.cr3'")]
    [InlineData("find \"$HOME\" -name '*.cr3'")]
    [InlineData("find ${HOME} -type f")]
    [InlineData("find /c/Users/owner -name x")]
    [InlineData("find /c/Users -name x")]
    [InlineData("find /c/users/someone-else -name x")]
    [InlineData("find /c -name x")]
    [InlineData("find / -name x")]
    [InlineData("find /d/Cloud -name x")]
    [InlineData("find C:/ -name x")]
    [InlineData("find //server/share -name x")]
    [InlineData("find ~/* -name x")]
    [InlineData("find ~/*.txt")]
    [InlineData("find src ~ -name x")]
    [InlineData("find ~ -maxdepth 2 -name x")]
    [InlineData("find ../../.. -name x")]
    [InlineData("cd ~ && find . -name '*.cr3'")]
    [InlineData("cd && find -name x")]
    [InlineData("cd ~/source; cd ..; find . -name x")]
    [InlineData("(cd / && find . -name x)")]
    [InlineData("pushd ~ && rg x")]
    [InlineData("ls -R ~")]
    [InlineData("ls -laR $HOME")]
    [InlineData("ls --recursive /c/Users")]
    [InlineData("grep -r needle ~")]
    [InlineData("grep -rn needle $HOME")]
    [InlineData("grep -R -e needle /")]
    [InlineData("egrep --recursive needle ~")]
    [InlineData("fgrep -d recurse needle ~")]
    [InlineData("grep -A 3 -r needle ~")]
    [InlineData("rg needle ~")]
    [InlineData("rg -g '*.cs' needle $HOME")]
    [InlineData("rg --files ~")]
    [InlineData("rg -e needle /c/Users/owner")]
    [InlineData("fd cr3 ~")]
    [InlineData("fd -e cr3 . /")]
    [InlineData("timeout 60 find ~ -name x")]
    [InlineData("sudo find / -name x")]
    [InlineData("bash -c 'find ~ -name x'")]
    [InlineData("eval 'find ~ -name x'")]
    [InlineData("x=$(find ~ -name x)")]
    [InlineData("pwsh -Command 'Get-ChildItem $HOME -Recurse'")]
    [InlineData("cmd //c 'dir /s C:\\Users\\owner'")]
    [InlineData("cmd /c 'cd /d C:\\ && dir /s /b'")]
    [InlineData("root=\"$HOME\"; find \"$root\" -name '*.cr3'")]
    [InlineData("root=$HOME; find \"$root\" -name '*.cr3'")]
    [InlineData("export root=~; find $root -name '*.cr3'")]
    [InlineData("D=/; find $D -name x")]
    [InlineData("a=$HOME; b=$a; cd \"$b\" && find . -name x")]
    [InlineData("for d in \"$HOME\"; do find \"$d\" -name x; done")]
    [InlineData("for d in src /c/Users; do rg x \"$d\"; done")]
    [InlineData("for d in ~/*; do find \"$d\" -name x; done")]
    [InlineData("busybox find / -name x")]
    [InlineData("cd \"$(mktemp -d)\" && find ~ -name x")]
    [InlineData("cd \"$(mktemp -d)\" && cd ~ && find . -name x")]
    public void AWideSearchInGitBashIsRefused(string command) => Wide(Decide(command), "<subfolder>");

    [Theory]
    [InlineData("Get-ChildItem ~ -Recurse")]
    [InlineData("Get-ChildItem -Path $HOME -Recurse -Filter *.cr3")]
    [InlineData("gci $env:USERPROFILE -r")]
    [InlineData("ls ${env:USERPROFILE} -Rec")]
    [InlineData("dir C:\\ -s")]
    [InlineData("Get-ChildItem -LiteralPath C:\\Users -Recurse")]
    [InlineData("Get-ChildItem -Path:$HOME -Recurse:$true")]
    [InlineData("Get-ChildItem -Recurse -Path src, $HOME")]
    [InlineData("Get-ChildItem src,~ -Recurse")]
    [InlineData("Get-ChildItem ~\\* -Recurse")]
    [InlineData("Get-ChildItem ~ -Depth 2")]
    [InlineData("Set-Location ~; Get-ChildItem -Recurse")]
    [InlineData("cd $env:USERPROFILE; gci -Recurse -Filter *.cr3")]
    [InlineData("rg needle $env:USERPROFILE")]
    [InlineData("grep -r needle C:\\Users\\owner")]
    [InlineData("cmd /c dir /s C:\\")]
    [InlineData("cmd /c \"dir /s /b %USERPROFILE%\"")]
    [InlineData("findstr /s /i needle C:\\Users\\owner\\*.txt")]
    [InlineData("pwsh -NoProfile -Command \"Get-ChildItem / -Recurse\"")]
    [InlineData("$root = $HOME; Get-ChildItem $root -Recurse")]
    [InlineData("$root=$HOME; Get-ChildItem $root -Recurse")]
    [InlineData("$root = $env:USERPROFILE; Get-ChildItem -Path $root -Recurse")]
    [InlineData("$root = $env:OneDrive; Get-ChildItem $root -Recurse -Filter *.cr3")]
    [InlineData("foreach ($f in Get-ChildItem $HOME -Recurse) { $f.Name }")]
    [InlineData("foreach ($f in (gci ~ -r)) { $f.Name }")]
    [InlineData("foreach ($d in $HOME, 'src') { Get-ChildItem $d -Recurse }")]
    [InlineData("Get-ChildItem \"$($env:USERPROFILE)\" -Recurse")]
    public void AWideSearchInPowerShellIsRefused(string command) => Wide(Decide(command, "PowerShell"), "<subfolder>");

    [Theory]
    [InlineData("Bash", "find ~/OneDrive -name '*.cr3'")]
    [InlineData("PowerShell", "Get-ChildItem $env:OneDrive -Recurse -Filter *.cr3")]
    [InlineData("PowerShell", "gci $env:OneDriveCommercial -Recurse")]
    [InlineData("PowerShell", "gci $OneDriveConsumer -Recurse")]
    [InlineData("Bash", "find 'C:/Users/owner/OneDrive - Company' -name x")]
    [InlineData("Bash", "find /d/Cloud/Work -name x")]
    [InlineData("Bash", "rg x /e/backup/OneDrive-old")]
    public void AOneDriveFolderItselfIsTooWide(string tool, string command) => Wide(Decide(command, tool), "0x400000");

    [Theory]
    [InlineData("Bash", "grep needle ~/OneDrive/notes/a.txt")]
    [InlineData("Bash", "grep -r needle ~/OneDrive/notes")]
    [InlineData("Bash", "rg needle ~/OneDrive/notes")]
    [InlineData("Bash", "cd ~/OneDrive/notes && grep needle a.txt")]
    [InlineData("Bash", "grep needle < ~/OneDrive/notes/a.txt")]
    [InlineData("Bash", "find ~/OneDrive/notes -name '*.txt' | xargs grep needle")]
    [InlineData("Bash", "find ~/OneDrive/notes -name '*.txt' -print0 | xargs -0 rg needle")]
    [InlineData("Bash", "find ~/OneDrive/notes -name '*.txt' | grep 2026 | xargs grep needle")]
    [InlineData("Bash", "find ~/OneDrive/notes -name '*.txt' -exec grep needle {} +")]
    [InlineData("Bash", "fd -e txt . ~/OneDrive/notes -x grep needle")]
    [InlineData("PowerShell", "Select-String needle $env:OneDrive\\notes\\a.txt")]
    [InlineData("PowerShell", "sls -Path $env:OneDrive\\notes\\*.txt -Pattern needle")]
    [InlineData("PowerShell", "findstr needle $env:OneDrive\\notes\\a.txt")]
    [InlineData("PowerShell", "Get-ChildItem $env:OneDrive\\notes -Filter *.txt | Select-String needle")]
    [InlineData("PowerShell", "gci $env:OneDrive\\notes -Filter *.txt | Where-Object { -not ([int]$_.Attributes -band 0x400000) } | sls needle")]
    [InlineData("Bash", "find ~/OneDrive/a -name '*.7z' -exec md5sum {} +")]
    [InlineData("Bash", "find ~/OneDrive/a -name '*.7z' | xargs -n1 7z l")]
    [InlineData("PowerShell", "Get-ChildItem $env:OneDrive\\a -Filter *.txt | Get-Content")]
    [InlineData("Bash", "for f in ~/OneDrive/a/*.txt; do grep needle \"$f\"; done")]
    public void ContentsUnderOneDriveAreNotSearched(string tool, string command)
    {
        var reason = Decide(command, tool).ShouldNotBeNull();
        reason.ShouldContain("reading any part of a file that is online only downloads it");
        reason.ShouldContain("Where-Object { -not ([int]$_.Attributes -band 0x400000) }");
        reason.ShouldContain(tool == "Bash" ? "pwsh -NoProfile -Command 'Get-ChildItem -LiteralPath <subfolder>" : "`Get-ChildItem -LiteralPath <subfolder>");
        reason.ShouldEndWith(MergeGuard.NothingRan);
    }

    [Theory]
    [InlineData("Bash", "find ~/OneDrive/Photos -type f")]
    [InlineData("Bash", "find ~/OneDrive/Photos -name '*'")]
    [InlineData("Bash", "find ~/OneDrive/Photos ! -name '*.tmp'")]
    [InlineData("Bash", "find ~/OneDrive/Photos -type f | grep 2026")]
    [InlineData("Bash", "ls -R ~/OneDrive/Photos")]
    [InlineData("Bash", "rg --files ~/OneDrive/Photos")]
    [InlineData("Bash", "fd . ~/OneDrive/Photos")]
    [InlineData("PowerShell", "Get-ChildItem $env:OneDrive\\Photos -Recurse")]
    [InlineData("PowerShell", "Get-ChildItem $env:OneDrive\\Photos -Recurse -Filter *.*")]
    [InlineData("PowerShell", "cmd /c dir /s %OneDrive%\\Photos")]
    public void AListingUnderOneDriveNamesAnExtension(string tool, string command)
    {
        var reason = Decide(command, tool).ShouldNotBeNull();
        reason.ShouldContain("without naming a file extension");
        reason.ShouldContain("0x400000");
    }

    [Theory]
    [InlineData("Bash", "find src -name '*.cs'")]
    [InlineData("Bash", "find . -type f")]
    [InlineData("Bash", "rg x src")]
    [InlineData("Bash", "rg x")]
    [InlineData("Bash", "grep -rn x .")]
    [InlineData("Bash", "grep -e -r ~/notes.txt")]
    [InlineData("Bash", "rg -g '*.cs' x src")]
    [InlineData("Bash", "rg -t cs ~ src/a.cs --max-depth 1")]
    [InlineData("Bash", "git log | rg x")]
    [InlineData("Bash", "find ~/Pictures -name '*.cr3'")]
    [InlineData("Bash", "find ~/Pictures -type f")]
    [InlineData("Bash", "find ~ -maxdepth 1 -name x")]
    [InlineData("Bash", "find ~ -maxdepth 0")]
    [InlineData("Bash", "fd -d 1 x ~")]
    [InlineData("Bash", "ls ~")]
    [InlineData("Bash", "ls -la /")]
    [InlineData("Bash", "ls -r ~")]
    [InlineData("Bash", "find ~/OneDriveTools -type f")]
    [InlineData("Bash", "grep x ~/OneDriveTools/a.txt")]
    [InlineData("Bash", "find ~/OneDrive/Photos -name '*.cr3' | grep 2026")]
    [InlineData("Bash", "find ~/OneDrive/Photos -iname '*.CR3'")]
    [InlineData("Bash", "ls -R ~/OneDrive/Photos/*.cr3")]
    [InlineData("Bash", "rg --files -g '*.cr3' ~/OneDrive/Photos")]
    [InlineData("Bash", "fd -e cr3 . ~/OneDrive/Photos")]
    [InlineData("Bash", "find ~/OneDrive/Photos -maxdepth 1")]
    [InlineData("Bash", "git commit -m 'find ~ -name x'")]
    [InlineData("Bash", "echo \"grep -r x /\"")]
    [InlineData("Bash", "cat <<'EOF' > notes.md\nfind / -name x\nEOF")]
    [InlineData("Bash", "(cd ~ && ls); find . -name x")]
    [InlineData("Bash", "ssh host 'find / -name x'")]
    [InlineData("Bash", "docker run alpine find / -name x")]
    [InlineData("Bash", "wsl find / -name x")]
    [InlineData("Bash", "find $(pwd) -name x")]
    [InlineData("PowerShell", "Get-ChildItem -Recurse")]
    [InlineData("PowerShell", "Get-ChildItem -Recurse -Filter *.cs src")]
    [InlineData("PowerShell", "Get-ChildItem $HOME")]
    [InlineData("PowerShell", "Get-ChildItem ~ -Recurse:$false")]
    [InlineData("PowerShell", "Get-ChildItem ~ -Depth 0")]
    [InlineData("PowerShell", "Get-ChildItem ~\\Pictures -Recurse -Filter *.cr3")]
    [InlineData("PowerShell", "Get-ChildItem ~\\Pictures -Recurse")]
    [InlineData("PowerShell", "Get-ChildItem $env:OneDrive\\Photos -Recurse -Filter *.cr3")]
    [InlineData("PowerShell", "Get-ChildItem $env:OneDrive\\Photos *.cr3 -Recurse")]
    [InlineData("PowerShell", "Get-ChildItem $env:OneDrive\\Photos -Recurse -Include *.cr3,*.jpg")]
    [InlineData("PowerShell", "Get-ChildItem $env:OneDrive\\Photos\\*.cr3 -Recurse")]
    [InlineData("PowerShell", "Get-ChildItem -LiteralPath $env:OneDrive\\Photos -Filter *.cr3 -File | Where-Object { -not ([int]$_.Attributes -band 0x400000) }")]
    [InlineData("PowerShell", "netstat -an | find /c \"x\"")]
    [InlineData("PowerShell", "netstat -an | find /i \"listening\"")]
    [InlineData("PowerShell", "git log | Select-String x")]
    [InlineData("PowerShell", "Write-Host 'Get-ChildItem ~ -Recurse'")]
    [InlineData("Bash", "root=$HOME; root=src; find \"$root\" -name x")]
    [InlineData("Bash", "root=$HOME; find \"$root/source\" -name x")]
    [InlineData("Bash", "for d in src tests; do find \"$d\" -name x; done")]
    [InlineData("Bash", "for d in \"$HOME\"; do echo \"$d\"; done")]
    [InlineData("Bash", "cd ~ && cd \"$(git rev-parse --show-toplevel)\" && rg x")]
    [InlineData("Bash", "cd ~ && cd - && rg x")]
    [InlineData("Bash", "cd ~ && find --version && fd --version")]
    [InlineData("Bash", "find ~/OneDrive/a -name '*.txt' | head")]
    [InlineData("Bash", "cat ~/OneDrive/a/notes.txt")]
    [InlineData("Bash", "find src -name '*.cs' | xargs cat")]
    [InlineData("Bash", "rg x ~/source/onedrive-sync")]
    [InlineData("PowerShell", "$root = $HOME; Get-ChildItem $root")]
    [InlineData("PowerShell", "foreach ($d in 'src', 'tests') { Get-ChildItem $d -Recurse }")]
    public void ANarrowSearchPasses(string tool, string command) => Decide(command, tool).ShouldBeNull();

    [Fact]
    public void TheSessionsFolderInOneDriveLeavesStdinSearchesAlone()
    {
        const string there = "C:/Users/owner/OneDrive/app";
        Decide("git log | grep x", cwd: there).ShouldBeNull();
        Decide("grep x a.txt", cwd: there).ShouldNotBeNull();
        Decide("rg x", cwd: there).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("find ~ -name x")]
    [InlineData("grep -r x /home")]
    [InlineData("find /home/other -name x")]
    [InlineData("rg x /")]
    public void AMachineThatIsNoWindowsHasItsOwnPlaces(string command) =>
        Decide(command, cwd: "/home/owner/app", places: FakePlaces.Linux).ShouldNotBeNull();

    [Theory]
    [InlineData("find /c -name x")]
    [InlineData("find ~/source -name x")]
    [InlineData("find /home/owner/onedrive -name x")]
    public void AMachineThatIsNoWindowsHasNoDriveLettersAndTellsCasesApart(string command) =>
        Decide(command, cwd: "/home/owner/app", places: FakePlaces.Linux).ShouldBeNull();

    [Fact]
    public void WithoutPlacesThereIsNoSearchRule() =>
        MergeGuard.Decide(Input("find / -name x", "Bash", Repo), (_, _) => null).ShouldBeNull();

    [Fact]
    public async Task TheHooksOwnRunRefusesAPersonsWideSearch()
    {
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(Input("find ~ -name x", "Bash", Repo)));
        var stdout = new StringWriter();

        (await MergeGuard.RunAsync(stdin, stdout, (_, _) => null, roster: "no-such-roster.json", places: FakePlaces.Windows)).ShouldBe(0);

        stdout.ToString().ShouldContain("your home folder");
    }

    [Fact]
    public void APersonsSessionStillMergesAndRunsDotnetTest()
    {
        Decide("gh pr merge 1 && dotnet test", cwd: Repo).ShouldBeNull();
        Decide("gh pr merge 1", cwd: Repo + "/.claude/worktrees/x").ShouldNotBeNull().ShouldContain("pilot flight merge");
    }
}
