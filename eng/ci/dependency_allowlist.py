#!/usr/bin/env python3
"""Fail when a NuGet package or .NET tool is not on eng/dependency-allowlist.txt.

Reads Directory.Packages.props (central package management), every *.csproj
(a PackageReference with its own Version attribute bypasses central package
management and fails), and .config/dotnet-tools.json.

Allowlist format: one package id per line; a trailing * allows a prefix
(OpenTelemetry.*); # starts a comment. Matching ignores case, as NuGet does.
Adding a line to the allowlist is a stop rule for agents (see CLAUDE.md).

Usage: python3 eng/ci/dependency_allowlist.py [REPO_ROOT]
Standard library only.
"""
from __future__ import annotations

import json
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

SKIP_DIRS = {"bin", "obj", ".git", "node_modules", "cdk.out"}


def load_allowlist(path: Path) -> list[str]:
    entries = []
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.split("#", 1)[0].strip()
        if line:
            entries.append(line.lower())
    return entries


def allowed(package: str, allowlist: list[str]) -> bool:
    p = package.lower()
    return any(p == e or (e.endswith("*") and p.startswith(e[:-1])) for e in allowlist)


def _local(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def collect(root: Path) -> tuple[dict[str, str], list[str]]:
    """Return ({package: where}, [cpm violations])."""
    found: dict[str, str] = {}
    violations: list[str] = []
    props = root / "Directory.Packages.props"
    if props.exists():
        for el in ET.parse(props).getroot().iter():
            if _local(el.tag) in ("PackageVersion", "GlobalPackageReference") and el.get("Include"):
                found.setdefault(el.get("Include"), str(props.relative_to(root)))
    for proj in root.rglob("*.csproj"):
        if SKIP_DIRS & set(proj.relative_to(root).parts):
            continue
        for el in ET.parse(proj).getroot().iter():
            if _local(el.tag) == "PackageReference" and el.get("Include"):
                rel = str(proj.relative_to(root))
                found.setdefault(el.get("Include"), rel)
                if el.get("Version") or el.get("VersionOverride"):
                    violations.append(f"{rel}: {el.get('Include')} sets its own version; put it in Directory.Packages.props")
    tools = root / ".config" / "dotnet-tools.json"
    if tools.exists():
        for name in json.loads(tools.read_text(encoding="utf-8")).get("tools", {}):
            found.setdefault(name, str(tools.relative_to(root)))
    return found, violations


def main(argv: list[str]) -> int:
    root = Path(argv[1]) if len(argv) > 1 else Path(__file__).resolve().parents[2]
    allow = load_allowlist(root / "eng" / "dependency-allowlist.txt")
    found, violations = collect(root)
    bad = [f"{pkg} (in {where}) is not on eng/dependency-allowlist.txt" for pkg, where in sorted(found.items()) if not allowed(pkg, allow)]
    for msg in violations + bad:
        print(f"::error::{msg}")
    print(f"{len(found)} packages and tools checked, {len(bad)} not allowed, {len(violations)} central-version violations")
    return 1 if bad or violations else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
