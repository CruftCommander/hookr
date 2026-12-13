"""Unit tests for the CI helper scripts. Run: python3 -m unittest discover -s eng/ci/tests"""
from __future__ import annotations

import json
import sys
import tempfile
import textwrap
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import check_vectors  # noqa: E402
import coverage_gate  # noqa: E402
import dependency_allowlist  # noqa: E402

REPO = Path(__file__).resolve().parents[3]


def cobertura(packages: dict[str, list[tuple[int, int, str | None]]]) -> str:
    """packages: name -> [(line, hits, condition-coverage or None)]"""
    out = ['<?xml version="1.0"?><coverage><packages>']
    for name, lines in packages.items():
        out.append(f'<package name="{name}"><classes><class name="C" filename="{name}/C.cs"><methods/><lines>')
        for number, hits, cond in lines:
            extra = f' branch="true" condition-coverage="{cond}"' if cond else ' branch="false"'
            out.append(f'<line number="{number}" hits="{hits}"{extra}/>')
        out.append("</lines></class></classes></package>")
    out.append("</packages></coverage>")
    return "".join(out)


class CoverageGateTests(unittest.TestCase):
    gates = {"overall": {"line": 80, "branch": 70}, "components": {"HookR.Verifiers": {"line": 100, "branch": 100}, "HookR.Missing": {"line": 100}}, "separate": {"HookR.Demo*": {"line": 60}}}

    def run_gate(self, packages, baseline=None):
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "c.xml"
            p.write_text(cobertura(packages))
            return coverage_gate.evaluate(coverage_gate.parse_cobertura(p), self.gates, baseline or {}, 0.1)

    def test_passes_when_every_floor_is_met(self):
        failures, measured = self.run_gate({"HookR.Verifiers": [(1, 1, "100% (2/2)"), (2, 3, None)], "HookR.Core": [(1, 1, None)]})
        self.assertEqual([], failures)
        self.assertEqual(100.0, measured["HookR.Verifiers"]["branch"])

    def test_component_below_floor_fails(self):
        failures, _ = self.run_gate({"HookR.Verifiers": [(1, 1, "50% (1/2)"), (2, 1, None)]})
        self.assertTrue(any("HookR.Verifiers branch" in f for f in failures))

    def test_overall_line_floor_fails(self):
        failures, _ = self.run_gate({"HookR.Core": [(1, 1, None), (2, 0, None), (3, 0, None)]})
        self.assertTrue(any(f.startswith("overall line") for f in failures))

    def test_separate_assemblies_do_not_count_toward_overall(self):
        failures, measured = self.run_gate({"HookR.Core": [(1, 1, None)], "HookR.Demo": [(1, 0, None), (2, 0, None)]})
        self.assertEqual(100.0, measured["overall"]["line"])
        self.assertTrue(any(f.startswith("HookR.Demo* line") for f in failures))

    def test_ratchet_blocks_a_drop_below_baseline(self):
        failures, _ = self.run_gate({"HookR.Core": [(i, 1 if i <= 9 else 0, None) for i in range(1, 11)]}, {"overall": {"line": 95.0}})
        self.assertTrue(any("ratchet" in f for f in failures))

    def test_baseline_only_moves_up(self):
        out = coverage_gate.raise_baseline({"overall": {"line": 90.0}}, {"overall": {"line": 85.0, "branch": 75.0}})
        self.assertEqual({"line": 90.0, "branch": 75.0}, out["overall"])

    def test_methods_lines_are_not_double_counted(self):
        xml = '<coverage><packages><package name="P"><classes><class filename="a.cs"><methods><method><lines><line number="1" hits="0"/></lines></method></methods><lines><line number="1" hits="1"/></lines></class></classes></package></packages></coverage>'
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "c.xml"
            p.write_text(xml)
            self.assertEqual(100.0, coverage_gate.parse_cobertura(p)["P"].line_pct())

    def test_components_are_not_ratcheted(self):
        failures, _ = self.run_gate({"HookR.Verifiers": [(1, 1, "100% (2/2)")], "HookR.Core": [(1, 1, None)]}, {"HookR.Verifiers": {"line": 100.0, "branch": 100.0}, "overall": {"line": 100.0}})
        self.assertEqual([], failures)
        failures, _ = coverage_gate.evaluate({"HookR.Core": self._counts([(1, 1, "50% (1/2)"), (2, 1, None)])}, {"components": {"HookR.Core": {"branch": 40}}}, {"HookR.Core": {"branch": 100.0}}, 1.0)
        self.assertEqual([], failures)

    def _counts(self, lines):
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "c.xml"
            p.write_text(cobertura({"P": lines}))
            return coverage_gate.parse_cobertura(p)["P"]

    def test_component_with_source_but_no_coverage_fails(self):
        with tempfile.TemporaryDirectory() as d:
            (Path(d) / "HookR.Missing").mkdir()
            failures, _ = coverage_gate.evaluate({"HookR.Core": self._counts([(1, 1, None)])}, self.gates, {}, 1.0, Path(d))
        self.assertTrue(any("HookR.Missing exists under src/" in f for f in failures))

    def test_a_line_reported_twice_counts_its_branches_once(self):
        xml = '<coverage><packages><package name="P"><classes><class filename="a.cs"><lines><line number="3" hits="1" branch="true" condition-coverage="50% (1/2)"/></lines></class><class filename="a.cs"><lines><line number="3" hits="1" branch="true" condition-coverage="100% (2/2)"/></lines></class></classes></package></packages></coverage>'
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "c.xml"
            p.write_text(xml)
            c = coverage_gate.parse_cobertura(p)["P"]
        self.assertEqual((2, 2), (c.covered_branches, c.branches))

    def test_update_baseline_refuses_an_empty_report(self):
        with tempfile.TemporaryDirectory() as d:
            xml = Path(d) / "c.xml"
            xml.write_text('<coverage><packages><package name="HookR.Core"><classes/></package></packages></coverage>')
            gates = Path(d) / "g.json"
            gates.write_text(json.dumps({"overall": {"line": 80}}))
            base = Path(d) / "b.json"
            self.assertEqual(1, coverage_gate.main([str(xml), "--gates", str(gates), "--baseline", str(base), "--update-baseline"]))
            self.assertFalse(base.exists())

    def test_repo_gate_file_is_valid(self):
        gates = json.loads((REPO / "eng" / "coverage-gates.json").read_text())
        self.assertEqual({"line": 100, "branch": 100}, gates["components"]["HookR.Verifiers"])
        self.assertEqual({"line": 80, "branch": 70}, gates["overall"])


