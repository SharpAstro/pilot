import io
import subprocess
import sys
import unittest
from types import SimpleNamespace
from unittest import mock

sys.path.insert(0, __file__.rsplit("build", 1)[0] + "build")
import slow_watch as w  # noqa: E402

MB = 1024 * 1024


def proc(pid, name, ws_mb, handles=10, ppid=None):
    return {"pid": pid, "ppid": ppid, "name": name, "ws": ws_mb * MB, "handles": handles}


class FakeClock:
    def __init__(self):
        self.t = 0.0

    def __call__(self):
        return self.t


class FakeChild:
    """Ends at `ends_at` fake seconds with `code`, or never (None). wait() advances the fake clock; no real wait."""

    def __init__(self, clock, ends_at, code=0):
        self.clock, self.ends_at, self.code, self.pid, self.killed = clock, ends_at, code, 4242, False

    def wait(self, timeout=None):
        if self.ends_at is not None and self.ends_at <= self.clock.t + timeout:
            self.clock.t = self.ends_at
            return self.code
        self.clock.t += timeout
        raise subprocess.TimeoutExpired("fake", timeout)


class FakeReporter:
    def __init__(self):
        self.pushes = []

    def push(self, lines, done=False):
        self.pushes.append((len(lines), done))


def run_watch(ends_at, code=0, interval=60, deadline=900):
    clock = FakeClock()
    child = FakeChild(clock, ends_at, code)
    killed, dumped = [], []
    out, err = io.StringIO(), io.StringIO()
    rep = FakeReporter()
    result = w.watch(["x"], interval, deadline, "label", "", "dumps", env={}, clock=clock,
                     sampler=lambda: ({"free_mb": 1000, "commit_mb": 2000}, [proc(1, "testhost", 500), proc(2, "bash", 5)]),
                     reporter=rep, popen=lambda *a, **k: child, dumper=lambda d, p, root, until: dumped.append((d, root, until)),
                     killer=lambda c: killed.append(c), out=out, err=err)
    return result, killed, dumped, out.getvalue(), err.getvalue(), rep, clock


class TreeTests(unittest.TestCase):
    def test_names(self):
        for n in ("testhost", "testhost.net10.0.x64", "dotnet.exe", "git", "gh.exe", "pwsh", "claude"):
            self.assertTrue(w.is_tree_process(n), n)
        for n in ("bash", "python", "explorer"):
            self.assertFalse(w.is_tree_process(n), n)


class SampleTests(unittest.TestCase):
    def test_line(self):
        procs = [proc(1, "testhost", 500, 100), proc(2, "git", 20, 5), proc(3, "bash", 50), proc(4, "explorer", 900), proc(5, "x", 1)]
        line = w.format_sample("12:00:00Z", {"free_mb": 1234, "commit_mb": None}, procs)
        self.assertIn("free=1234MB", line)
        self.assertIn("commit=?MB", line)
        self.assertIn("procs=5", line)
        self.assertIn("tree=2 tree_ws=520MB tree_handles=105", line)
        self.assertIn("top3=[explorer(4) 900MB, testhost(1) 500MB, bash(3) 50MB]", line)


