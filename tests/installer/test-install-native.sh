#!/usr/bin/env bash
# Tests scripts/install-native.sh retry behaviour with a fake curl on PATH.
# No network access is used.
set -u
repo="$(cd "$(dirname "$0")/../.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
fails=0

# Release fixture: a tarball per runtime identifier plus native-checksums.txt.
mkdir -p "$work/release" "$work/bin"
for rid in linux-x64 linux-musl-x64 linux-arm64 osx-x64 osx-arm64; do
  mkdir -p "$work/stage/ordo-$rid"
  printf '#!/usr/bin/env sh\necho ordo-fake\n' > "$work/stage/ordo-$rid/ordo"
  chmod +x "$work/stage/ordo-$rid/ordo"
  echo 9.9.9 > "$work/stage/ordo-$rid/VERSION"
  tar -czf "$work/release/ordo-$rid.tar.gz" -C "$work/stage" "ordo-$rid"
done
(cd "$work/release" && sha256sum ordo-*.tar.gz > native-checksums.txt)

# Fake curl. FAKE_PLAN has one line per call: "ok", "http <code>" or "exit <rc>".
# Calls past the end of the plan repeat the last line. Calls are counted in FAKE_COUNT.
cat > "$work/bin/curl" <<'FAKE'
#!/usr/bin/env bash
out=""; url=""
while [ "$#" -gt 0 ]; do
  case "$1" in
    -o) out="$2"; shift 2 ;;
    -w|--connect-timeout|--max-time) shift 2 ;;
    -*) shift ;;
    *) url="$1"; shift ;;
  esac
done
n=$(( $(cat "$FAKE_COUNT" 2>/dev/null || echo 0) + 1 )); echo "$n" > "$FAKE_COUNT"
line="$(sed -n "${n}p" "$FAKE_PLAN")"; [ -n "$line" ] || line="$(tail -n 1 "$FAKE_PLAN")"
set -- $line
case "$1" in
  ok) cp "$FAKE_RELEASE/$(basename "$url")" "$out"; printf '200' ;;
  http) : > "$out"; printf '%s' "$2" ;;
  exit) echo "curl: (fake) failure $2" >&2; printf '000'; exit "$2" ;;
esac
FAKE
chmod +x "$work/bin/curl"

# run NAME PLAN... -- runs the installer; leaves status in $status, stderr in $work/err, curl calls in $calls.
run() {
  printf '%s\n' "$@" > "$work/plan"; : > "$work/count"; rm -rf "$work/home"
  PATH="$work/bin:$PATH" FAKE_PLAN="$work/plan" FAKE_COUNT="$work/count" FAKE_RELEASE="$work/release" \
    ECHELON_RELEASE_BASE_URL="https://example.invalid/v9.9.9" ECHELON_INSTALL_RETRY_DELAY=0 \
    sh "$repo/scripts/install-native.sh" --version 9.9.9 --install-base "$work/home" >"$work/out" 2>"$work/err"
  status=$?; calls="$(cat "$work/count")"
}
check() { # description, condition result
  if [ "$2" = 0 ]; then echo "ok   - $1"; else echo "FAIL - $1"; sed 's/^/       /' "$work/err"; fails=$((fails+1)); fi
}

# 1. Transient failures (HTTP 618, 503, curl timeout) then success.
run "http 618" "exit 28" "http 503" ok ok
check "transient failures then success: installs" "$([ "$status" = 0 ] && [ -x "$work/home/bin/ordo" ] && echo 0 || echo 1)"
check "transient failures then success: 3 retries + 2 downloads = 5 calls" "$([ "$calls" = 5 ] && echo 0 || echo 1)"
check "transient failures then success: retries are reported" "$(grep -q 'retrying' "$work/err" && echo 0 || echo 1)"

# 2. Retry exhaustion: 1 attempt + 5 retries, then a diagnostic naming URL, status and attempts.
run "http 618"
check "exhaustion: fails" "$([ "$status" = 1 ] && echo 0 || echo 1)"
check "exhaustion: exactly 6 attempts" "$([ "$calls" = 6 ] && echo 0 || echo 1)"
check "exhaustion: final diagnostics" "$(grep -q 'HTTP status: 618' "$work/err" && grep -q 'attempts: 6 of 6' "$work/err" && grep -q 'Retries exhausted' "$work/err" && echo 0 || echo 1)"

# 3. Permanent failures fail fast, with no retry.
for code in 401 403 404; do
  run "http $code"
  check "permanent HTTP $code: single attempt, exit 1" "$([ "$status" = 1 ] && [ "$calls" = 1 ] && grep -q "HTTP status: $code" "$work/err" && echo 0 || echo 1)"
done
run "exit 60"
check "permanent curl failure (TLS certificate): single attempt" "$([ "$status" = 1 ] && [ "$calls" = 1 ] && echo 0 || echo 1)"

# 4. Checksum mismatch is never retried.
cp "$work/release/native-checksums.txt" "$work/good"
sed 's/^[0-9a-f]\{64\}/0000000000000000000000000000000000000000000000000000000000000000/' "$work/good" > "$work/release/native-checksums.txt"
run ok
cp "$work/good" "$work/release/native-checksums.txt"
check "checksum mismatch: fails after exactly 2 downloads" "$([ "$status" = 1 ] && [ "$calls" = 2 ] && grep -q 'Checksum verification failed' "$work/err" && echo 0 || echo 1)"

# 5. Configuration errors fail before any download.
for bad in abc -1 99; do
  : > "$work/count"
  PATH="$work/bin:$PATH" FAKE_PLAN="$work/plan" FAKE_COUNT="$work/count" FAKE_RELEASE="$work/release" ECHELON_INSTALL_RETRIES="$bad" \
    sh "$repo/scripts/install-native.sh" --version 9.9.9 --install-base "$work/home" >/dev/null 2>"$work/err"
  s=$?
  check "invalid ECHELON_INSTALL_RETRIES=$bad: exit 2, no download" "$([ "$s" = 2 ] && [ ! -s "$work/count" ] && echo 0 || echo 1)"
done

[ "$fails" = 0 ] && echo "all installer retry tests passed" || { echo "$fails failure(s)"; exit 1; }
