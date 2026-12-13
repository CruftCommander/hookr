#!/usr/bin/env python3
"""Enforce HookR's per-component coverage gates and the no-regression ratchet.

Input: one merged Cobertura XML file (ReportGenerator output), the gate file
eng/coverage-gates.json, and the ratchet baseline eng/coverage-baseline.json.

Rules, from the test coverage policy in the portfolio plan:
- Overall line and branch floors apply to every assembly except the ones the
  gate file lists under "separate" (CDK stacks, the demo app), which are gated
  on their own floors so they neither dilute nor inflate the core number.
- Each named component must meet its own floor once its assembly exists.
- A component whose project exists under src/ but has no coverage data fails:
  an untested assembly must not slip past its floor.
- Ratchet: the labels listed under "ratchet" in the gate file (overall only, by
  default) may not fall more than the tolerance below the baseline. Per-component
  floors are not ratcheted, so adding well-tested code to a small assembly never
  trips the ratchet. Pass --update-baseline to raise the baseline; the script
  never lowers a value and never writes one from an empty report.

Usage:
  python3 eng/ci/coverage_gate.py COBERTURA_XML [--gates FILE] [--baseline FILE] [--update-baseline]
Standard library only.
"""
from __future__ import annotations

import argparse
import fnmatch
import json
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass, field
from pathlib import Path

_COND = re.compile(r"\((\d+)/(\d+)\)")


@dataclass
class Counts:
    lines: set = field(default_factory=set)
    covered_lines: set = field(default_factory=set)
    # (file, line) -> (covered, total). Keyed per line so a line reported twice
    # (partial classes, nested types) is counted once, keeping the best result.
    branch_lines: dict = field(default_factory=dict)

    @property
    def branches(self) -> int:
        return sum(t for _, t in self.branch_lines.values())

    @property
    def covered_branches(self) -> int:
        return sum(c for c, _ in self.branch_lines.values())

    def line_pct(self) -> float:
        return 100.0 if not self.lines else 100.0 * len(self.covered_lines) / len(self.lines)

    def branch_pct(self) -> float:
        total = self.branches
        return 100.0 if not total else 100.0 * self.covered_branches / total

    def add(self, other: "Counts", prefix: str) -> None:
        self.lines |= {(prefix, x) for x in other.lines}
        self.covered_lines |= {(prefix, x) for x in other.covered_lines}
        for key, value in other.branch_lines.items():
            self.branch_lines[(prefix, key)] = value


def parse_cobertura(path: Path) -> dict[str, Counts]:
    """Count lines and branches per package (coverlet writes one package per assembly)."""
    result: dict[str, Counts] = {}
    root = ET.parse(path).getroot()
    for pkg in root.iter("package"):
        counts = result.setdefault(pkg.get("name", "?"), Counts())
        for cls in pkg.iter("class"):
            filename = cls.get("filename", "")
            # Lines under <class><lines>; skip the duplicates nested under <methods>.
            lines_el = cls.find("lines")
            if lines_el is None:
                continue
            for line in lines_el.findall("line"):
                key = (filename, int(line.get("number", "0")))
                counts.lines.add(key)
                if int(line.get("hits", "0")) > 0:
                    counts.covered_lines.add(key)
                if line.get("branch") == "true":
                    m = _COND.search(line.get("condition-coverage", ""))
                    if m:
                        new = (int(m.group(1)), int(m.group(2)))
                        old = counts.branch_lines.get(key)
                        counts.branch_lines[key] = new if old is None or new[0] > old[0] else old
    return result


def _matches(name: str, patterns: list[str]) -> bool:
    return any(fnmatch.fnmatchcase(name, p) for p in patterns)


def evaluate(packages: dict[str, Counts], gates: dict, baseline: dict, tolerance: float,
             src_root: Path | None = None) -> tuple[list[str], dict]:
    """Return (failures, measured). measured maps gate name -> {line, branch}."""
    failures: list[str] = []
    ratcheted = set(gates.get("ratchet", ["overall"]))
    measured: dict[str, dict[str, float]] = {}
    separate = gates.get("separate", {})
    sep_patterns = list(separate)

    overall = Counts()
    for name, c in packages.items():
        if not _matches(name, sep_patterns):
            overall.add(c, name)
    if overall.lines:
        measured["overall"] = {"line": overall.line_pct(), "branch": overall.branch_pct()}

    def gate(label: str, counts: Counts | None, floor: dict) -> None:
        if counts is None:
            if src_root is not None and (src_root / label).is_dir():
                failures.append(f"{label} exists under src/ but has no coverage data; add a test project that references it")
            else:
                print(f"skip  {label}: assembly not built yet")
            return
        got = {"line": counts.line_pct(), "branch": counts.branch_pct()}
        measured[label] = got
        for metric in ("line", "branch"):
            if metric in floor and got[metric] + 1e-9 < floor[metric]:
                failures.append(f"{label} {metric} coverage {got[metric]:.2f}% is below the floor of {floor[metric]}%")
            base = baseline.get(label, {}).get(metric) if label in ratcheted else None
            if base is not None and got[metric] + tolerance < base:
                failures.append(f"{label} {metric} coverage {got[metric]:.2f}% fell below the ratchet baseline of {base:.2f}%")
        print(f"gate  {label}: line {got['line']:.2f}%, branch {got['branch']:.2f}% (floor {floor})")

    gate("overall", overall if overall.lines else None, gates.get("overall", {}))
    for comp, floor in gates.get("components", {}).items():
        gate(comp, packages.get(comp), floor)
    for pattern, floor in separate.items():
        merged = Counts()
        for name, c in packages.items():
            if fnmatch.fnmatchcase(name, pattern):
                merged.add(c, name)
        gate(pattern, merged if merged.lines else None, floor)
    return failures, measured


def raise_baseline(baseline: dict, measured: dict, labels: set[str] | None = None) -> dict:
    out = {k: dict(v) for k, v in baseline.items()}
    for label, got in measured.items():
        if labels is not None and label not in labels:
            continue
        entry = out.setdefault(label, {})
        for metric, value in got.items():
            entry[metric] = round(max(entry.get(metric, 0.0), value), 2)
    return out


def main(argv: list[str] | None = None) -> int:
    here = Path(__file__).resolve().parents[1]
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("cobertura", type=Path)
    ap.add_argument("--gates", type=Path, default=here / "coverage-gates.json")
    ap.add_argument("--baseline", type=Path, default=here / "coverage-baseline.json")
    ap.add_argument("--update-baseline", action="store_true")
    args = ap.parse_args(argv)

    gates = json.loads(args.gates.read_text(encoding="utf-8"))
    baseline = json.loads(args.baseline.read_text(encoding="utf-8")) if args.baseline.exists() else {}
    packages = parse_cobertura(args.cobertura)
    if not packages:
        print("::error::the coverage report has no packages; did the tests run with coverage?")
        return 1
    src_root = here.parent / "src"
    failures, measured = evaluate(packages, gates, baseline, float(gates.get("ratchetTolerance", 1.0)), src_root)
    for f in failures:
        print(f"::error::{f}")
    if args.update_baseline and not failures:
        if "overall" not in measured:
            print("::error::no overall coverage measured; refusing to write a baseline from an empty report")
            return 1
        labels = set(gates.get("ratchet", ["overall"]))
        args.baseline.write_text(json.dumps(raise_baseline(baseline, measured, labels), indent=2, sort_keys=True) + "\n", encoding="utf-8")
        print(f"baseline written to {args.baseline}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
