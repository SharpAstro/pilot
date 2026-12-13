#!/usr/bin/env python
"""Choose one version of a repo's codec packages before restore, and check that a restore held it.

The packages of one push (SharpAstro.Png, Jpeg, Webp and their SharpAstro.* dependencies) are published one after
another, so nuget.org can serve Webp 3.45.2541 before its Codecs.Abstractions 3.45.2541 (2026-12-12, pilot #1813).
A floating pin then restores a version that cannot be completed. This script picks the newest version served whole.

    python build/codecs_version.py resolve <props> <variable> [--source <flat-container URL or folder>]
    python build/codecs_version.py check-assets <props> <variable> <version> <packages> <assets.json>...

resolve: reads <variable> (say SharpAstroCodecsVersion, 3.45.*) from the props file and the PackageVersion ids whose
Version is exactly $(<variable>). A candidate is every version of those ids matching the wildcard (stable only,
unless the wildcard has a prerelease part; an exact value is its only candidate), newest first. It passes when every
id has it and every SharpAstro.* dependency in each nuspec (any target-framework group, a range's lower bound) is
served, followed transitively. stderr gets one line: `Codecs <V>`, plus `(<newer>: <id> not served yet, ...)` when a
newer candidate was passed over. stdout gets `version=<V>` and `packages=<comma list>` (the ids plus the
dependencies at V), so a workflow appends stdout to $GITHUB_OUTPUT. Exit 1 when no candidate passes.
--source defaults to https://api.nuget.org/v3-flatcontainer; a folder laid out as <id lower>/index.json and
<id lower>/<version>/<id lower>.nuspec works too (the tests use one).

check-assets: <packages> is resolve's comma list. For each project.assets.json and each graph in its targets, the
named packages present are compared with <version>. A graph where none is on the variable's wildcard line is
skipped and named (a package held there by another dependency's floor). In every other graph a named package
off the wildcard line (Jpeg 3.14.891 through Console.Lib's floor) is noted and not checked; one on the line must be at
<version>. Exit 1 on a mismatch, or when no graph was checked at all (a wrong glob is no pass).

tianwen runs it unchanged: `resolve Directory.Packages.props SharpAstroCodecsVersion` (3.43.*).

Exit codes: 0 fine, 1 a finding, 2 the script's own failure (unreadable props, a variable no PackageVersion uses,
nuget.org unreachable). stdlib only, Python 3.12+.
"""
import json
import os
import re
import time
import sys
import traceback
import urllib.request
import xml.etree.ElementTree as ET

FLAT = "https://api.nuget.org/v3-flatcontainer"


class Failure(Exception):
    """The script's own failure (exit 2)."""


def fetch(source, rel):
    if re.match(r"https?://", source):
        last = None
        for attempt in range(3):
            if attempt:
                time.sleep(2 * attempt)  # bounded: two short pauses at most
            try:
                with urllib.request.urlopen(f"{source.rstrip('/')}/{rel}", timeout=30) as r:
                    return r.read()
            except urllib.error.HTTPError as e:
                if e.code == 404:
                    return None
                last = e
                if e.code < 500:
                    break
            except Exception as e:
                last = e
        raise Failure(f"{source}/{rel}: {last}")
    path = os.path.join(source, *rel.split("/"))
    if not os.path.isfile(path):
        return None
    with open(path, "rb") as f:
        return f.read()


def vkey(version):
    core, _, pre = version.partition("-")
    nums = [int(p) if p.isdigit() else 0 for p in core.split(".")]
    return nums + [0] * (4 - len(nums)), pre == "", pre


def read_props(path, variable):
    try:
        root = ET.parse(path).getroot()
    except Exception as e:
        raise Failure(f"cannot read {path}: {e}")
    value = None
    for el in root.iter(variable):
        value = (el.text or "").strip()
    if not value:
        raise Failure(f"{path} does not define {variable}")
    ref = f"$({variable})"
    ids = [e.get("Include") for e in root.iter("PackageVersion") if e.get("Version") == ref and e.get("Include")]
    if not ids:
        raise Failure(f"no PackageVersion in {path} uses {ref}")
    return value, ids


class Feed:
    def __init__(self, source):
        self.source = source
        self._index = {}
        self._deps = {}

    def versions(self, pkg):
        k = pkg.lower()
        if k not in self._index:
            raw = fetch(self.source, f"{k}/index.json")
            self._index[k] = json.loads(raw)["versions"] if raw else []
        return self._index[k]

    def deps(self, pkg, version):
        """(id, lower bound) of each SharpAstro.* dependency, any group; None when the nuspec is absent."""
        k = (pkg.lower(), version)
        if k not in self._deps:
            raw = fetch(self.source, f"{k[0]}/{version}/{k[0]}.nuspec")
            if raw is None:
                self._deps[k] = None
            else:
                out = {}
                for el in ET.fromstring(raw).iter():
                    if el.tag.rsplit("}", 1)[-1] == "dependency" and (el.get("id") or "").lower().startswith("sharpastro."):
                        rng = (el.get("version") or "").strip().lstrip("[(")
                        low = rng.split(",")[0].strip().rstrip("])")
                        out[el.get("id")] = low
                self._deps[k] = sorted(out.items())
        return self._deps[k]