class DependencyAllowlistTests(unittest.TestCase):
    def make_repo(self, props: str, csproj: str = "", allow: str = "Shouldly\nOpenTelemetry.*\n") -> Path:
        root = Path(tempfile.mkdtemp())
        (root / "eng").mkdir()
        (root / "eng" / "dependency-allowlist.txt").write_text(allow)
        (root / "Directory.Packages.props").write_text(props)
        if csproj:
            (root / "src").mkdir()
            (root / "src" / "A.csproj").write_text(csproj)
        return root

    def test_prefix_and_exact_entries_match_case_insensitively(self):
        allow = ["shouldly", "opentelemetry.*"]
        self.assertTrue(dependency_allowlist.allowed("Shouldly", allow))
        self.assertTrue(dependency_allowlist.allowed("OpenTelemetry.Exporter.Otlp", allow))
        self.assertFalse(dependency_allowlist.allowed("OpenTelemetryX", allow))
        self.assertFalse(dependency_allowlist.allowed("Newtonsoft.Json", allow))

    def test_unlisted_package_fails(self):
        root = self.make_repo('<Project><ItemGroup><PackageVersion Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup></Project>')
        self.assertEqual(1, dependency_allowlist.main(["x", str(root)]))

    def test_listed_package_passes(self):
        root = self.make_repo('<Project><ItemGroup><PackageVersion Include="Shouldly" Version="4.3.0" /></ItemGroup></Project>')
        self.assertEqual(0, dependency_allowlist.main(["x", str(root)]))

    def test_version_on_package_reference_fails(self):
        root = self.make_repo("<Project/>", '<Project><ItemGroup><PackageReference Include="Shouldly" Version="4.3.0" /></ItemGroup></Project>')
        self.assertEqual(1, dependency_allowlist.main(["x", str(root)]))

    def test_major_cap(self):
        allow = ["polly.core <9"]
        self.assertTrue(dependency_allowlist.allowed("Polly.Core", allow))
        self.assertIsNone(dependency_allowlist.cap_violation("Polly.Core", "8.6.4", allow))
        self.assertIsNone(dependency_allowlist.cap_violation("Polly.Core", "[8.6.0,9.0)", allow))
        self.assertIsNotNone(dependency_allowlist.cap_violation("Polly.Core", "9.0.0", allow))
        self.assertIsNotNone(dependency_allowlist.cap_violation("Polly.Core", "[8.6.0,)", allow))
        self.assertIsNotNone(dependency_allowlist.cap_violation("Polly.Core", "[8.6.0,9.0]", allow))
        self.assertIsNotNone(dependency_allowlist.cap_violation("Polly.Core", "[8.6.0,10.0)", allow))

    def test_capped_package_over_cap_fails_the_repo_check(self):
        root = self.make_repo('<Project><ItemGroup><PackageVersion Include="Polly.Core" Version="9.0.1" /></ItemGroup></Project>', allow="Polly.Core <9\n")
        self.assertEqual(1, dependency_allowlist.main(["x", str(root)]))

    def test_capped_package_resolved_transitively_over_cap_fails(self):
        root = self.make_repo("<Project/>", allow="Polly.Core <9\n")
        (root / "src").mkdir(exist_ok=True)
        (root / "src" / "packages.lock.json").write_text(json.dumps({"version": 1, "dependencies": {"net10.0": {"Polly.Core": {"type": "Transitive", "resolved": "9.0.0"}}}}))
        self.assertEqual(1, dependency_allowlist.main(["x", str(root)]))

    def test_malformed_cap_entry_is_reported_not_raised(self):
        root = self.make_repo("<Project/>", allow="Polly.Core <9.1\n")
        self.assertEqual(1, dependency_allowlist.main(["x", str(root)]))

    def test_cap_without_space_is_understood(self):
        self.assertIsNotNone(dependency_allowlist.cap_violation("Polly.Core", "9.0.0", ["polly.core<9"]))

    def test_repo_passes(self):
        self.assertEqual(0, dependency_allowlist.main(["x", str(REPO)]))


