#!/usr/bin/env bash
# Runs fujishare against tnfs_probe.py in the main configurations (used by GitHub Actions, works
# locally too, also in Git Bash on Windows):
#
#   tools/ci_test.sh src/FujiShare/bin/Release/net10.0/fujishare
#
# Builds a small test folder in a temporary directory, then for each server configuration starts
# the server, runs the probe over UDP and TCP and stops the server. Exits non-zero if any check fails.
set -u

# Absolute paths; in Git Bash in Windows form (C:/...), since path conversion is off below.
abs() { (cd "$1" && { pwd -W 2>/dev/null || pwd; }); }
exe="$(abs "$(dirname "$1")")/$(basename "$1")"
tools="$(abs "$(dirname "$0")")"
python="${PYTHON:-python3}"
"$python" --version >/dev/null 2>&1 || python=python   # Windows: python3 may be a Store stub
# MSYS_NO_PATHCONV: Git Bash must not turn TNFS paths such as /GAMES into Windows paths.
export PYTHONIOENCODING=utf-8 MSYS_NO_PATHCONV=1
port=16384
work="$(abs "$(mktemp -d)")"
trap 'rm -rf "$work"' EXIT

"$python" -I "$tools/make_test_share.py" "$work/share" || exit 1

failed=0
# run "<server options>" "<probe options>"
run() {
    (cd "$work" && exec "$exe" -q $1 share) &
    local pid=$!
    sleep 3
    for transport in "" --tcp; do
        local label="[server: ${1:-defaults}] [probe: $2 ${transport:-UDP}]"
        if out="$("$python" -I "$tools/tnfs_probe.py" -p $port $2 $transport 2>&1)"; then
            echo "PASS $label"
        else
            echo "FAIL $label"
            echo "$out" | grep -v '^\[PASS\]'
            failed=1
        fi
    done
    kill $pid 2>/dev/null
    wait $pid 2>/dev/null
}

run "" ""
run "--write --allow-delete" "--write --delete"
run "--atr" "--atr /GAMES --atr-inverse"
run "--names 83 --atr" "--names-check 83 / --atr /GAMES"
run "--atr" "--atr /Demo --atr-name Demo1.ATR"          # a real Demo.ATR there: the image is numbered
run "--atr --atr-name FUJISHARE.ATR" "--atr /GAMES --atr-name FUJISHARE.ATR"
run "--charset utf8" "--names-check utf8 /"
run "--atr --atr-plain" "--atr /GAMES --no-atr-inverse"
run "--atr --charset utf8" "--atr /GAMES --no-atr-inverse"
run "--atr --atr-write memory" "--atr /GAMES --atr-write memory"
run "--atr --write --allow-delete" "--atr /GAMES --write --delete"   # writing to the image is still refused
run "--atr --write --allow-delete --atr-write memory" "--atr /GAMES --write --delete --atr-write memory"
run "--atr --write --allow-delete --atr-write save" "--atr /GAMES --write --delete --atr-write save"

if [ $failed -ne 0 ]; then echo "Some checks failed."; exit 1; fi
echo "All configurations passed."
