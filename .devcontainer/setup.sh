#!/usr/bin/env bash
# Installs what CI's jobs need and runs none of them. The dev container and the
# Claude, Codex and Antigravity cloud sessions run it (CLOUD-SETUP.md). Finished
# work is skipped, so it is safe to run again.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
export DEBIAN_FRONTEND=noninteractive DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

readonly DOTNET_CHANNELS=(9.0 10.0) # the SDKs in .github/workflows/ci.yml
readonly NODE_MAJOR=22              # the major in .github/workflows/ci.yml
readonly TARPAULIN=0.39.0
readonly TARPAULIN_SHA_X64=f3e128559dc3895d963458582dd28869e951e87f60611daa1fa00d427768ba9f
readonly TARPAULIN_SHA_ARM64=da8b00ac4974d5afa5f3ec14d07f3c110d2471882340757e90da7ad9fef8f707

as_root() { if [ "$(id -u)" = 0 ]; then "$@"; else sudo --preserve-env=DEBIAN_FRONTEND "$@"; fi; }
fetch() { curl -fsSL --retry 3 --connect-timeout 20 "$@"; }

# A session does not see this script's PATH, so tools are linked onto the default one.
link_tools() {
  local dir=$1 tool
  shift
  for tool in "$@"; do
    [ "$(command -v "$tool" || true)" = "/usr/local/bin/$tool" ] || as_root ln -sf "$dir/$tool" "/usr/local/bin/$tool"
  done
}

install_packages() {
  local package missing=()
  for package in "$@"; do dpkg -s "$package" >/dev/null 2>&1 || missing+=("$package"); done
  [ "${#missing[@]}" -gt 0 ] || return 0
  as_root apt-get update -qq
  as_root apt-get install -y -qq --no-install-recommends "${missing[@]}" >/dev/null
}

install_dotnet() {
  local channel home=/usr/local/share/dotnet installer
  if command -v dotnet >/dev/null; then home=$(dirname "$(readlink -f "$(command -v dotnet)")"); fi
  installer=$(mktemp)
  for channel in "${DOTNET_CHANNELS[@]}"; do
    if [ -x "$home/dotnet" ] && "$home/dotnet" --list-sdks | grep -q "^${channel/./\\.}\."; then continue; fi
    [ -s "$installer" ] || fetch -o "$installer" https://dot.net/v1/dotnet-install.sh
    as_root bash "$installer" --channel "$channel" --install-dir "$home" --no-path
  done
  rm -f "$installer"
  # Tools started without the dotnet command find the runtime through this file.
  as_root mkdir -p /etc/dotnet
  echo "$home" | as_root tee /etc/dotnet/install_location >/dev/null
  link_tools "$home" dotnet
}

install_rust() {
  local bin=${CARGO_HOME:-$HOME/.cargo}/bin
  export PATH="$bin:$PATH"
  command -v rustup >/dev/null || fetch https://sh.rustup.rs | sh -s -- -y --profile minimal --no-modify-path
  rustup toolchain install stable --profile minimal --component rustfmt,clippy,llvm-tools-preview
  rustup default stable
  link_tools "$(dirname "$(command -v rustup)")" rustup cargo rustc rustfmt cargo-fmt cargo-clippy clippy-driver
}

install_tarpaulin() {
  local arch sha scratch
  [ "$(cargo-tarpaulin --version 2>/dev/null | grep -oE '[0-9.]+$')" != "$TARPAULIN" ] || return 0
  case "$(uname -m)" in aarch64 | arm64) arch=aarch64 sha=$TARPAULIN_SHA_ARM64 ;; *) arch=x86_64 sha=$TARPAULIN_SHA_X64 ;; esac
  scratch=$(mktemp -d)
  fetch -o "$scratch/t.tgz" "https://github.com/xd009642/tarpaulin/releases/download/$TARPAULIN/cargo-tarpaulin-$arch-unknown-linux-musl.tar.gz"
  echo "$sha  $scratch/t.tgz" | sha256sum --check --quiet
  as_root tar -xzf "$scratch/t.tgz" -C /usr/local/bin --no-same-owner cargo-tarpaulin
  rm -rf "$scratch"
}

install_node() {
  local base=https://nodejs.org/dist/latest-v$NODE_MAJOR.x home=/opt/node$NODE_MAJOR arch scratch archive
  [ "$(node -p 'process.versions.node.split(".")[0]' 2>/dev/null || echo 0)" -lt "$NODE_MAJOR" ] || return 0
  case "$(uname -m)" in aarch64 | arm64) arch=arm64 ;; *) arch=x64 ;; esac
  scratch=$(mktemp -d)
  fetch -o "$scratch/sums" "$base/SHASUMS256.txt"
  archive=$(sed -n "s/^[0-9a-f]*  \(node-.*-linux-$arch\.tar\.gz\)\$/\1/p" "$scratch/sums")
  fetch -o "$scratch/$archive" "$base/$archive"
  (cd "$scratch" && grep " $archive\$" sums | sha256sum --check --quiet)
  as_root mkdir -p "$home"
  as_root tar -xzf "$scratch/$archive" -C "$home" --strip-components=1 --no-same-owner
  rm -rf "$scratch"
  link_tools "$home/bin" node npm npx
  hash -r
}

# The browser the reporting tests drive, at the version their project pins.
install_browser() {
  local project=Reporting/Nimblesite.Reporting.Integration.Tests/Nimblesite.Reporting.Integration.Tests.csproj version location
  version=$(sed -n 's/.*"Microsoft.Playwright" Version="\([^"]*\)".*/\1/p' "$project")
  while read -r location; do
    [ -d "$location" ] || { npx -y "playwright@$version" install --with-deps chromium; return; }
  done < <(npx -y "playwright@$version" install --dry-run chromium | sed -n 's/.*Install location: *//p')
}

install_packages ca-certificates curl clang zlib1g-dev libicu-dev bc jq
install_node
install_dotnet
install_rust
install_tarpaulin
make setup
[ Website/node_modules/.package-lock.json -nt Website/package-lock.json ] || npm ci --prefix Website --ignore-scripts --no-audit --no-fund
install_browser
