#!/usr/bin/env python3
"""Fail when a NuGet package or .NET tool is not on eng/dependency-allowlist.txt.

Reads Directory.Packages.props (central package management), every *.csproj
(a PackageReference with its own Version attribute bypasses central package
management and fails), and .config/dotnet-tools.json.

Allowlist format: one package id per line; a trailing * allows a prefix
(OpenTelemetry.*); # starts a comment. Matching ignores case, as NuGet does.
An entry may cap the major version: "Polly.Core <9" fails any version in
Directory.Packages.props whose major number is 9 or higher, including the
upper end of a range such as [8.6.0,9.1).
Adding a line to the allowlist is a stop rule for agents (see CLAUDE.md).

Usage: python3 eng/ci/dependency_allowlist.py [REPO_ROOT]
Standard library only.
"""
from __future__ import annotations

import json
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

SKIP_DIRS = {"bin", "obj", ".git", "node_modules", "cdk.out"}


def load_allowlist(path: Path) -> list[str]:
    """Return lowercase entries; an entry keeps its "<N" major cap, if any."""
    entries = []
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.split("#", 1)[0].strip()
        if line:
            entries.append(" ".join(line.lower().split()))
    return entries


_ENTRY = re.compile(r"^(?P<name>[a-z0-9_.*-]+)\s*(?:<\s*(?P<cap>\d+))?$")


def _split(entry: str) -> tuple[str, int | None]:
    m = _ENTRY.match(entry)
    if not m:
        raise ValueError(f"bad allowlist entry {entry!r}: use 'Package.Id' or 'Package.Id <MAJOR'")
    return m.group("name"), int(m.group("cap")) if m.group("cap") else None


def _matching(package: str, allowlist: list[str]) -> list[tuple[str, int | None]]:
    p = package.lower()
    out = []
    for entry in allowlist:
        name, cap = _split(entry)
        if p == name or (name.endswith("*") and p.startswith(name[:-1])):
            out.append((name, cap))
    return out


def allowed(package: str, allowlist: list[str]) -> bool:
    return bool(_matching(package, allowlist))


def _major(v: str) -> int:
    m = re.match(r"\s*(\d+)", v)
    return int(m.group(1)) if m else -1


def cap_violation(package: str, version: str | None, allowlist: list[str]) -> str | None:
    """None when the central version respects the entry's major cap, else a message.

    Accepts a plain version ("8.6.0") with major below the cap, or a range whose
    upper bound stays below it ("[8.6.0,9.0)" is fine: 9.0 is excluded).
    An open-ended range ("[8.0,)") fails, because it can float past the cap.
    """
    caps = [cap for _, cap in _matching(package, allowlist) if cap is not None]
    if not caps or not version:
        return None
    cap, v = min(caps), version.strip()
    msg = f"{package} {version} breaks its allowlist cap: the major version must stay below {cap}"
    if v[:1] in "[(":
        upper = v[1:-1].split(",")[-1].strip() if "," in v else v[1:-1].strip()
        if not upper:
            return msg + " (open-ended range)"
        major = _major(upper)
        exclusive = v.endswith(")")
        if major < 0 or major > cap:
            return msg
        if major == cap and not (exclusive and re.fullmatch(rf"{cap}(\.0)*", upper)):
            return msg
        return None
    major = _major(v)
    return msg if major < 0 or major >= cap else None


def _local(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def collect(root: Path) -> tuple[dict[str, str], list[str], dict[str, str]]:
    """Return ({package: where}, [cpm violations], {package: central version})."""
    found: dict[str, str] = {}
    versions: dict[str, str] = {}
    violations: list[str] = []
    props = root / "Directory.Packages.props"
    if props.exists():
        for el in ET.parse(props).getroot().iter():
            if _local(el.tag) in ("PackageVersion", "GlobalPackageReference") and el.get("Include"):
                found.setdefault(el.get("Include"), str(props.relative_to(root)))
                if el.get("Version"):
                    versions[el.get("Include")] = el.get("Version")
    for proj in root.rglob("*.csproj"):
        if SKIP_DIRS & set(proj.relative_to(root).parts):
            continue
        for el in ET.parse(proj).getroot().iter():
            if _local(el.tag) == "PackageReference" and el.get("Include"):
                rel = str(proj.relative_to(root))
                found.setdefault(el.get("Include"), rel)
                if el.get("Version") or el.get("VersionOverride"):
                    violations.append(f"{rel}: {el.get('Include')} sets its own version; put it in Directory.Packages.props")
    # Resolved versions from lock files, so a capped package pulled in transitively is checked too.
    for lock in root.rglob("packages.lock.json"):
        if SKIP_DIRS & set(lock.relative_to(root).parts):
            continue
        for tfm in json.loads(lock.read_text(encoding="utf-8")).get("dependencies", {}).values():
            for name, info in tfm.items():
                if info.get("type") == "Project" or not info.get("resolved"):
                    continue
                key = f"{name}@lock"
                prev = versions.get(key)
                if prev is None or _major(info["resolved"]) > _major(prev):
                    versions[key] = info["resolved"]
    tools = root / ".config" / "dotnet-tools.json"
    if tools.exists():
        for name in json.loads(tools.read_text(encoding="utf-8")).get("tools", {}):
            found.setdefault(name, str(tools.relative_to(root)))
    return found, violations, versions


def main(argv: list[str]) -> int:
    root = Path(argv[1]) if len(argv) > 1 else Path(__file__).resolve().parents[2]
    try:
        allow = load_allowlist(root / "eng" / "dependency-allowlist.txt")
        for entry in allow:
            _split(entry)
    except ValueError as exc:
        print(f"::error::{exc}")
        return 1
    found, violations, versions = collect(root)
    bad = [f"{pkg} (in {where}) is not on eng/dependency-allowlist.txt" for pkg, where in sorted(found.items()) if not allowed(pkg, allow)]
    bad += [v for v in (cap_violation(pkg, versions.get(pkg), allow) for pkg in sorted(found)) if v]
    locked = {k[:-len("@lock")]: v for k, v in versions.items() if k.endswith("@lock")}
    bad += [f"{v} (resolved in a packages.lock.json)" for v in (cap_violation(pkg, ver, allow) for pkg, ver in sorted(locked.items())) if v]
    for msg in violations + bad:
        print(f"::error::{msg}")
    print(f"{len(found)} packages and tools checked, {len(bad)} not allowed, {len(violations)} central-version violations")
    return 1 if bad or violations else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
