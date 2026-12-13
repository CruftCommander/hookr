#!/usr/bin/env bash
# Runs once when the dev container is created. Installs the pinned gitleaks binary (same version
# and checksum as CI) and restores .NET tools when the solution exists. Needs no secrets.
set -euo pipefail

GITLEAKS_VERSION="8.30.1"
GITLEAKS_SHA256="551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb"  # linux_x64

if ! command -v gitleaks >/dev/null 2>&1; then
  arch="$(uname -m)"
  if [ "$arch" = "x86_64" ]; then
    tmp="$(mktemp -d)"
    curl -sSLf -o "$tmp/gitleaks.tgz" "https://github.com/gitleaks/gitleaks/releases/download/v${GITLEAKS_VERSION}/gitleaks_${GITLEAKS_VERSION}_linux_x64.tar.gz"
    echo "${GITLEAKS_SHA256}  $tmp/gitleaks.tgz" | sha256sum --check --strict
    tar -xzf "$tmp/gitleaks.tgz" -C "$tmp" gitleaks
    sudo install -m 0755 "$tmp/gitleaks" /usr/local/bin/gitleaks
    rm -rf "$tmp"
  else
    echo "gitleaks: no pinned checksum for $arch; install it yourself or rely on the CI secret-scan job."
  fi
fi

if [ -f HookR.slnx ]; then
  dotnet tool restore
  dotnet restore HookR.slnx --locked-mode
fi

echo "Ready. See CLAUDE.md, section Commands."
