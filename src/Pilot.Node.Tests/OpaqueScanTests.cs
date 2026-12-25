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
    [InlineData("base64 -d x > f\nbash 0< f", 2)]
    [InlineData("base64 -d x > f\nbash <> f", 2)]
    [InlineData("base64 -d x > f\n: <> f\nbash f", 3)]
    [InlineData("base64 -d x > f\nbash <&3 f", 2)]
    [InlineData("bash 0<<'EOF'\necho hi\necho aGk= | base64 -d | bash\nEOF", 3)]
    [InlineData("base64 -d x > f\ncat f | bash", 2)]
    [InlineData("S=/d/x.ps1\nbase64 -d b > $S\npwsh -File /d/x.ps1", 3)]
    [InlineData("S=/d/x.ps1\nbase64 -d b > /d/x.ps1\npwsh -File ${S}", 3)]
    [InlineData("S=/d/x.sh\nbase64 -d b > \"$S\"\nbash \"$S\"", 3)]
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\nbash $S\nbash $S", 3)]
    // Through a variable that holds the cygpath of the file, and in the Windows spelling of its name.
    [InlineData("S=/d/temp/x.ps1\necho aGk= | base64 -d | gunzip > \"$S\"\nWS=$(cygpath -w \"$S\")\npwsh -NoProfile -File \"$WS\"", 4)]
    [InlineData("base64 -d x > /d/t/f.ps1\npwsh -File D:/t/f.ps1", 2)]
    [InlineData("base64 -d x > /d/t/f.ps1\npwsh -File 'D:\\t\\f.ps1'", 2)]
    // Flags that take a value, and groups.
    [InlineData("base64 -d x > f\nbash -euo pipefail f", 2)]
    [InlineData("echo aGk= | base64 -d | bash -o pipefail", 1)]
    [InlineData("echo aGk= | base64 -d | bash --rcfile rc", 1)]
    [InlineData("{ echo aGk= | base64 -d; } | bash", 1)]
    [InlineData("{\n  echo 'set -e'\n  base64 -d x\n} > f.sh\nbash f.sh", 5)]
    [InlineData("( base64 -d x ) > f.sh\nbash f.sh", 2)]
    [InlineData("declare -r x=$(echo aGk= | base64 -d)\neval \"$x\"", 2)]
    // Copied, renamed or unpacked.
    [InlineData("base64 -d x > a\nmv a b.sh\nbash b.sh", 3)]
    [InlineData("base64 -d x > a\ncp a dir/\nbash dir/a", 3)]
    [InlineData("base64 -d x > x.gz\ngunzip x.gz\nbash x", 3)]
    [InlineData("base64 -d x > x.gz\ngunzip < x.gz > x.sh\nbash x.sh", 3)]
    // The value run as a command, fed by a heredoc or a read.
    [InlineData("x=$(base64 -d f)\n$x", 2)]
    [InlineData("$(base64 -d f)", 1)]
    [InlineData("x=$(base64 -d f)\nbash <<EOF\n$x\nEOF", 3)]
    [InlineData("base64 -d f | while read l; do eval \"$l\"; done", 1)]
    [InlineData("base64 -d x > f\nchmod a+x f", 2)]
    [InlineData("base64 -d x > f\nchmod u+x f", 2)]
    // Through another program.
    [InlineData("cmd //c \"pwsh -enc aGk=\"", 1)]
    [InlineData("wsl bash -c 'echo aGk= | base64 -d | bash'", 1)]
    [InlineData("base64 -d x > f.bat\ncmd //c f.bat", 2)]
    // This shell expands its variable, by its own case, before the inner shell reads the text.
    [InlineData("S=/d/x.ps1\nbase64 -d b > \"$S\"\npwsh -NoProfile -c \"& $S\"", 3)]
    [InlineData("S=/d/x.ps1\nbase64 -d b > \"$S\"\npwsh -NoProfile -c \"& '$S'\"", 3)]
    [InlineData("s=/d/x.ps1\nbase64 -d b > \"$s\"\npwsh -NoProfile -c \"& $s\"", 3)]
    [InlineData("WS=/d/x.ps1\nbase64 -d b > $WS\npwsh -c \"Set-Location src; . $WS\"", 3)]
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\npwsh -c \"& $S\"", 3)]
    [InlineData("s=/d/a.sh\nS=/d/b.sh\nbase64 -d b > $S\nbash -c \"bash $S\"", 4)]
    [InlineData("export S=/d/b.sh\nbase64 -d b > $S\nbash -c 'bash $S'", 3)]
    [InlineData("M='a\nb'\nbash -c \"echo '$M'\necho aGk= | base64 -d | bash\"", 4)]
    // What it expanded is not looked up again by the inner shell, whose names have a case rule of their own.
    [InlineData("out=$(date +%s)\nbase64 -d b > \"$OUT\"\npwsh -c \"& $OUT\"", 3)]
    [InlineData("s=$(date +%s)\nS=$(mktemp)\nbase64 -d b > $S\npwsh -c \"& $S\"", 4)]
    [InlineData("s=/d/a.ps1\nS=$(mktemp)\nbase64 -d b > $S\npwsh -c \"& $S\"", 4)]
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\npwsh -c \"\\$s = 1; & $S\"", 3)]
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\npwsh -c \"$S\"", 3)]
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\nbash -c \"$S\"", 3)]
    [InlineData("Cmd=$(base64 -d f)\ncmd //c \"$Cmd\"", 2)]
    [InlineData("C='bash $S'\nS=/d/x.sh\nbase64 -d b > $S\neval \"$C\"", 4)]
    // A child process sets nothing in this shell, and sees it through the environment.
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\nbash -c 'S=1'\nbash $S", 4)]
    [InlineData("x=$(base64 -d f)\nbash -c 'x=1'\neval \"$x\"", 3)]
    [InlineData("export P=/d/x.ps1\nbase64 -d b > $P\npwsh -c '& $env:P'", 3)]
    [InlineData("base64 -d b > $TEMP/x.ps1\npwsh -c '& $env:TEMP/x.ps1'", 2)]
    [InlineData("p=/d/a.ps1\nexport P=/d/x.ps1\nbase64 -d b > $P\npwsh -c '& $env:P'", 4)]
    [InlineData("eval \"$(bash -c 'x=$(base64 -d f); echo \"$x\"')\"", 1)]
    // What a child prints is decoded whatever this shell's variables are called.
    [InlineData("x=1\neval \"$(bash -c 'x=$(base64 -d f); echo \"$x\"')\"", 2)]
    [InlineData("x=1\necho \"$(bash -c 'x=$(base64 -d f); echo \"$x\"')\" | bash", 2)]
    [InlineData("x=1\nbash -c \"$(bash -c 'x=$(base64 -d f); echo \"$x\"')\"", 2)]
    [InlineData("date > \"$out.log\"\neval \"$(bash -c 'out=$(base64 -d f); echo \"$out\"')\"", 2)]
    [InlineData("eval \"$(bash -c 'x=$(date +%s); echo \"export T=$x\"')\"\neval \"$(bash -c 'x=$(base64 -d f); echo \"$x\"')\"", 2)]
    [InlineData("x=1\neval \"$(bash -c 'f() { echo \"$x\"; }; x=$(base64 -d f); f')\"", 2)]
    [InlineData("x=1\neval \"$(bash -c 'x=$(base64 -d f); cat <<E\n$x\nE\n')\"", 2)]
    [InlineData("x=1\neval \"$(wsl bash -c 'x=$(base64 -d f); echo \"$x\"')\"", 2)]
    [InlineData("eval \"$(bash -c 'base64 -d f')\"", 1)]
    [InlineData("eval \"$(bash -c 'bash -c \"base64 -d f\"')\"", 1)]
    [InlineData("eval \"$(bash -c '{ base64 -d f; }')\"", 1)]
    [InlineData("eval \"$(bash <<'E'\nbase64 -d f\nE\n)\"", 1)]
    [InlineData("eval \"$(pwsh -c '[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(\"aGk=\"))')\"", 1)]
    [InlineData("bash -c 'base64 -d f' | bash", 1)]
    [InlineData("bash -c 'base64 -d f' > x.sh\nbash x.sh", 2)]
    // A default for the variable, as a script with set -u writes it.
    [InlineData("x=$(base64 -d f)\neval \"${x:-}\"", 2)]
    [InlineData("x=$(base64 -d f)\nbash -c \"${x:-true}\"", 2)]
    [InlineData("x=$(base64 -d f)\n${x:-}", 2)]
    [InlineData("x=$(base64 -d f)\neval \"${y:-${x}}\"", 2)]
    [InlineData("S=/d/x.sh\nbase64 -d b > \"$S\"\nbash \"${S:?}\"", 3)]
    // The default is what holds the decoded text.
    [InlineData("x=$(base64 -d f)\neval \"${y:-$x}\"", 2)]
    [InlineData("x=$(base64 -d f)\neval \"${y-$x}\"", 2)]
    [InlineData("x=$(base64 -d f)\neval \"${y:=$x}\"", 2)]
    [InlineData("x=$(base64 -d f)\neval \"${x:+$x}\"", 2)]
    [InlineData("x=$(base64 -d f)\neval \"${y:-echo $x}\"", 2)]
    [InlineData("x=$(base64 -d f)\neval \"${y:-${z:-$x}}\"", 2)]
    [InlineData("x=$(base64 -d f)\neval \"${1:-$x}\"", 2)]
    [InlineData("x=$(base64 -d f)\nbash -c \"${y:-$x}\"", 2)]
    [InlineData("x=$(base64 -d f)\necho \"${y:-$x}\" | bash", 2)]
    [InlineData("x=$(base64 -d f)\nz=${y:-$x}\neval \"$z\"", 3)]
    [InlineData("x=$(base64 -d f)\n: \"${z:=$x}\"\neval \"$z\"", 3)]
    [InlineData(": \"${z:=$(base64 -d f)}\"\neval \"$z\"", 2)]
    [InlineData("x=$(base64 -d f)\n${y:-$x}", 2)]
    [InlineData("x=$(base64 -d f)\n${y:-${x}} --go", 2)]
    [InlineData("x=$(base64 -d f)\ny=$(date)\nbash <<EOF\n${y:-$x}\nEOF", 4)]
    [InlineData("eval \"$(bash -c 'x=$(base64 -d f); echo \"${y:-$x}\"')\"", 1)]
    // A default is one word, whatever stands in it. One left open, and the second $ of $$, hide nothing after them.
    [InlineData("x=$(base64 -d f)\nz=${y:-echo $x}\neval \"$z\"", 3)]
    [InlineData("x=$(base64 -d f)\nz=${y:-date; $x}\neval \"$z\"", 3)]
    [InlineData("x=$(base64 -d f)\nbash <<EOF\nbash ${y:-date; $x}\nEOF", 3)]
    [InlineData("x=$(base64 -d f)\nbash <<EOF\nbash ${y:-date; ${z:-$x}}\nEOF", 3)]
    [InlineData("x=$(base64 -d f)\nz=\"${y:-\"echo $x\"}\"\neval \"$z\"", 3)]
    [InlineData("echo ${y\nbase64 -d f | bash", 2)]
    [InlineData("echo $${; base64 -d f | bash", 1)]
    // A name the script never sets is the same file in both texts, whatever quotes the inner shell sees around it.
    [InlineData("bash -c \"base64 -d b > $1\"\npwsh -c \"& '$1'\"", 2)]
    [InlineData("bash -c \"base64 -d b > $OUT\"\npwsh -c \"& '${OUT}'\"", 2)]
    [InlineData("bash -c 'base64 -d b > $OUT'\npwsh -c \"& ${OUT}\"", 2)]
    // One that the inner text sets, though the outer shell would have expanded it first.
    [InlineData("bash -c \"x=$(base64 -d f); eval $x\"", 1)]
    // The default names the decoded file, or stands beside the variable that does.
    [InlineData("S=/d/x.sh\nbase64 -d b > \"$S\"\nbash \"${S:-$T}\"", 3)]
    [InlineData("S=$(mktemp)\nbase64 -d b > \"$S\"\nbash \"${S:-$T}\"", 3)]
    [InlineData("S=$(mktemp)\nbase64 -d b > \"$S\"\nbash -c \"bash ${S:-/dev/null}\"", 3)]
    [InlineData("S=$(mktemp)\nbase64 -d b > \"$S\"\nbash \"${T:-$S}\"", 3)]
    [InlineData("S=$(mktemp)\nbase64 -d b > \"$S\"\nbash \"${1:-$S}\"", 3)]
    [InlineData("T=\nS=$(mktemp)\nbase64 -d b > \"$S\"\nbash \"${T:-$S}\"", 4)]
    [InlineData("T=$(date)\nS=$(mktemp)\nbase64 -d b > \"$S\"\npwsh -c \"& ${T:-$S}\"", 4)]
    [InlineData("base64 -d b > \"${OUT:-/d/x.sh}\"\nbash \"$OUT\"", 2)]
    [InlineData("base64 -d b > \"${OUT:-/d/x.sh}\"\nbash /d/x.sh", 2)]
    [InlineData("S=${1:-/d/x.sh}\nbase64 -d b > \"$S\"\nbash /d/x.sh", 3)]
    [InlineData(": \"${S:=/d/x.sh}\"\nbase64 -d b > \"$S\"\nbash /d/x.sh", 3)]
    [InlineData("bash -c 'base64 -d b > ${T:-/d/x.sh}'\nbash \"$T\"", 2)]
    // The environment's name for a file written ./x or with backslashes.
    [InlineData("s=./a.ps1\nexport S=./x.ps1\nbase64 -d b > $S\npwsh -c '& $env:S'", 4)]
    [InlineData("s='D:\\t\\a.ps1'\nexport S='D:\\t\\x.ps1'\nbase64 -d b > $S\npwsh -c '& $env:S'", 4)]
    // A heredoc is expanded by this shell unless its delimiter is quoted, and pwsh reads one as bash does.
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\nbash <<EOF\nS=1\nbash $S\nEOF", 5)]
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\nbash <<EOF\nT=$S\nbash \\$T\nEOF", 5)]
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\npwsh -Command - <<EOF\n& $S\nEOF", 4)]
    [InlineData("pwsh -NoProfile -Command - <<'EOF'\n$s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\niex $s\nEOF", 3)]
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
    // No space before the =, a type in front, and an append of plain text.
    [InlineData("$s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\niex $s", 2)]
    [InlineData("$s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\nInvoke-Expression $s", 2)]
    [InlineData("$s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\n& ([scriptblock]::Create($s))", 2)]
    [InlineData("$b=[Convert]::FromBase64String($x)\n[IO.File]::WriteAllBytes('x.ps1',$b)\n./x.ps1", 3)]
    [InlineData("$s =[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\niex $S", 2)]
    [InlineData("[string]$s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\niex $s", 2)]
    [InlineData("[byte[]]$b = [Convert]::FromBase64String($x)\n[IO.File]::WriteAllBytes('x.ps1', $b)\n./x.ps1", 3)]
    [InlineData("[string] $s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\niex $s", 2)]
    [InlineData("[string] $s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\niex $s", 2)]
    [InlineData("[ValidateNotNull()] [string] $s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\niex $s", 2)]
    [InlineData("[byte[]] $b = [Convert]::FromBase64String($x)\n[IO.File]::WriteAllBytes('x.ps1', $b)\n./x.ps1", 3)]
    [InlineData("$Out = 'x.sh'\n[IO.File]::WriteAllText($Out, [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)))\nbash -c \"bash $Out\"", 3)]
    [InlineData("$Out = 'x.sh'\n[IO.File]::WriteAllText($Out, [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)))\nbash -c \"bash $out\"", 3)]
    [InlineData("$P = Join-Path $t 'x.ps1'\n[IO.File]::WriteAllBytes($P, [Convert]::FromBase64String($b))\n& $p", 3)]
    [InlineData("$t = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\n$t += \"`n\"\niex $t", 3)]
    [InlineData("$s = [Convert]::FromBase64String($b)\n& $s", 2)]
    [InlineData("pwsh --encodedcommand MQArADEA", 1)]
    [InlineData("Start-Process pwsh -ArgumentList '-EncodedCommand', $e", 1)]
    [InlineData("Start-Process -FilePath pwsh -ArgumentList @('-NoProfile', '-enc', $e) -Wait", 1)]
    // A variable of any case that cmd runs, by itself or through Start-Process.
    [InlineData("$S = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\ncmd /c $s", 2)]
    [InlineData("$Cmd = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\ncmd /c $Cmd", 2)]
    [InlineData("$Payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\ncmd /c $Payload", 2)]
    [InlineData("$Cmd = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\nStart-Process cmd -ArgumentList '/c', $Cmd", 2)]
    [InlineData("$Payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\nStart-Process cmd -ArgumentList '/c', $Payload", 2)]
    [InlineData("$Cmd = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\nStart-Process cmd -ArgumentList \"/c $Cmd\"", 2)]
    [InlineData("$Cmd = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b))\nStart-Process pwsh -ArgumentList '-c', $Cmd", 2)]
    [InlineData("param($P)\n[IO.File]::WriteAllBytes($P, [Convert]::FromBase64String($b))\n& $p", 3)]
    [InlineData("$env:S = 'x.sh'\n[IO.File]::WriteAllText($env:S, [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)))\nbash -c 'bash $S'", 3)]
    // An escaped $ in a string is the inner shell's, and `n ends a line there.
    [InlineData("$code = 'x'\npwsh -c @\"\n`$code = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('aGk='))\niex `$code\n\"@", 4)]
    [InlineData("$p = 'y'\npwsh -c @\"\n`$p = 'x.ps1'\n[IO.File]::WriteAllBytes(`$p, [Convert]::FromBase64String('aGk='))\n& ./x.ps1\n\"@", 5)]
    [InlineData("$p = 'x.ps1'\n[IO.File]::WriteAllBytes($p, [Convert]::FromBase64String($b))\npwsh -c @\"\n`$a = 1\n& $p\n\"@", 5)]
    [InlineData("pwsh -c @\"\n$([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)))\n\"@", 1)]
    [InlineData("$s = 'x'\npwsh -c \"`$s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('aGk='))`niex `$s\"", 2)]
    // What a child shell prints, and what it runs while a variable takes its output.
    [InlineData("$x = 1\niex (bash -c 'x=$(base64 -d f); echo \"$x\"')", 2)]
    [InlineData("$x = bash -c 'base64 -d f'\niex $x", 2)]
    [InlineData("bash -c 'base64 -d f' | iex", 1)]
    [InlineData("$out = bash -c 'base64 -d f | bash'", 1)]
    [InlineData("[IO.File]::WriteAllBytes('x.sh', [Convert]::FromBase64String($b))\n$out = bash x.sh", 2)]
    // A variable that takes what a program decoded, alone or at the end of a pipe.
    [InlineData("$x = base64 -d f\niex $x", 2)]
    [InlineData("$x = wsl base64 -d f\niex $x", 2)]
    [InlineData("$x = base64 -d f\niex ${x}", 2)]
    [InlineData("${x} = base64 -d f\nif ($y) {iex ${x}}", 2)]
    [InlineData("$x = & base64 -d f\niex $x", 2)]
    [InlineData("$x = & 'C:\\Program Files\\Git\\usr\\bin\\base64.exe' -d f\niex $x", 2)]
    [InlineData("$x = openssl base64 -d -in f\niex ($x -join \"`n\")", 2)]
    [InlineData("$x = 'aGk=' | base64 -d\niex $x", 2)]
    [InlineData("$x = Get-Content f | base64 -d | Out-String\niex $x", 2)]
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
    // A wrapper with nothing after it, or a count or digest of what was decoded, or a heredoc that is the program.
    [InlineData("left=$((timeout))", "bash")]
    [InlineData("while (( timeout )); do sleep 1; done", "bash")]
    [InlineData("case $why in\n  timeout) echo late;;\nesac", "bash")]
    [InlineData("timeout --version", "bash")]
    [InlineData("sudo -u", "bash")]
    [InlineData("nice -n", "bash")]
    [InlineData("if ($why -eq ('timeout')) { 1 }", "pwsh")]
    [InlineData("$waits = @('timeout')", "pwsh")]
    [InlineData("switch ($why) { timeout { 1 } }", "pwsh")]
    [InlineData("n=$(base64 -d x | wc -c)\nbash -c \"echo $n\"", "bash")]
    [InlineData("echo aGk= | base64 -d | python - <<'EOF'\nprint(1)\nEOF", "bash")]
    [InlineData("s=1\nS=$(echo aGk= | base64 -d)\nbash -c \"echo $s\"", "bash")]
    [InlineData("s=/d/a.sh\nS=/d/b.sh\nbase64 -d b > $S\nbash -c \"bash $s\"", "bash")]
    [InlineData("s=/d/a.ps1\nS=/d/b.ps1\nbase64 -d b > $S\npwsh -c \"& $s\"", "bash")]
    [InlineData("[string] $s = 'dotnet build'\niex $s", "pwsh")]
    [InlineData("{ echo aGk= | base64 -d; } > data.json\nbash build.sh data.json", "bash")]
    [InlineData("out=$(date +%s)\nOUT=$(mktemp)\nbase64 -d b > $OUT\npwsh -c \"& $out\"", "bash")]
    [InlineData("x=$(base64 -d f)\nbash <<'EOF'\nx=1\n$x\nEOF", "bash")]
    [InlineData("S=$(mktemp)\nbase64 -d b > $S\npwsh -c \"Get-Item $S\"", "bash")]
    [InlineData("$d = 'x'\npwsh -c @\"\n`$d = [Convert]::FromBase64String('aGk=')\n[IO.File]::WriteAllBytes('a.png', `$d)\n& ./build.ps1\n\"@", "pwsh")]
    [InlineData("[Convert]::FromBase64String($b) > $null\ncmd /c build.bat", "pwsh")]
    // A child sets nothing in this shell, and what goes into a file, a variable or a count of its own is not printed.
    [InlineData("x=1\nbash -c 'x=$(base64 -d f); echo \"$x\"'\neval \"$x\"", "bash")]
    [InlineData("out=$(bash -c 'base64 -d f > a.png; echo ok')\nbash -c \"echo $out\"", "bash")]
    [InlineData("out=$(bash -c '{ base64 -d f; } > a.png; echo ok')\nbash -c \"echo $out\"", "bash")]
    [InlineData("n=$(bash -c 'base64 -d f | wc -c')\nbash -c \"echo $n\"", "bash")]
    [InlineData("n=$(bash -c 'base64 -d f' | wc -c)\nbash -c \"echo $n\"", "bash")]
    [InlineData("v=$(bash -c 'cfg=$(base64 -d f); echo ok')\nbash -c \"echo $v\"", "bash")]
    [InlineData("v=$(pwsh -c '[IO.File]::WriteAllBytes(\"a.png\", [Convert]::FromBase64String(\"aGk=\")); \"ok\"')\nbash -c \"echo $v\"", "bash")]
    [InlineData("v=$(pwsh -c '[Convert]::FromBase64String(\"aGk=\") | Set-Content a.png -AsByteStream; \"ok\"')\nbash -c \"echo $v\"", "bash")]
    [InlineData("[IO.File]::WriteAllBytes('x.ps1', [Convert]::FromBase64String($b))\n$p = 'x.ps1'", "pwsh")]
    [InlineData("$null = [Convert]::FromBase64String($b)\n$r = dotnet build\npwsh -c \"if ('$r' -eq $null) { 1 }\"", "pwsh")]
    [InlineData("S=/d/t/x.png\nbase64 -d b > $S\nD=${S%/*}\nchmod 755 \"$D\"", "bash")]
    [InlineData("S=./x.ps1\nexport s=./a.ps1\nbase64 -d b > other.ps1\npwsh -c '& $env:s'", "bash")]
    // A default beside decoded data, and a variable of PowerShell's that takes a count, a file's nothing or an encoded text.
    [InlineData("base64 -d b > \"${OUT:-a.png}\"\nbash \"${RUN:-build.sh}\" \"${OUT:-a.png}\"", "bash")]
    [InlineData("x=$(base64 -d f)\necho \"${y:-$x}\"\nbash \"${z:-build.sh}\"", "bash")]
    [InlineData("S=/d/a.sh\nT=$(mktemp)\nbase64 -d b > \"$T\"\nbash \"${S:-$T}\"", "bash")]
    [InlineData("T=$(mktemp)\nbase64 -d b > \"$T\"\nbash ${T:+-x} build.sh", "bash")]
    [InlineData("x=$(base64 -d f)\nbash -c \"echo \\${y:-1}\"", "bash")]
    [InlineData("x=$(base64 -d f)\nz=${y:-echo hi}\neval \"$z\"", "bash")]
    [InlineData("$x = 'hi' | base64\niex $x", "pwsh")]
    [InlineData("$n = Get-Content f | base64 -d | wc -c\niex \"echo $n\"", "pwsh")]
    [InlineData("$n = base64 -d f > a.png\niex \"echo $n\"", "pwsh")]
    [InlineData("$x = 1\nbase64 -d f\niex \"echo $x\"", "pwsh")]
    public void WhatIsNeverRunOrOnlyQuotedIsNotFound(string script, string shell) => OpaqueScan.Scan(script, shell).ShouldBeEmpty();

    [Fact]
    public void AFileNamedByAVariableIsCalledByTheVariable() =>
        OpaqueScan.Scan("S=$(mktemp)\nbase64 -d b > $S\npwsh -c \"& $S\"", Git).ShouldHaveSingleItem().Reason.ShouldStartWith("It runs $S, which this script decoded");

    private static void OnlyLine(string script, string shell, int line)
    {
        var found = OpaqueScan.Scan(script, shell).ShouldHaveSingleItem();

        found.Line.ShouldBe(line);
        found.Text.ShouldBe(script.Split('\n')[line - 1].Trim());
        found.Reason.ShouldContain("cannot be read");
    }
}
