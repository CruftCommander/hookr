#!/usr/bin/env python3
"""Check the verifier test-vector fixtures in tests/fixtures/verifiers.

Purpose: every fixture must name its published source, and its expected
signature must match an independent HMAC computed here with the Python
standard library. This keeps the fixtures honest: a C# verifier test that
passes against them is anchored to the provider's published value, not to
HookR's own code.

Usage: python3 eng/ci/check_vectors.py [FIXTURE_ROOT]
Exit code 0 when every fixture checks out, 1 otherwise.
Standard library only, so CI needs no package install.
"""
from __future__ import annotations

import base64
import hashlib
import hmac
import json
import sys
from pathlib import Path

REQUIRED_SOURCE_KEYS = ("publisher", "url", "retrieved")
KINDS = ("official", "derived")


def _decode(spec: dict, base: Path) -> bytes:
    if "file" in spec:
        return (base / spec["file"]).read_bytes()
    enc, value = spec["encoding"], spec["value"]
    if enc == "utf8":
        return value.encode("utf-8")
    if enc == "hex":
        return bytes.fromhex(value)
    if enc == "base64":
        return base64.b64decode(value, validate=True)
    if enc == "standard-webhooks":
        if not value.startswith("whsec_"):
            raise ValueError("standard-webhooks secret must start with whsec_")
        return base64.b64decode(value[len("whsec_"):], validate=True)
    raise ValueError(f"unknown encoding {enc!r}")


def _mac(key: bytes, msg: bytes, algo: str = "sha256") -> bytes:
    return hmac.new(key, msg, getattr(hashlib, algo)).digest()


def _header(fx: dict, name: str) -> str:
    for k, v in fx.get("headers", {}).items():
        if k.lower() == name.lower():
            return v
    raise ValueError(f"missing header {name}")


def check_signature(fx: dict, base: Path) -> None:
    """Raise ValueError when the fixture's expected signature does not verify."""
    scheme = fx["scheme"]
    key = _decode(fx["secret"], base)
    body = _decode(fx["body"], base)

    if scheme == "hmac-sha256-hex-prefixed":  # GitHub
        got = "sha256=" + _mac(key, body).hex()
        want = _header(fx, "X-Hub-Signature-256")
    elif scheme == "hmac-sha256-base64":  # Shopify
        got = base64.b64encode(_mac(key, body)).decode()
        want = _header(fx, "X-Shopify-Hmac-Sha256")
    elif scheme == "slack-v0":
        ts = _header(fx, "X-Slack-Request-Timestamp")
        got = "v0=" + _mac(key, b"v0:" + ts.encode() + b":" + body).hex()
        want = _header(fx, "X-Slack-Signature")
    elif scheme == "stripe-v1":
        parts = [p.split("=", 1) for p in _header(fx, "Stripe-Signature").split(",")]
        ts = next(v for k, v in parts if k == "t")
        v1 = [v for k, v in parts if k == "v1"]
        got = _mac(key, ts.encode() + b"." + body).hex()
        want = got if got in v1 else (v1[0] if v1 else "<no v1>")
    elif scheme == "standard-webhooks-v1":
        signed = (_header(fx, "webhook-id") + "." + _header(fx, "webhook-timestamp") + ".").encode() + body
        got = "v1," + base64.b64encode(_mac(key, signed)).decode()
        sigs = _header(fx, "webhook-signature").split(" ")
        want = got if got in sigs else sigs[0]
    elif scheme == "hmac-primitive":  # RFC 4231
        for algo, expected in fx["expectedHex"].items():
            got_hex = _mac(key, body, algo).hex()
            if got_hex != expected:
                raise ValueError(f"{algo}: computed {got_hex}, fixture says {expected}")
        return
    else:
        raise ValueError(f"unknown scheme {scheme!r}")

    if not hmac.compare_digest(got, want):
        raise ValueError(f"computed {got}, fixture says {want}")


def check_metadata(fx: dict) -> None:
    for key in ("id", "provider", "kind", "scheme", "source", "secret", "body", "expected"):
        if key not in fx:
            raise ValueError(f"missing field {key!r}")
    if fx["kind"] not in KINDS:
        raise ValueError(f"kind must be one of {KINDS}")
    for key in REQUIRED_SOURCE_KEYS:
        if not fx["source"].get(key):
            raise ValueError(f"source.{key} is required")
    if not fx["source"]["url"].startswith("https://"):
        raise ValueError("source.url must be an https URL")
    if fx["expected"] != "valid":
        raise ValueError('expected must be "valid": fixtures hold published valid signatures only; build negative cases in the test code')
    if fx["kind"] == "derived" and "derivedFrom" not in fx:
        raise ValueError("a derived fixture must say what official value it is derived from")


def main(argv: list[str]) -> int:
    root = Path(argv[1]) if len(argv) > 1 else Path(__file__).resolve().parents[2] / "tests" / "fixtures" / "verifiers"
    # Raw request bodies live in bodies/ folders; every other .json file is a fixture.
    fixtures = sorted(p for p in root.rglob("*.json") if "bodies" not in p.relative_to(root).parts)
    if not fixtures:
        print(f"::error::no fixtures found under {root}")
        return 1
    failed, ids = 0, set()
    for path in fixtures:
        fx: dict = {}
        try:
            fx = json.loads(path.read_text(encoding="utf-8"))
            check_metadata(fx)
            if fx["id"] in ids:
                raise ValueError("duplicate id")
            ids.add(fx["id"])
            check_signature(fx, path.parent)
            print(f"ok    {fx['id']:<45} {fx['kind']:<8} {fx['source']['url']}")
        except (ValueError, KeyError, StopIteration, OSError) as exc:  # json.JSONDecodeError is a ValueError
            failed += 1
            print(f"::error file={path}::{fx.get('id', path.name)}: {exc}")
    print(f"{len(fixtures) - failed} of {len(fixtures)} fixtures verified")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
