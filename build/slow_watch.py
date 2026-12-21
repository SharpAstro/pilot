#!/usr/bin/env python
"""Run a command under a sampler and a watchdog, so a hang leaves evidence a force-cancel cannot erase (pilot #1986).

    python build/slow_watch.py --interval 60 --deadline 900 --label "slow (windows-latest, m-to-z)" \
        --file src/Pilot.Node.Tests/TestResults/watch/samples.txt --dump-dir src/Pilot.Node.Tests/TestResults/still-running \
        -- dotnet test ...

Sampler: every --interval seconds one line to stdout (and appended to --file): free physical memory and commit, the machine's
process count, and for the test-host tree (testhost, dotnet, git, gh, pwsh, claude) its count, summed working set and handles,
plus the 3 largest processes by working set. Inside GitHub Actions the same lines also go to one check run named --label,
created at the first sample already completed with conclusion neutral (so nothing waits on it or fails over it) and rewritten
each sample, through `gh api` with GH_TOKEN. Outside Actions, or when GitHub refuses, one stderr line says so and the watch goes on.

Watchdog: at --deadline seconds the command's own tree and the other test-host processes are printed, the command's .NET
processes are dumped (dotnet-dump, best effort; only the child's descendants: testhost first, then the test assembly's own runner,
which holds the hung tests' stacks, then dotnet), the whole tree is killed and the exit code is 124. Everything after the deadline
shares one budget (WATCHDOG_WORST_SECONDS) so the watch ends before its step's 20 minute limit; see the constants. A child that ends first is never touched; its exit code is passed through.
Waits are timed waits on the child's exit. stdlib only.
"""
import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import time

TREE_NAMES = ("testhost", "dotnet", "git", "gh", "pwsh", "claude")
# Processes a test run starts that are never .NET, so never worth a dump: conhost is a console, the rest are tools the tests or the
# shell start. Every other descendant of the command is tried, since the test assembly's runner is named after the assembly
# (Pilot.Node.Tests under testhost with xunit.v3's VSTest adapter) and cannot be listed by name. A git helper (git-remote-https) counts as git.
NOT_DOTNET = ("conhost", "git", "gh", "pwsh", "powershell", "bash", "sh", "cmd", "claude", "python", "node")
# The watchdog's one budget, so a deadline of 900 s ends well inside the step's `timeout-minutes: 20` (1200 s). After the last
# wait the watch takes one sample (pwsh Get-Process at most SAMPLE_BOUND, then the check run push at most PUSH_BOUND), then the
# dotnet-dump install and the dumps share DUMP_BUDGET counted from the watchdog's start, then the kill (taskkill and the wait for the
# child) at most KILL_BOUND, then the last push. Worst case 900 + 90 + 90 + 45 + 30 = 1155 s.
SAMPLE_BOUND_SECONDS = 60
PUSH_BOUND_SECONDS = 30
DUMP_BUDGET_SECONDS = 90
KILL_TASKKILL_SECONDS = 30
KILL_WAIT_SECONDS = 15
KILL_BOUND_SECONDS = KILL_TASKKILL_SECONDS + KILL_WAIT_SECONDS
WATCHDOG_WORST_SECONDS = SAMPLE_BOUND_SECONDS + PUSH_BOUND_SECONDS + DUMP_BUDGET_SECONDS + KILL_BOUND_SECONDS + PUSH_BOUND_SECONDS
SUMMARY_LIMIT = 60000


def is_tree_process(name):
    """True for a process of the test-host tree: its name (without .exe) is one of TREE_NAMES or starts with testhost."""
    base = base_name(name)
    return base in TREE_NAMES or base.startswith("testhost")


def format_sample(stamp, mem, procs):
    """One sample line. mem: dict(free_mb, commit_mb) (None for unknown); procs: list of dict(pid, name, ws, handles)."""
    def mb(value):
        return "?" if value is None else str(int(value))

    tree = [p for p in procs if is_tree_process(p["name"])]
    ws = sum(p["ws"] for p in tree) // (1024 * 1024)
    handles = sum(p["handles"] for p in tree)
    top = sorted(procs, key=lambda p: p["ws"], reverse=True)[:3]
    tops = ", ".join(f"{p['name']}({p['pid']}) {p['ws'] // (1024 * 1024)}MB" for p in top)
    return (f"{stamp} free={mb(mem.get('free_mb'))}MB commit={mb(mem.get('commit_mb'))}MB procs={len(procs)} "
            f"tree={len(tree)} tree_ws={ws}MB tree_handles={handles} top3=[{tops}]")