def candidates(wildcard, published):
    if "*" not in wildcard:
        return [wildcard]
    prefix = wildcard.split("*")[0]
    pre = "-" in wildcard
    return sorted((v for v in published if v.startswith(prefix) and (pre or "-" not in v)), key=vkey, reverse=True)


def check(feed, ids, version):
    """(missing ids, named packages) for one candidate: ids and every SharpAstro.* dependency, transitively."""
    missing, named, seen = [], [], set()
    todo = [(i, version) for i in ids]
    while todo:
        pkg, v = todo.pop(0)
        if (pkg.lower(), v) in seen:
            continue
        seen.add((pkg.lower(), v))
        if v not in feed.versions(pkg):
            missing.append(pkg)
            continue
        if v == version and pkg not in named:
            named.append(pkg)
        deps = feed.deps(pkg, v)
        if deps is None:
            missing.append(pkg)
            continue
        todo.extend((d, low) for d, low in deps if low)
    return missing, named


def resolve(props, variable, source=FLAT):
    """(version, packages, passed-over [(version, missing)]); version None when no candidate passes."""
    wildcard, ids = read_props(props, variable)
    feed = Feed(source)
    pool = sorted({v for i in ids for v in feed.versions(i)}, key=vkey) if "*" in wildcard else []
    passed = []
    for v in candidates(wildcard, pool):
        missing, named = check(feed, ids, v)
        if not missing:
            return v, named, passed
        passed.append((v, list(dict.fromkeys(missing))))
    return None, [], passed


def cmd_resolve(args):
    source = FLAT
    if "--source" in args:
        i = args.index("--source")
        source = args[i + 1]
        args = args[:i] + args[i + 2:]
    if len(args) != 2:
        raise Failure("usage: resolve <props> <variable> [--source <url or folder>]")
    version, packages, passed = resolve(args[0], args[1], source)
    if version is None:
        top = "; ".join(f"{v}: {', '.join(m)} not served yet" for v, m in passed[:3]) or "no candidate versions"
        print(f"Codecs: no version served complete ({top})", file=sys.stderr)
        return 1
    note = f" ({', '.join(f'{v}: {m[0]} not served yet' for v, m in passed[:1])})" if passed else ""
    print(f"Codecs {version}{note}", file=sys.stderr)
    print(f"version={version}")
    print(f"packages={','.join(packages)}")
    return 0


def cmd_assets(args):
    if len(args) < 5:
        raise Failure("usage: check-assets <props> <variable> <version> <packages> <assets.json>...")
    props, variable, version, packages = args[:4]
    wildcard, _ = read_props(props, variable)
    prefix = wildcard.split("*")[0]
    names = {p.lower() for p in packages.split(",") if p}
    bad = checked = 0
    for path in args[4:]:
        try:
            with open(path, encoding="utf-8") as f:
                targets = json.load(f).get("targets", {})
        except Exception as e:
            raise Failure(f"cannot read {path}: {e}")
        ok = skipped = 0
        notes = []
        for graph, entries in targets.items():
            held = {}
            for entry in entries:
                if "/" not in entry:
                    continue
                pid, _, pv = entry.partition("/")
                if pid.lower() in names:
                    held[pid] = pv
            if not held:
                continue
            if not any(pv.startswith(prefix) for pv in held.values()):
                skipped += 1
                notes.append(f"skipped {graph} (holds " + ", ".join(f"{k} {v}" for k, v in held.items()) + ")")
                continue
            checked += 1
            for k, v in held.items():
                if not v.startswith(prefix):
                    notes.append(f"{graph}: {k} {v} is another dependency's floor, not checked")
            wrong = {k: v for k, v in held.items() if v.startswith(prefix) and v != version}
            if wrong:
                bad += 1
                for k, v in wrong.items():
                    print(f"FAIL {path}: {graph}: {k} {v}, expected {version}")
            else:
                ok += 1
        print(f"{path}: {ok} graph(s) at {version}, {skipped} skipped" + "".join(f"; {n}" for n in notes))
    if checked == 0:
        print("FAIL: no graph checked at all (a wrong glob?)")
        return 1
    return 1 if bad else 0


def main(argv):
    try:
        if not argv or argv[0] not in ("resolve", "check-assets"):
            raise Failure("usage: codecs_version.py resolve|check-assets ... (see the module docstring)")
        return (cmd_resolve if argv[0] == "resolve" else cmd_assets)(argv[1:])
    except Failure as e:
        print(f"codecs_version.py: {e}", file=sys.stderr)
        return 2
    except Exception:
        traceback.print_exc()
        return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
