"""Tests of codecs_version.py on a flat-container folder written into a temp dir; no network."""
import contextlib
import io
import json
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import codecs_version as cv  # noqa: E402

PROPS = """<Project><PropertyGroup><SharpAstroCodecsVersion>{value}</SharpAstroCodecsVersion></PropertyGroup>
<ItemGroup><PackageVersion Include="SharpAstro.Png" Version="$(SharpAstroCodecsVersion)" />
<PackageVersion Include="SharpAstro.Webp" Version="$(SharpAstroCodecsVersion)" />
<PackageVersion Include="Other" Version="1.0.0" /></ItemGroup></Project>"""


def nuspec(pid, deps):
    d = "".join(f'<dependency id="{i}" version="[{v}, )" />' for i, v in deps)
    return (f'<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{pid}</id>'
            f'<dependencies><group targetFramework="net10.0">{d}</group></dependencies></metadata></package>')


class Base(unittest.TestCase):
    def setUp(self):
        self._t = tempfile.TemporaryDirectory()
        self.addCleanup(self._t.cleanup)
        self.dir = self._t.name
        self.feed = os.path.join(self.dir, "feed")

    def props(self, value="3.45.*"):
        p = os.path.join(self.dir, "Directory.Packages.props")
        with open(p, "w") as f:
            f.write(PROPS.format(value=value))
        return p

    def publish(self, pid, version, deps=()):
        k = pid.lower()
        idx = os.path.join(self.feed, k, "index.json")
        os.makedirs(os.path.dirname(idx), exist_ok=True)
        vs = []
        if os.path.exists(idx):
            with open(idx) as f:
                vs = json.load(f)["versions"]
        with open(idx, "w") as f:
            json.dump({"versions": vs + [version]}, f)
        os.makedirs(os.path.join(self.feed, k, version), exist_ok=True)
        with open(os.path.join(self.feed, k, version, f"{k}.nuspec"), "w") as f:
            f.write(nuspec(pid, deps))

    def whole(self, version):
        self.publish("SharpAstro.Codecs.Abstractions", version)
        self.publish("SharpAstro.Color.Icc", version)
        self.publish("SharpAstro.Png", version, [("SharpAstro.Codecs.Abstractions", version), ("SharpAstro.Color.Icc", version)])
        self.publish("SharpAstro.Webp", version, [("SharpAstro.Codecs.Abstractions", version)])

    def run_cli(self, *args):
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = cv.main(list(args))
        return code, out.getvalue(), err.getvalue()

    def resolve(self, value="3.45.*"):
        return self.run_cli("resolve", self.props(value), "SharpAstroCodecsVersion", "--source", self.feed)


class ResolveTests(Base):
    def test_newest_complete_version_is_chosen(self):
        self.whole("3.45.2521")
        self.whole("3.45.2531")
        code, out, err = self.resolve()
        self.assertEqual(code, 0)
        self.assertEqual(out.splitlines()[0], "version=3.45.2531")
        self.assertEqual(out.splitlines()[1], "packages=SharpAstro.Png,SharpAstro.Webp,SharpAstro.Codecs.Abstractions,SharpAstro.Color.Icc")
        self.assertEqual(err.strip(), "Codecs 3.45.2531")

    def test_numeric_not_lexical_order(self):
        self.whole("3.45.999")
        self.whole("3.45.2521")
        self.assertEqual(self.resolve()[1].splitlines()[0], "version=3.45.2521")

    def test_version_missing_from_one_package_is_passed_over(self):
        self.whole("3.45.2521")
        self.publish("SharpAstro.Png", "3.45.2541")
        code, out, err = self.resolve()
        self.assertEqual(code, 0)
        self.assertEqual(out.splitlines()[0], "version=3.45.2521")
        self.assertIn("3.45.2541: SharpAstro.Webp not served yet", err)

    def test_unserved_dependency_is_passed_over_and_named(self):
        self.whole("3.45.2521")
        self.publish("SharpAstro.Color.Icc", "3.45.2541")
        self.publish("SharpAstro.Png", "3.45.2541", [("SharpAstro.Codecs.Abstractions", "3.45.2541"), ("SharpAstro.Color.Icc", "3.45.2541")])
        self.publish("SharpAstro.Webp", "3.45.2541", [("SharpAstro.Codecs.Abstractions", "3.45.2541")])
        code, out, err = self.resolve()
        self.assertEqual(code, 0)
        self.assertEqual(out.splitlines()[0], "version=3.45.2521")
        self.assertEqual(err.strip(), "Codecs 3.45.2521 (3.45.2541: SharpAstro.Codecs.Abstractions not served yet)")

    def test_dependency_followed_transitively(self):
        self.whole("3.45.2521")
        # Icc is served but its own dependency (Core) is not.
        self.publish("SharpAstro.Color.Icc", "3.45.2541", [("SharpAstro.Core", "3.45.2541")])
        self.publish("SharpAstro.Codecs.Abstractions", "3.45.2541")
        self.publish("SharpAstro.Png", "3.45.2541", [("SharpAstro.Codecs.Abstractions", "3.45.2541"), ("SharpAstro.Color.Icc", "3.45.2541")])
        self.publish("SharpAstro.Webp", "3.45.2541", [("SharpAstro.Codecs.Abstractions", "3.45.2541")])
        code, out, err = self.resolve()
        self.assertEqual(out.splitlines()[0], "version=3.45.2521")
        self.assertIn("3.45.2541: SharpAstro.Core not served yet", err)

    def test_dependency_at_another_version_is_checked_but_not_named(self):
        self.publish("SharpAstro.Fonts", "2.0.1")
        self.publish("SharpAstro.Png", "3.45.1", [("SharpAstro.Fonts", "2.0.1")])
        self.publish("SharpAstro.Webp", "3.45.1")
        code, out, _ = self.resolve()
        self.assertEqual(code, 0)
        self.assertEqual(out.splitlines()[1], "packages=SharpAstro.Png,SharpAstro.Webp")

    def test_prerelease_ignored_unless_wildcard_has_one(self):
        self.whole("3.45.2521")
        self.whole("3.45.2531-preview")
        self.assertEqual(self.resolve()[1].splitlines()[0], "version=3.45.2521")

    def test_exact_value_is_checked_as_is(self):
        self.whole("3.45.2521")
        self.whole("3.45.2531")
        code, out, _ = self.resolve("3.45.2521")
        self.assertEqual((code, out.splitlines()[0]), (0, "version=3.45.2521"))

    def test_exact_value_not_served_fails(self):
        self.whole("3.45.2521")
        code, _, err = self.resolve("3.45.9999")
        self.assertEqual(code, 1)
        self.assertIn("not served yet", err)

    def test_none_complete_exits_1_naming_missing(self):
        self.publish("SharpAstro.Png", "3.45.2541", [("SharpAstro.Codecs.Abstractions", "3.45.2541")])
        self.publish("SharpAstro.Webp", "3.45.2541")
        code, out, err = self.resolve()
        self.assertEqual(code, 1)
        self.assertEqual(out, "")
        self.assertIn("3.45.2541: SharpAstro.Codecs.Abstractions not served yet", err)

    def test_own_failures_exit_2(self):
        self.assertEqual(self.run_cli("resolve", os.path.join(self.dir, "nope.props"), "X", "--source", self.feed)[0], 2)
        p = self.props()
        self.assertEqual(self.run_cli("resolve", p, "NoSuchVariable", "--source", self.feed)[0], 2)


