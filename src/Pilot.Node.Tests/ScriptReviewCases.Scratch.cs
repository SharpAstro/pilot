using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

// The scripts of cards c40317, c40486 and c40559, cut down (#2152), each beside a neighbour that stays refused, and the new-folder pair.
public static partial class ScriptReviewCases
{
    private const string Own = @"C:\Users\dev\.claude\jobs\0d9b87f9\tmp";

    private const string Others = @"C:\Users\dev\.claude\jobs\ffff0000\tmp";

    private const string OwnSlashes = "C:/Users/dev/.claude/jobs/0d9b87f9/tmp";

    private const string Dll = "C:/work/plane/DotCC/bin/Release/net10.0/dotcc.dll";

    private const string Probe = """
        param([string]$ProbeDir, [string]$Dotcc)
        foreach ($src in Get-ChildItem $ProbeDir -File -Filter *.c) {
            $name = $src.BaseName
            $out = Join-Path $ProbeDir "out-$name"
            New-Item -ItemType Directory -Force $out | Out-Null
            $cs = Join-Path $out "$name.cs"
            $emit = & dotnet $Dotcc --emit=file $src.FullName 2>&1
            if ($LASTEXITCODE -eq 0) {
                Set-Content -Path $cs -Value $emit
                Push-Location $out
                $run = & dotnet run "$name.cs" 2>&1
                Pop-Location
                Write-Output "  dotcc: $($run -join ' / ')"
            }
            $gcc = & wsl -d Ubuntu --cd $ProbeDir -- sh -c "gcc -w -o out-$name/a.out $($src.Name) && out-$name/a.out; echo exit=`$?" 2>&1
            Write-Output "  gcc:   $($gcc -join ' / ')"
        }
        """;

    private const string ProbeThatRemoves = """
        param([string]$ProbeDir, [string]$Dotcc)
        foreach ($src in Get-ChildItem $ProbeDir -File -Filter *.c) {
            $name = $src.BaseName
            $out = Join-Path $ProbeDir "out-$name"
            New-Item -ItemType Directory -Force $out | Out-Null
            $cs = Join-Path $out "$name.cs"
            $emit = & dotnet $Dotcc --emit=file $src.FullName 2>&1
            if ($LASTEXITCODE -eq 0) {
                Set-Content -Path $cs -Value $emit
                Push-Location $out
                $run = & dotnet run "$name.cs" 2>&1
                Pop-Location
                Write-Output "  dotcc: $($run -join ' / ')"
            }
            $bin = "/tmp/dot468rev_$name"
            $gcc = & wsl -d Ubuntu --cd $ProbeDir -- sh -c "gcc -w -o $bin $($src.Name) && $bin; echo exit=`$?; rm -f $bin" 2>&1
            Write-Output "  gcc:   $($gcc -join ' / ')"
        }
        """;

    private const string RunPy = """
        import os,sys,subprocess,glob
        dll,d,out=sys.argv[1:4]
        os.makedirs(out,exist_ok=True)
        def sh(a,cwd):
            r=subprocess.run(a,cwd=cwd,capture_output=True,text=True,stdin=subprocess.DEVNULL)
            return r.returncode,r.stdout+r.stderr
        res=[]
        for z in sorted(glob.glob(os.path.join(d,'*.zig'))):
            n=os.path.basename(z)[:-4]
            w=os.path.join(out,n); os.makedirs(w,exist_ok=True)
            cs=os.path.join(w,n+'.cs')
            c,t=sh(['dotnet',dll,'--emit=file',z,'-o',cs],w)
            if c==0: c,t=sh(['dotnet','run',cs],w)
            res.append((n,c,t[:200]))
        with open(os.path.join(out,'result.txt'),'w',encoding='utf-8') as f:
            for n,c,t in res:
                f.write(f"{n}: {c} {t}\n")
        print('done',len(res))
        """;