def head_sha(env):
    """The commit a check run belongs to: a pull_request's head, not github.sha (the merge commit the PR never shows)."""
    return env.get("PR_HEAD_SHA") or env.get("GITHUB_SHA") or ""


def check_run_payload(label, sha, lines, done=False):
    """The body of the one check run: completed and neutral from the first sample, so nothing waits on it or fails over it."""
    text = "\n".join(lines)
    if len(text) > SUMMARY_LIMIT:
        text = text[-SUMMARY_LIMIT:]
    return {
        "name": label,
        "head_sha": sha,
        "status": "completed",
        "conclusion": "neutral",
        "output": {
            "title": f"{len(lines)} samples" + (" (finished)" if done else ""),
            "summary": "```\n" + text + "\n```",
        },
    }


def watch_deadline(started, now, deadline):
    """Seconds left until the deadline, never negative."""
    return max(0.0, deadline - (now - started))


class Reporter:
    """The GitHub check run channel. Says once on stderr when it cannot work and never raises."""

    def __init__(self, label, env, run=subprocess.run, err=sys.stderr):
        self.label, self.env, self.run, self.err = label, env, run, err
        self.check_id = None
        self.dead = False
        self.repo = env.get("GITHUB_REPOSITORY", "")
        self.sha = head_sha(env)
        if env.get("GITHUB_ACTIONS") != "true" or not env.get("GH_TOKEN") or not self.repo or not self.sha:
            self._give_up("not in GitHub Actions with GH_TOKEN, so no check run")

    def _give_up(self, why):
        if not self.dead:
            self.dead = True
            print(f"slow_watch: {why}; continuing without the GitHub channel", file=self.err, flush=True)

    def push(self, lines, done=False):
        if self.dead:
            return
        payload = check_run_payload(self.label, self.sha, lines, done)
        if self.check_id is None:
            args = ["gh", "api", "-X", "POST", f"repos/{self.repo}/check-runs", "--input", "-"]
        else:
            payload.pop("head_sha")
            payload.pop("name")
            args = ["gh", "api", "-X", "PATCH", f"repos/{self.repo}/check-runs/{self.check_id}", "--input", "-"]
        try:
            r = self.run(args, input=json.dumps(payload), capture_output=True, text=True, timeout=PUSH_BOUND_SECONDS)
            if r.returncode != 0:
                self._give_up(f"GitHub refused the check run ({(r.stderr or '').strip()[:200]})")
                return
            if self.check_id is None:
                self.check_id = json.loads(r.stdout)["id"]
        except Exception as e:  # the channel never fails the step
            self._give_up(f"the check run call failed ({e})")


def read_processes_linux():
    procs = []
    page = os.sysconf("SC_PAGE_SIZE")
    for pid in os.listdir("/proc"):
        if not pid.isdigit():
            continue
        try:
            with open(f"/proc/{pid}/stat") as f:
                stat = f.read()
            name = stat[stat.index("(") + 1:stat.rindex(")")]
            ppid = int(stat[stat.rindex(")") + 1:].split()[1])
            with open(f"/proc/{pid}/statm") as f:
                rss = int(f.read().split()[1]) * page
            try:
                handles = len(os.listdir(f"/proc/{pid}/fd"))
            except OSError:
                handles = 0
            procs.append({"pid": int(pid), "ppid": ppid, "name": name, "ws": rss, "handles": handles})
        except (OSError, ValueError):
            continue
    return procs


def read_memory_linux():
    info = {}
    with open("/proc/meminfo") as f:
        for line in f:
            k, _, v = line.partition(":")
            info[k] = int(v.split()[0]) // 1024
    committed = info.get("Committed_AS")
    return {"free_mb": info.get("MemAvailable"), "commit_mb": committed}


def read_processes_windows():
    script = "Get-Process | ForEach-Object { \"$($_.Id)|$($_.ProcessName)|$($_.WorkingSet64)|$($_.HandleCount)|$($_.Parent.Id)\" }"
    out = subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-Command", script], capture_output=True, text=True,
                         timeout=SAMPLE_BOUND_SECONDS).stdout
    procs = []
    for line in out.splitlines():
        parts = line.strip().split("|")
        if len(parts) == 5 and parts[0].isdigit():
            ppid = int(parts[4]) if parts[4].isdigit() else None
            procs.append({"pid": int(parts[0]), "ppid": ppid, "name": parts[1], "ws": int(parts[2] or 0), "handles": int(parts[3] or 0)})
    return procs