class PayloadTests(unittest.TestCase):
    def test_neutral_and_completed(self):
        p = w.check_run_payload("slow samples (a, b)", "abc", ["l1", "l2"])
        self.assertEqual(("completed", "neutral", "abc", "slow samples (a, b)"), (p["status"], p["conclusion"], p["head_sha"], p["name"]))
        self.assertIn("l2", p["output"]["summary"])
        self.assertEqual("2 samples", p["output"]["title"])

    def test_head_sha_prefers_the_pr_head(self):
        self.assertEqual("head", w.head_sha({"PR_HEAD_SHA": "head", "GITHUB_SHA": "merge"}))
        self.assertEqual("push", w.head_sha({"GITHUB_SHA": "push"}))
        self.assertEqual("push", w.head_sha({"PR_HEAD_SHA": "", "GITHUB_SHA": "push"}))

    def test_summary_is_bounded(self):
        p = w.check_run_payload("n", "s", ["x" * 1000] * 200)
        self.assertLess(len(p["output"]["summary"]), w.SUMMARY_LIMIT + 20)

    def test_reporter_outside_actions_says_once_and_never_raises(self):
        err = io.StringIO()
        r = w.Reporter("n", {}, err=err)
        r.push(["a"])
        r.push(["b"])
        self.assertEqual(1, err.getvalue().count("continuing without the GitHub channel"))

    def test_reporter_creates_then_patches(self):
        calls = []

        def run(args, **kw):
            calls.append((args, kw["input"]))
            return SimpleNamespace(returncode=0, stdout='{"id": 77}', stderr="")

        env = {"GITHUB_ACTIONS": "true", "GH_TOKEN": "t", "GITHUB_REPOSITORY": "o/r", "PR_HEAD_SHA": "h"}
        r = w.Reporter("n", env, run=run)
        r.push(["a"])
        r.push(["a", "b"])
        self.assertIn("POST", calls[0][0])
        self.assertIn("repos/o/r/check-runs", calls[0][0])
        self.assertIn("PATCH", calls[1][0])
        self.assertIn("repos/o/r/check-runs/77", calls[1][0])
        self.assertNotIn("head_sha", calls[1][1])

    def test_reporter_refusal_is_not_fatal(self):
        err = io.StringIO()
        env = {"GITHUB_ACTIONS": "true", "GH_TOKEN": "t", "GITHUB_REPOSITORY": "o/r", "GITHUB_SHA": "h"}
        r = w.Reporter("n", env, run=lambda *a, **k: SimpleNamespace(returncode=1, stdout="", stderr="403"), err=err)
        r.push(["a"])
        r.push(["a"])
        self.assertIn("refused", err.getvalue())


class WatchTests(unittest.TestCase):
    def test_deadline_math(self):
        self.assertEqual(30, w.watch_deadline(0, 70, 100))
        self.assertEqual(0, w.watch_deadline(0, 500, 100))

    def test_exit_code_passes_through(self):
        for code in (0, 1, 8, 3):
            result, killed, dumped, *_ = run_watch(ends_at=100, code=code)
            self.assertEqual(code, result)
            self.assertEqual([], killed)
            self.assertEqual([], dumped)

    def test_child_that_ends_before_the_deadline_is_never_touched(self):
        result, killed, dumped, out, err, rep, clock = run_watch(ends_at=899, code=0)
        self.assertEqual(0, result)
        self.assertEqual([], killed)
        self.assertNotIn("watchdog", err)
        self.assertEqual(899, clock.t)

    def test_sampling_once_per_interval(self):
        _, _, _, out, _, rep, _ = run_watch(ends_at=200, interval=60)
        self.assertEqual(4, out.count("free="))  # at 0, 60, 120, 180
        self.assertTrue(rep.pushes[-1][1])

    def test_watchdog_dumps_kills_and_exits_124(self):
        result, killed, dumped, out, err, rep, clock = run_watch(ends_at=None, deadline=900)
        self.assertEqual(124, result)
        self.assertEqual(1, len(killed))
        self.assertEqual([("dumps", 4242, 900 + w.DUMP_BUDGET_SECONDS)], dumped)
        self.assertIn("watchdog", err)
        self.assertIn("900s deadline", err)
        self.assertEqual(900, clock.t)
        self.assertIn("testhost", out)


# The #1986 shape of a slow shard's machine: the watch (python, 100) runs dotnet test (4242), which runs the test host; the test
# host runs the test assembly's runner (Pilot.Node.Tests, xunit.v3's VSTest adapter, as job j14808 saw it) with its console, and
# the tests start git; the Build step of the same job left an MSBuild node and the compiler server, and the runner has its own
# dotnet. Only 4242's tree is dumped, and of it only what may run .NET.
MACHINE = [
    proc(100, "python", 20, ppid=1),
    proc(4242, "dotnet", 200, ppid=100),
    proc(5000, "testhost", 900, ppid=4242),
    proc(5001, "git", 5, ppid=5000),
    proc(5002, "dotnet", 50, ppid=5000),
    proc(5003, "Pilot.Node.Tests", 220, ppid=5000),
    proc(5004, "conhost", 7, ppid=5000),
    proc(5005, "git-remote-https.exe", 3, ppid=5001),
    proc(700, "dotnet", 400, ppid=1),       # MSBuild node from the Build step
    proc(701, "dotnet", 300, ppid=1),       # VBCSCompiler server
    proc(702, "testhost.x64", 100, ppid=1), # a test host that is not the command's
]