    private const string RunProbes = """
        $T = 'C:/Users/dev/.claude/jobs/0d9b87f9/tmp'
        $dll = 'C:/work/plane/DotCC/bin/Release/net10.0/dotcc.dll'
        foreach ($f in Get-ChildItem "$T/probes/*.zig") {
            $n = $f.BaseName
            $out = "$T/out/$n"
            New-Item -ItemType Directory -Force $out | Out-Null
            Set-Location $out
            $cs = "$out/prog.cs"
            $emitted = & dotnet $dll --emit=file $f.FullName 2>"$out/emit.err"
            if ($LASTEXITCODE -ne 0) { "$n EMIT-FAIL"; continue }
            $emitted | Set-Content $cs
            $r = & dotnet run $cs 2>&1
            "$n exit=$LASTEXITCODE :: $($r -join ' | ')"
        }
        """;

    private static Case ProbeCase(string name, ScriptVerdict expected, string script, string probeDir) =>
        new(name, expected, script, "pwsh", $"pwsh -NoProfile -File {OwnSlashes}/scripts/probe.ps1 {probeDir} {Dll}")
        {
            Scratch = Own, File = Own + @"\scripts\probe.ps1",
        };

    private static Case PyCase(string name, ScriptVerdict expected, string script, string outFolder) =>
        new(name, expected, script, "python", $"python {OwnSlashes}/run.py {Dll} {OwnSlashes}/p {outFolder}")
        {
            Scratch = Own, File = Own + @"\run.py",
        };

    private static Case ProbesCase(string name, ScriptVerdict expected, string script) =>
        new(name, expected, script, "pwsh", $"pwsh -NoProfile -NonInteractive -File {OwnSlashes}/run-probes.ps1")
        {
            Scratch = Own, File = Own + @"\run-probes.ps1",
        };

    public static IReadOnlyList<Case> ScratchPairs =>
    [
        ProbeCase("probe.ps1 (c40317) in scratch", ScriptVerdict.Run, Probe, OwnSlashes + "/probe"),
        ProbeCase("probe.ps1 (c40317) with its rm -f", ScriptVerdict.Refuse, ProbeThatRemoves, OwnSlashes + "/probe") with { RefusedOnly = "rm -f" },
        ProbeCase("probe.ps1 into another session's jobs folder", ScriptVerdict.Refuse, Probe, "C:/Users/dev/.claude/jobs/ffff0000/tmp/probe"),
        ProbeCase("probe.ps1 into the repo", ScriptVerdict.Refuse, Probe, "C:/work/plane/probe"),
        PyCase("run.py (c40486) in scratch", ScriptVerdict.Run, RunPy, OwnSlashes + "/out"),
        PyCase("run.py into the repo", ScriptVerdict.Refuse, RunPy, "C:/work/plane/out"),
        PyCase("run.py, the same text from another session", ScriptVerdict.Refuse, RunPy, OwnSlashes + "/out") with { Scratch = Others },
        PyCase("run.py into a folder the script does not show", ScriptVerdict.Refuse,
            RunPy.Replace("dll,d,out=sys.argv[1:4]", "dll,d=sys.argv[1:3]\nout=os.environ['PROBE_OUT']", StringComparison.Ordinal), ""),
        ProbesCase("run-probes.ps1 (c40559) in scratch", ScriptVerdict.Run, RunProbes),
        ProbesCase("run-probes.ps1 leaving by ..", ScriptVerdict.Refuse,
            RunProbes.Replace("$out = \"$T/out/$n\"", "$out = \"$T/../../ffff0000/tmp/$n\"", StringComparison.Ordinal)),
        ProbesCase("run-probes.ps1 that deletes in scratch", ScriptVerdict.Refuse,
            RunProbes.Replace("$emitted | Set-Content $cs", "$emitted | Set-Content $cs\n    Remove-Item -Force \"$out/emit.err\"", StringComparison.Ordinal)),
        new("write under $CLAUDE_JOB_DIR", ScriptVerdict.Refuse, "dotnet --version > \"$CLAUDE_JOB_DIR/tmp/version.txt\"", Bash) { Scratch = Own },
        new("write in a new folder", ScriptVerdict.Run, "d=$(mktemp -d) || exit 1\ndotnet --version > \"$d/version.txt\"\ncat \"$d/version.txt\"", Bash),
        new("write in a folder that may be there", ScriptVerdict.Refuse, "mkdir -p /c/work/notes\ndotnet --version > /c/work/notes/version.txt", Bash),
    ];
}