class VectorTests(unittest.TestCase):
    def test_repo_fixtures_verify(self):
        self.assertEqual(0, check_vectors.main(["x"]))

    def test_tampered_signature_is_caught(self):
        fx = json.loads((REPO / "tests/fixtures/verifiers/github/docs-hello-world.json").read_text())
        fx["headers"]["X-Hub-Signature-256"] = "sha256=" + "0" * 64
        with self.assertRaises(ValueError):
            check_vectors.check_signature(fx, REPO)

    def test_fixture_expecting_invalid_is_rejected(self):
        fx = json.loads((REPO / "tests/fixtures/verifiers/github/docs-hello-world.json").read_text())
        fx["expected"] = "invalid"
        with self.assertRaises(ValueError):
            check_vectors.check_metadata(fx)

    def test_malformed_fixture_file_is_an_annotation_not_a_traceback(self):
        with tempfile.TemporaryDirectory() as d:
            (Path(d) / "bad.json").write_text("{not json")
            self.assertEqual(1, check_vectors.main(["x", d]))

    def test_fixture_without_source_url_is_rejected(self):
        fx = json.loads((REPO / "tests/fixtures/verifiers/github/docs-hello-world.json").read_text())
        del fx["source"]["url"]
        with self.assertRaises(ValueError):
            check_vectors.check_metadata(fx)


if __name__ == "__main__":
    unittest.main()
