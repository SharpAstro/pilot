using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

public sealed class OpaqueScanTests
{
    private const string Git = "git-bash C:\\Program Files\\Git\\bin\\bash.exe";

    [Theory]
    // Piped into an interpreter.
    [InlineData("echo aGk= | base64 -d | bash", 1)]
    [InlineData("echo aGk= | base64 -D | sh", 1)]
    [InlineData("echo aGk= | base64 --decode | zsh", 1)]
    [InlineData("echo aGk= | base64 -di | dash", 1)]
    [InlineData("echo aGk= |\n  base64 -d |\n  bash", 3)]
    [InlineData("set -e\necho aGk= | base64 -d | gunzip | bash", 2)]
    [InlineData("echo aGk= | base64 -d | tr a b | pwsh -NoProfile -", 1)]
    [InlineData("echo aGk= | base64 -d | pwsh -Command -", 1)]
    [InlineData("echo aGk= | base64 -d | python", 1)]
    [InlineData("echo aGk= | base64 -d | python3 -", 1)]
    [InlineData("echo aGk= | base64 -d | perl", 1)]
    [InlineData("echo aGk= | base64 -d | node", 1)]
    [InlineData("echo aGk= | base64 -d | source /dev/stdin", 1)]
    [InlineData("echo aGk= | base64 -d 2>/dev/null | sudo -u root bash", 1)]
    [InlineData("echo aGk= | base64 -d | env X=1 /bin/bash -s", 1)]
    [InlineData("openssl base64 -d -in x.b64 | bash", 1)]
    [InlineData("openssl enc -d -base64 -in x.b64 | bash", 1)]
    [InlineData("cat x | openssl enc -a -d | sh", 1)]
    [InlineData("xxd -r -p x.hex | bash", 1)]
    [InlineData("xxd -rp x.hex | bash", 1)]
    [InlineData("base64 -d <<< aGk= | bash", 1)]
    [InlineData("bash <<< \"$(echo aGk= | base64 -d)\"", 1)]
    // eval, -c and process substitution.
    [InlineData("eval \"$(echo aGk= | base64 -d)\"", 1)]
    [InlineData("eval $(echo aGk= | base64 -d)", 1)]
    [InlineData("eval \"`echo aGk= | base64 -d`\"", 1)]
    [InlineData("bash -c \"$(echo aGk= | base64 -d)\"", 1)]
    [InlineData("pwsh -c \"$(echo aGk= | base64 -d)\"", 1)]
    [InlineData("x=$(echo aGk= | base64 -d)\neval \"$x\"", 2)]
    [InlineData("x=$(echo aGk= | base64 -d)\nbash -c \"${x}\"", 2)]
    [InlineData("x=$(echo aGk= | base64 -d)\necho \"$x\" | bash", 2)]
    [InlineData("bash <(echo aGk= | base64 -d)", 1)]
    [InlineData("source <(echo aGk= | base64 -d)", 1)]
    [InlineData(". <(echo aGk= | base64 -d)", 1)]
    // Inside a script in the script, on the line of the text handed in.
    [InlineData("bash -c 'set -u\necho aGk= | base64 -d | bash'", 2)]
    [InlineData("echo hi\nsh -lc \"\necho aGk= | base64 -d | sh\n\"", 3)]
    [InlineData("eval 'echo aGk= | base64 -d | bash'", 1)]
    [InlineData("bash <<'EOF'\necho hi\necho aGk= | base64 -d | bash\nEOF", 3)]
    // Decoded into a file that a later line runs.
    [InlineData("echo aGk= | base64 -d > f\nbash f", 2)]
    [InlineData("echo aGk= | base64 -d >> f\nsh f", 2)]
    [InlineData("echo aGk= | base64 -d | tee f >/dev/null\nbash f", 2)]
    [InlineData("openssl base64 -d -in x -out f\nbash f", 2)]
    [InlineData("xxd -r -p x.hex f\nbash f", 2)]
    [InlineData("base64 -d x>f.sh\n. f.sh", 2)]
    [InlineData("base64 -d x > f.sh\nsource ./f.sh", 2)]
    [InlineData("base64 -d x > f\n./f", 2)]
    [InlineData("base64 -d x > /tmp/f\n/tmp/f --go", 2)]
    [InlineData("base64 -d x > f\nchmod +x f\n./f", 2)]
    [InlineData("base64 -d x > f.ps1\npwsh -File f.ps1", 2)]
    [InlineData("base64 -d x > f.ps1\npwsh f.ps1", 2)]
    [InlineData("base64 -d x > f.py\npython f.py", 2)]
    [InlineData("base64 -d x > f\nbash < f", 2)]
    [InlineData("base64 -d x > f\ncat f | bash", 2)]
    [InlineData("S=/d/x.ps1\nbase64 -d b > $S\npwsh -File /d/x.ps1", 3)]
    [InlineData("S=/d/x.ps1\nbase64 -d b > /d/x.ps1\npwsh -File ${S}", 3)]
    [InlineData("S=/d/x.sh\nbase64 -d b > \"$S\"\nbash \"$S\"", 3)]
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\nbash $S\nbash $S", 3)]
    public void ABashLineThatRunsWhatWasDecodedIsFound(string script, int line) => OnlyLine(script, Git, line);