class DumpTargetTests(unittest.TestCase):
    def test_descendants_follow_the_parent_links(self):
        self.assertEqual([5000, 5001, 5002, 5003, 5004, 5005], [p["pid"] for p in w.descendants(MACHINE, 4242)])

    def test_only_the_commands_tree_testhost_first_then_the_runner(self):
        # The runner holds the hung tests' stacks, so it is dumped (#1986 round 3); conhost and git are not .NET and are not.
        self.assertEqual([5000, 5003, 5002], [p["pid"] for p in w.dump_candidates(MACHINE, 4242)])

    def test_a_process_outside_the_tree_or_not_dotnet_is_never_a_candidate(self):
        pids = {p["pid"] for p in w.dump_candidates(MACHINE, 4242)}
        for outside in (100, 4242, 700, 701, 702):
            self.assertNotIn(outside, pids)
        for not_dotnet in (5001, 5004, 5005):
            self.assertNotIn(not_dotnet, pids)

    def test_the_listing_shows_the_commands_whole_tree_then_the_other_test_hosts(self):
        lines = w.watchdog_listing(MACHINE, 4242)
        self.assertEqual("the command's tree (7):", lines[0])
        self.assertEqual(["4242", "5000", "5001", "5002", "5003", "5004", "5005"], [l.split()[0] for l in lines[1:8]])
        self.assertIn("  5003 Pilot.Node.Tests ws=220MB handles=10", lines)
        self.assertEqual("other test-host processes (3):", lines[8])
        self.assertEqual(["700", "701", "702"], [l.split()[0] for l in lines[9:]])

    def test_no_parent_links_dumps_nothing_rather_than_everything(self):
        flat = [dict(p, ppid=None) for p in MACHINE]
        self.assertEqual([], w.dump_candidates(flat, 4242))


class DumpBudgetTests(unittest.TestCase):
    def run_dump(self, installed, step=40):
        clock = FakeClock()
        calls = []

        def run(args, **kw):
            calls.append((list(args), kw["timeout"]))
            clock.t += min(step, kw["timeout"])
            return SimpleNamespace(returncode=0, stdout="", stderr="")

        with mock.patch.object(w.shutil, "which", return_value="dotnet-dump" if installed else None), \
                mock.patch.object(w.os.path, "exists", return_value=False), \
                mock.patch.object(w.os, "makedirs"):
            tried = w.dump_hosts("d", MACHINE, 4242, until=w.DUMP_BUDGET_SECONDS, run=run, clock=clock,
                                 err=io.StringIO(), out=io.StringIO())
        return tried, calls, clock

    def test_install_counts_against_the_same_budget(self):
        tried, calls, clock = self.run_dump(installed=False)
        self.assertEqual(["dotnet", "tool", "install", "--global", "dotnet-dump"], calls[0][0])
        self.assertEqual(w.DUMP_BUDGET_SECONDS, calls[0][1])
        self.assertEqual([5000, 5003], tried)        # 40 s install, 40 s testhost, the runner gets the 10 s left
        self.assertLessEqual(clock.t, w.DUMP_BUDGET_SECONDS)
        for _, timeout in calls:
            self.assertGreater(timeout, 0)

    def test_dumps_stop_when_the_budget_is_spent(self):
        tried, calls, clock = self.run_dump(installed=True, step=60)
        self.assertEqual([5000, 5003], tried)        # 60 s, then the 30 s left
        self.assertEqual(30, calls[1][1])
        self.assertLessEqual(clock.t, w.DUMP_BUDGET_SECONDS)
        tried, calls, clock = self.run_dump(installed=False, step=60)
        self.assertEqual([5000], tried)              # the install took 60 of the 90 s
        self.assertLessEqual(clock.t, w.DUMP_BUDGET_SECONDS)

    def test_the_test_host_is_dumped_first_then_the_runner(self):
        _, calls, _ = self.run_dump(installed=True, step=1)
        self.assertEqual(["5000", "5003", "5002"], [c[0][c[0].index("--process-id") + 1] for c in calls])

    def test_the_watchdog_ends_before_the_steps_limit(self):
        # The workflow runs the watch with --deadline 900 under `timeout-minutes: 20`; SlowShardWatchTests holds those two numbers.
        self.assertLess(900 + w.WATCHDOG_WORST_SECONDS, 20 * 60)
        self.assertEqual(w.KILL_BOUND_SECONDS, w.KILL_TASKKILL_SECONDS + w.KILL_WAIT_SECONDS)


if __name__ == "__main__":
    unittest.main()
