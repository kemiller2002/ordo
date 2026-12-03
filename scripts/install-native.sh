#!/usr/bin/env sh
set -eu

REPO="kemiller2002/ordo"
VERSION=""
INSTALL_BASE="${ECHELON_HOME:-$HOME/.echelon}"

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version)
      VERSION="${2:-}"
      shift 2
      ;;
    --install-base)
      INSTALL_BASE="${2:-}"
      shift 2
      ;;
    -h|--help)
      echo "Usage: install-native.sh [--version X.Y.Z] [--install-base PATH]"
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

command -v curl >/dev/null 2>&1 || { echo "curl is required." >&2; exit 1; }
command -v tar >/dev/null 2>&1 || { echo "tar is required." >&2; exit 1; }

# Bounded retries for transient download failures only. Every request here is
# an idempotent GET into a fresh file, so repeating it is safe.
#   ECHELON_INSTALL_RETRIES      retries after the first attempt (0-10, default 5)
#   ECHELON_INSTALL_RETRY_DELAY  base seconds between attempts, multiplied by the
#                                attempt number (0-60, default 3)
RETRIES="${ECHELON_INSTALL_RETRIES:-5}"
RETRY_DELAY="${ECHELON_INSTALL_RETRY_DELAY:-3}"
case "$RETRIES" in ''|*[!0-9]*) echo "ECHELON_INSTALL_RETRIES must be an integer from 0 to 10." >&2; exit 2 ;; esac
case "$RETRY_DELAY" in ''|*[!0-9]*) echo "ECHELON_INSTALL_RETRY_DELAY must be an integer from 0 to 60." >&2; exit 2 ;; esac
[ "$RETRIES" -le 10 ] || { echo "ECHELON_INSTALL_RETRIES must be an integer from 0 to 10." >&2; exit 2; }
[ "$RETRY_DELAY" -le 60 ] || { echo "ECHELON_INSTALL_RETRY_DELAY must be an integer from 0 to 60." >&2; exit 2; }

# Classify one finished attempt as ok, transient or permanent.
# $1 = curl exit status, $2 = final HTTP status (000 for non-HTTP schemes such as file://).
classify_download() {
  if [ "$1" -eq 0 ]; then
    case "$2" in
      2??|000) echo ok ;;
      408|429|5??|618) echo transient ;;  # 618: expired signed release-asset URL (jwt:expired)
      *) echo permanent ;;                # 3xx leftovers, 401, 403, 404, 410, other 4xx
    esac
  else
    case "$1" in
      5|6|7|18|28|35|52|55|56|92) echo transient ;;  # resolve, connect, partial, timeout, TLS handshake, empty reply, reset, h2 stream
      *) echo permanent ;;  # unsupported/malformed URL, certificate failure, unreadable local file, ...
    esac
  fi
}

# fetch URL DEST: download with bounded retries; on failure print the last
# diagnostics and exit 1.
fetch() {
  fetch_url="$1"
  fetch_dest="$2"
  fetch_attempt=1
  fetch_max=$((RETRIES + 1))
  while :; do
    fetch_rc=0
    fetch_code="$(curl -sSL --connect-timeout 15 --max-time 300 -w '%{http_code}' -o "$fetch_dest" "$fetch_url" 2>"$tmp/curl.err")" || fetch_rc=$?
    fetch_kind="$(classify_download "$fetch_rc" "$fetch_code")"
    [ "$fetch_kind" != ok ] || return 0
    if [ "$fetch_kind" = transient ] && [ "$fetch_attempt" -lt "$fetch_max" ]; then
      fetch_wait=$((RETRY_DELAY * fetch_attempt))
      echo "Download attempt $fetch_attempt of $fetch_max failed (HTTP $fetch_code, curl exit $fetch_rc); retrying in ${fetch_wait}s." >&2
      sleep "$fetch_wait"
      fetch_attempt=$((fetch_attempt + 1))
      continue
    fi
    echo "Download failed: $fetch_url" >&2
    echo "  HTTP status: $fetch_code; curl exit status: $fetch_rc; failure is $fetch_kind; attempts: $fetch_attempt of $fetch_max." >&2
    [ ! -s "$tmp/curl.err" ] || sed 's/^/  curl: /' "$tmp/curl.err" >&2
    if [ "$fetch_kind" = transient ]; then
      echo "  Retries exhausted; try again later." >&2
    fi
    exit 1
  done
}

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT HUP INT TERM