    [Theory]
    [InlineData("pwsh -EncodedCommand aGk=")]
    [InlineData("pwsh -e aGk=")]
    [InlineData("pwsh -ec aGk=")]
    [InlineData("pwsh -en aGk=")]
    [InlineData("pwsh -ENC aGk=")]
    [InlineData("powershell -NoProfile -enco aGk=")]
    [InlineData("pwsh -ExecutionPolicy Bypass -EncodedCommand aGk=")]
    [InlineData("C:/x/pwsh.exe -nop -EncodedCommand aGk=")]
    public void AnEncodedCommandIsFoundFromEitherShell(string script)
    {
        OnlyLine(script, "pwsh", 1);
        OnlyLine(script, "/bin/sh", 1);
    }

    [Theory]
    [InlineData("iex ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('aGk=')))", 1)]
    [InlineData("Invoke-Expression([Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String($b)))", 1)]
    [InlineData("$d = [Convert]::FromBase64String($b)\n$s = [Text.Encoding]::UTF8.GetString($d)\niex $s", 3)]
    [InlineData("[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)) | iex", 1)]
    [InlineData("$s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\n$s | Invoke-Expression", 2)]
    [InlineData("& ([scriptblock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))))", 1)]
    [InlineData("$s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\n$sb = [ScriptBlock]::Create($s)", 2)]
    [InlineData("$s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\npwsh -NoProfile -Command $s", 2)]
    [InlineData("$s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\nSet-Content -Path x.ps1 -Value $s\n& ./x.ps1", 3)]
    [InlineData("[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)) | Out-File x.ps1\n. .\\x.ps1", 2)]
    [InlineData("[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)) > x.ps1\npwsh -File x.ps1", 2)]
    [InlineData("$p = 'x.ps1'\n[IO.File]::WriteAllBytes($p, [Convert]::FromBase64String($b))\n& $p", 3)]
    [InlineData("[System.IO.File]::WriteAllText('x.ps1',[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)))\nx.ps1", 2)]
    [InlineData("if ($true) {\n  iex ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)))\n}", 2)]
    [InlineData("pwsh -c @'\n$x = 1\niex ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)))\n'@", 3)]
    [InlineData("$s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\n$x = $s | iex", 2)]
    [InlineData("$null = [IO.File]::WriteAllBytes('x.ps1', [Convert]::FromBase64String($b))\n$r = & ./x.ps1", 2)]
    public void APwshLineThatRunsWhatWasDecodedIsFound(string script, int line) => OnlyLine(script, "pwsh", line);

    // DE1 j14407's text, a short payload in place of the long one.
    private const string J14407 = """
        bash -c 'set -u
        R=/c/repos/Codecs
        B=/d/temp/codfx-branch
        M=/d/temp/codfx-master
        S=/d/temp/codfx-measure.ps1
        echo H4sICCYBJ2sCA2NvZGZ4 | base64 -d | gunzip > $S
        echo "script md5 $(md5sum $S | cut -c1-12)"
        git -C $R fetch -q origin
        for d in $B $M; do git -C $R worktree remove --force $d 2>/dev/null; rm -rf $d; done
        git -C $R worktree add -q --detach $B origin/test/jpx && echo "branch at $(git -C $B log --oneline -1)"
        git -C $R worktree add -q --detach $M origin/master && echo "master at $(git -C $M log --oneline -1)"
        pwsh -NoLogo -NoProfile -File "$(cygpath -w $S)" -B "$(cygpath -w $B)" -M "$(cygpath -w $M)"
        status=$?
        for d in $B $M; do git -C $R worktree remove --force $d; done; rm -f $S
        exit $status'
        """;