def read_memory_windows():
    import ctypes

    class Status(ctypes.Structure):
        _fields_ = [("dwLength", ctypes.c_ulong), ("dwMemoryLoad", ctypes.c_ulong), ("ullTotalPhys", ctypes.c_ulonglong),
                    ("ullAvailPhys", ctypes.c_ulonglong), ("ullTotalPageFile", ctypes.c_ulonglong),
                    ("ullAvailPageFile", ctypes.c_ulonglong), ("ullTotalVirtual", ctypes.c_ulonglong),
                    ("ullAvailVirtual", ctypes.c_ulonglong), ("ullAvailExtendedVirtual", ctypes.c_ulonglong)]

    s = Status()
    s.dwLength = ctypes.sizeof(Status)
    ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(s))
    mb = 1024 * 1024
    return {"free_mb": s.ullAvailPhys // mb, "commit_mb": (s.ullTotalPageFile - s.ullAvailPageFile) // mb}


def read_machine():
    try:
        if os.name == "nt":
            return read_memory_windows(), read_processes_windows()
        return read_memory_linux(), read_processes_linux()
    except Exception as e:
        print(f"slow_watch: sampling failed ({e})", file=sys.stderr, flush=True)
        return {}, []


def kill_tree(child):
    """Bounded by KILL_BOUND_SECONDS: taskkill (or the process group's SIGKILL), then a short wait for the child."""
    if os.name == "nt":
        try:
            subprocess.run(["taskkill", "/F", "/T", "/PID", str(child.pid)], capture_output=True, timeout=KILL_TASKKILL_SECONDS)
        except subprocess.TimeoutExpired:
            child.kill()
    else:
        import signal
        try:
            os.killpg(child.pid, signal.SIGKILL)
        except OSError:
            child.kill()
    try:
        child.wait(timeout=KILL_WAIT_SECONDS)
    except subprocess.TimeoutExpired:
        pass


def descendants(procs, root_pid):
    """The processes below root_pid in procs (by ppid), nearest first. A pid reused under a dead parent is not followed past root."""
    children = {}
    for p in procs:
        if p.get("ppid") is not None:
            children.setdefault(p["ppid"], []).append(p)
    found, frontier, seen = [], [root_pid], {root_pid}
    while frontier:
        nxt = []
        for pid in frontier:
            for c in children.get(pid, []):
                if c["pid"] not in seen:
                    seen.add(c["pid"])
                    found.append(c)
                    nxt.append(c["pid"])
        frontier = nxt
    return found


def base_name(name):
    """A process name without .exe, lower case."""
    return re.sub(r"\.exe$", "", name.lower())


def is_not_dotnet(name):
    """True for a process that is clearly not .NET (NOT_DOTNET, or a git helper), so a dump of it would only spend the budget."""
    base = base_name(name)
    return base in NOT_DOTNET or base.startswith("git-")


def dump_candidates(procs, root_pid):
    """What the watchdog dumps: the command's own descendants that may run .NET. The test hosts first, then every other one (the
    test assembly's runner, where the hung tests' stacks are), then dotnet (the CLI and vstest.console). Nothing that is clearly not
    .NET (conhost, git, a shell), and never a process outside the command's tree (the Build step's MSBuild nodes and compiler server
    are not the hang)."""
    tree = [p for p in descendants(procs, root_pid) if p["pid"] != os.getpid() and not is_not_dotnet(p["name"])]
    hosts = [p for p in tree if base_name(p["name"]).startswith("testhost")]
    dotnet = [p for p in tree if base_name(p["name"]) == "dotnet"]
    runners = [p for p in tree if p not in hosts and p not in dotnet]
    return hosts + runners + dotnet


def watchdog_listing(procs, root_pid):
    """The lines the watchdog prints before it dumps: the command's own tree (the command, then every descendant nearest first,
    whatever its name, so the test assembly's runner shows), then the other test-host processes on the machine by working set."""
    def line(p):
        return f"  {p['pid']} {p['name']} ws={p['ws'] // (1024 * 1024)}MB handles={p['handles']}"

    tree = [p for p in procs if p["pid"] == root_pid] + descendants(procs, root_pid)
    mine = {p["pid"] for p in tree}
    rest = [p for p in sorted(procs, key=lambda p: p["ws"], reverse=True) if is_tree_process(p["name"]) and p["pid"] not in mine]
    return ([f"the command's tree ({len(tree)}):"] + [line(p) for p in tree]
            + [f"other test-host processes ({len(rest)}):"] + [line(p) for p in rest])


def dump_hosts(dump_dir, procs, root_pid, until, run=subprocess.run, clock=time.monotonic, err=sys.stderr, out=sys.stdout):
    """Best effort: a mini dump of each of dump_candidates, all of it (the dotnet-dump install included) ending by `until` on
    `clock`. Returns the pids it tried."""
    hosts = dump_candidates(procs, root_pid)
    if not hosts:
        print("slow_watch: no .NET process under the command to dump", file=out, flush=True)
        return []
    tool = shutil.which("dotnet-dump") or os.path.join(os.path.expanduser("~"), ".dotnet", "tools", "dotnet-dump")
    if not shutil.which("dotnet-dump") and not os.path.exists(tool) and not os.path.exists(tool + ".exe"):
        left = until - clock()
        if left <= 0:
            print("slow_watch: no budget left to install dotnet-dump", file=err, flush=True)
            return []
        try:
            run(["dotnet", "tool", "install", "--global", "dotnet-dump"], capture_output=True, text=True, timeout=left)
        except Exception as e:
            print(f"slow_watch: dotnet-dump not installed ({e})", file=err, flush=True)
    os.makedirs(dump_dir, exist_ok=True)
    tried = []
    for h in hosts:
        left = until - clock()
        if left <= 0:
            print(f"slow_watch: dump budget spent; {len(hosts) - len(tried)} not dumped", file=err, flush=True)
            break
        tried.append(h["pid"])
        path = os.path.join(dump_dir, f"{h['name']}-{h['pid']}.dmp")
        try:
            r = run([tool, "collect", "--process-id", str(h["pid"]), "--type", "Mini", "--output", path],
                    capture_output=True, text=True, timeout=min(left, 60))
            print(f"slow_watch: dump of {h['name']}({h['pid']}): exit {r.returncode}", file=out, flush=True)
        except Exception as e:
            print(f"slow_watch: dump of {h['name']}({h['pid']}) failed ({e})", file=out, flush=True)
    return tried


def watch(command, interval, deadline, label, sample_file, dump_dir, env=None, clock=time.monotonic, sampler=read_machine,
          reporter=None, popen=subprocess.Popen, dumper=dump_hosts, killer=kill_tree, out=sys.stdout, err=sys.stderr):
    env = os.environ if env is None else env
    reporter = reporter or Reporter(label, env)
    if sample_file:
        os.makedirs(os.path.dirname(os.path.abspath(sample_file)), exist_ok=True)
    kwargs = {"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if os.name == "nt" else {"start_new_session": True}
    child = popen(command, **kwargs)
    started = clock()
    lines = []

    def sample():
        mem, procs = sampler()
        line = format_sample(time.strftime("%H:%M:%SZ", time.gmtime()), mem, procs)
        lines.append(line)
        print(line, file=out, flush=True)
        if sample_file:
            with open(sample_file, "a", encoding="utf-8") as f:
                f.write(line + "\n")
        reporter.push(lines)
        return procs

    while True:
        procs = sample()
        left = watch_deadline(started, clock(), deadline)
        if left <= 0:
            print(f"slow_watch: watchdog: the command ran past its {deadline}s deadline; dumping and killing the tree", file=err, flush=True)
            for listed in watchdog_listing(procs, child.pid):
                print(listed, file=out, flush=True)
            try:
                dumper(dump_dir, procs, child.pid, clock() + DUMP_BUDGET_SECONDS)
            except Exception as e:
                print(f"slow_watch: dump failed ({e})", file=err, flush=True)
            killer(child)
            lines.append(f"watchdog: killed after {deadline}s")
            reporter.push(lines, done=True)
            return 124
        try:
            code = child.wait(timeout=min(interval, left))
            lines.append(f"command exited {code}")
            reporter.push(lines, done=True)
            return code
        except subprocess.TimeoutExpired:
            continue


def main(argv=None):
    argv = list(sys.argv[1:] if argv is None else argv)
    if "--" not in argv:
        print("usage: slow_watch.py [options] -- command...", file=sys.stderr)
        return 2
    i = argv.index("--")
    command = argv[i + 1:]
    p = argparse.ArgumentParser()
    p.add_argument("--interval", type=float, default=60)
    p.add_argument("--deadline", type=float, default=900)
    p.add_argument("--label", default="slow samples")
    p.add_argument("--file", default="")
    p.add_argument("--dump-dir", default="TestResults/still-running")
    a = p.parse_args(argv[:i])
    if not command:
        print("slow_watch.py: no command after --", file=sys.stderr)
        return 2
    return watch(command, a.interval, a.deadline, a.label, a.file, a.dump_dir)


if __name__ == "__main__":
    sys.exit(main())
