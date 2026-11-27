#!/usr/bin/env bash
# Prints a markdown table and exits 1 unless every cell matches. Missing STARTED, DONE or a cell line fails.
set -u
dir="${1:?usage: assert-cells.sh <artifacts-dir>}"
log="$dir/logcat.txt"
failed=0
echo '| Cell | Expected | Observed | Result |'
echo '|---|---|---|---|'

for marker in STARTED DONE; do
    if grep -q "C33 $marker" "$log" 2>/dev/null; then r=PASS; else r=FAIL; failed=1; fi
    echo "| $marker | logged | count=$(grep -c "C33 $marker" "$log" 2>/dev/null) | $r |"
done

check_cell() {
    local cell="$1" expect="$2" line cancelled elapsed final target result=PASS
    line=$(grep -o "REPRO_RESULT cell=$cell .*" "$log" 2>/dev/null | head -1)
    if [ -z "$line" ]; then
        failed=1; echo "| $cell | $expect | line missing | FAIL |"; return
    fi
    cancelled=$(sed -n 's/.*secondCancelled=\([A-Za-z]*\).*/\1/p' <<< "$line")
    elapsed=$(sed -n 's/.*elapsedMs=\([0-9]*\).*/\1/p' <<< "$line")
    final=$(sed -n 's/.*final=\([-0-9.]*\).*/\1/p' <<< "$line")
    target=$(sed -n 's/.*target=\([-0-9.]*\).*/\1/p' <<< "$line")
    if [ "$expect" = bug ]; then
        [ "$cancelled" = True ] || result=FAIL
        awk -v f="$final" -v t="$target" 'BEGIN { exit !(f < t - 0.01) }' || result=FAIL
        [ "${elapsed:-9999}" -lt 150 ] || result=FAIL
    else
        [ "$cancelled" = False ] || result=FAIL
        awk -v f="$final" -v t="$target" 'BEGIN { d = f - t; if (d < 0) d = -d; exit !(d <= 0.01) }' || result=FAIL
        [ "${elapsed:-0}" -ge 250 ] || result=FAIL
    fi
    [ "$result" = PASS ] || failed=1
    echo "| $cell | $expect | $line | $result |"
}

for kind in fade translate; do
    check_cell "bug-$kind" bug
    check_cell "control-$kind" clean
    check_cell "fix-$kind" clean
done
grep -c 'C33 CELLERROR' "$log" 2>/dev/null | grep -qx 0 || { echo "| CELLERROR | none | found | FAIL |"; failed=1; }
exit $failed