    [Theory]
    [InlineData("\n", "pwsh")]
    [InlineData("\r\n", "pwsh")]
    [InlineData("\n", Git)]
    public void TheJ14407ShapeIsFoundOnItsFileLine(string ending, string shell)
    {
        var found = OpaqueScan.Scan(J14407.ReplaceLineEndings(ending), shell).ShouldHaveSingleItem();

        found.Line.ShouldBe(12);
        found.Text.ShouldStartWith("pwsh -NoLogo -NoProfile -File");
        found.Reason.ShouldContain("/d/temp/codfx-measure.ps1");
    }

    [Theory]
    [InlineData("base64 -d < blob > image.png", "bash")]
    [InlineData("base64 -d < blob > image.png\nfile image.png", "bash")]
    [InlineData("x=$(echo aGk= | base64 -d)\necho \"$x\"\n[ \"$x\" = hi ] && echo yes", "bash")]
    [InlineData("echo aGk= | base64 -d > data.json\nbash build.sh data.json", "bash")]
    [InlineData("echo aGk= | base64 -d | python3 read.py", "bash")]
    [InlineData("echo aGk= | base64 -d | jq .", "bash")]
    [InlineData("echo hi | base64 | bash", "bash")]
    [InlineData("echo hi | base64 -w0 > f\nbash f", "bash")]
    [InlineData("# echo aGk= | base64 -d | bash\ntrue", "bash")]
    [InlineData("echo \"echo aGk= | base64 -d | bash\"", "bash")]
    [InlineData("grep -r 'base64 -d | bash' src", "bash")]
    [InlineData("git commit -F - <<'EOF'\nHold base64 -d | bash\n\neval \"$(x | base64 -d)\"\nEOF", "bash")]
    [InlineData("git commit -m \"$(cat <<'EOF'\npwsh -EncodedCommand aGk=\nEOF\n)\"", "bash")]
    [InlineData("Write-Host 'iex ([Convert]::FromBase64String($b))'", "pwsh")]
    [InlineData("# pwsh -EncodedCommand aGk=\n<# iex ([Convert]::FromBase64String($b)) #>\n$x = 1", "pwsh")]
    [InlineData("[IO.File]::WriteAllBytes('a.png', [Convert]::FromBase64String($b))\n& ./build.ps1", "pwsh")]
    [InlineData("$s = [Convert]::FromBase64String($b)\nSet-Content a.png $s -AsByteStream", "pwsh")]
    [InlineData("pwsh -File x.ps1 -e foo", "pwsh")]
    [InlineData("pwsh -ExecutionPolicy Bypass -File x.ps1", "pwsh")]
    [InlineData("pwsh -ep Bypass -ex Bypass -File x.ps1", "pwsh")]
    [InlineData("dotnet test Pilot.Node.Tests -c Release", "pwsh")]
    [InlineData("set -e\ncd src\nfor f in *.sh; do\n  bash \"$f\" 2>&1 | tee log\ndone", "bash")]
    [InlineData("$ErrorActionPreference = 'Stop'\nSet-Location src\ndotnet build -c Release\n& ./run.ps1", "pwsh")]
    public void WhatIsNeverRunOrOnlyQuotedIsNotFound(string script, string shell) => OpaqueScan.Scan(script, shell).ShouldBeEmpty();

    private static void OnlyLine(string script, string shell, int line)
    {
        var found = OpaqueScan.Scan(script, shell).ShouldHaveSingleItem();

        found.Line.ShouldBe(line);
        found.Text.ShouldBe(script.Split('\n')[line - 1].Trim());
        found.Reason.ShouldContain("cannot be read");
    }
}