class AssetsTests(Base):
    def assets(self, name, **graphs):
        p = os.path.join(self.dir, name)
        with open(p, "w") as f:
            json.dump({"targets": {g: {f"{i}/{v}": {"type": "package", "dependencies": {}} for i, v in e} for g, e in graphs.items()}}, f)
        return p

    def run_assets(self, *files, version="3.45.2541"):
        return self.run_cli("check-assets", self.props(), "SharpAstroCodecsVersion", version,
                            "SharpAstro.Png,SharpAstro.Webp,SharpAstro.Codecs.Abstractions", *files)

    def test_graph_at_the_version_passes(self):
        f = self.assets("a.json", **{"net10.0": [("SharpAstro.Png", "3.45.2541"), ("SharpAstro.Codecs.Abstractions", "3.45.2541"), ("Other", "1.0")]})
        code, out, _ = self.run_assets(f)
        self.assertEqual(code, 0)
        self.assertIn("1 graph(s) at 3.45.2541, 0 skipped", out)

    def test_package_off_the_version_fails_naming_it(self):
        f = self.assets("a.json", **{"net10.0": [("SharpAstro.Png", "3.45.2541"), ("SharpAstro.Webp", "3.45.2521")]})
        code, out, _ = self.run_assets(f)
        self.assertEqual(code, 1)
        self.assertIn(f"FAIL {f}: net10.0: SharpAstro.Webp 3.45.2521, expected 3.45.2541", out)

    def test_graph_on_another_line_is_skipped_and_named(self):
        ok = self.assets("a.json", **{"net10.0": [("SharpAstro.Png", "3.45.2541")]})
        contracts = self.assets("b.json", **{"net10.0": [("SharpAstro.Png", "3.42.2381")]})
        code, out, _ = self.run_assets(ok, contracts)
        self.assertEqual(code, 0)
        self.assertIn("skipped net10.0 (holds SharpAstro.Png 3.42.2381)", out)

    def test_package_off_the_line_in_a_checked_graph_is_noted_not_failed(self):
        f = self.assets("a.json", **{"net10.0": [("SharpAstro.Png", "3.45.2541"), ("SharpAstro.Webp", "3.14.891")]})
        code, out, _ = self.run_assets(f)
        self.assertEqual(code, 0)
        self.assertIn("SharpAstro.Webp 3.14.891 is another dependency's floor", out)

    def test_no_graph_checked_fails(self):
        contracts = self.assets("b.json", **{"net10.0": [("SharpAstro.Png", "3.42.2381")]})
        empty = self.assets("c.json", **{"net10.0": [("Other", "1.0")]})
        self.assertEqual(self.run_assets(contracts, empty)[0], 1)
        self.assertEqual(self.run_assets()[0], 2)


if __name__ == "__main__":
    unittest.main()