if [ -z "$VERSION" ]; then
  fetch "https://api.github.com/repos/$REPO/releases/latest" "$tmp/latest.json"
  VERSION="$(sed -n 's/.*"tag_name":[[:space:]]*"v\([^"]*\)".*/\1/p' "$tmp/latest.json" | head -n 1)"
fi

[ -n "$VERSION" ] || { echo "Could not determine the latest Ordo version." >&2; exit 1; }

os="$(uname -s)"
arch="$(uname -m)"
case "$os" in
  Darwin) os_part="osx" ;;
  Linux) os_part="linux" ;;
  *) echo "Unsupported operating system: $os" >&2; exit 3 ;;
esac

case "$arch" in
  x86_64|amd64) arch_part="x64" ;;
  arm64|aarch64) arch_part="arm64" ;;
  *) echo "Unsupported architecture: $arch" >&2; exit 3 ;;
esac

rid="$os_part-$arch_part"
if [ "$rid" = "linux-x64" ]; then
  if [ -f /etc/alpine-release ] || (command -v ldd >/dev/null 2>&1 && ldd --version 2>&1 | grep -qi musl); then
    rid="linux-musl-x64"
  fi
fi

asset="ordo-$rid.tar.gz"
base_url="${ECHELON_RELEASE_BASE_URL:-https://github.com/$REPO/releases/download/v$VERSION}"

fetch "$base_url/$asset" "$tmp/$asset"
fetch "$base_url/native-checksums.txt" "$tmp/native-checksums.txt"

expected="$(awk -v file="$asset" '$2 == file { print $1 }' "$tmp/native-checksums.txt")"
[ -n "$expected" ] || { echo "No checksum found for $asset." >&2; exit 1; }

if command -v sha256sum >/dev/null 2>&1; then
  actual="$(sha256sum "$tmp/$asset" | awk '{print $1}')"
else
  actual="$(shasum -a 256 "$tmp/$asset" | awk '{print $1}')"
fi

[ "$actual" = "$expected" ] || { echo "Checksum verification failed for $asset." >&2; exit 1; }

tar -xzf "$tmp/$asset" -C "$tmp"
source_root="$tmp/ordo-$rid"
tool_root="$INSTALL_BASE/tools/ordo"
target="$tool_root/$VERSION"
current="$tool_root/current"
bin_dir="$INSTALL_BASE/bin"

mkdir -p "$tool_root" "$bin_dir"
if [ -d "$target" ]; then
  [ -x "$target/ordo" ] && [ -f "$target/VERSION" ] || {
    echo "Existing Ordo $VERSION installation is incomplete. Remove $target and retry." >&2
    exit 1
  }
else
  cp -R "$source_root" "$target"
  chmod +x "$target/ordo"
fi

if [ -e "$current" ] && [ ! -L "$current" ]; then
  echo "Cannot activate $VERSION because $current exists and is not a symlink." >&2
  exit 1
fi
rm -f "$current"
ln -s "$target" "$current"

for command_name in ordo sde; do
  cat > "$bin_dir/$command_name" <<EOF
#!/usr/bin/env sh
set -eu
home_dir="\$(CDPATH= cd -- "\$(dirname -- "\$0")/.." && pwd)"
tool_root="\$home_dir/tools/ordo/current"
SDE_PAYLOAD_DIR="\$tool_root/dist" exec "\$tool_root/ordo" "\$@"
EOF
  chmod +x "$bin_dir/$command_name"
done

printf '%s\n' "Installed Ordo $VERSION to $target"
printf '%s\n' "Commands: $bin_dir/ordo and $bin_dir/sde"
case ":$PATH:" in
  *":$bin_dir:"*) ;;
  *) printf '%s\n' "Add $bin_dir to PATH to invoke Ordo from any directory." ;;
esac
