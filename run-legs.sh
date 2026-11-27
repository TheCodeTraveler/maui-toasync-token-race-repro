#!/usr/bin/env bash
# Runs each leg on its own and checks the exit code AND the marker line, so a leg that did not run cannot pass.
set -u
if [ -z "${CI:-}" ]; then dotnet build tests || exit 1; fi
export RESULTS_DIR="$PWD/results"
rm -rf results
mkdir -p results
fail=0
{ echo "| Leg | Expected | Observed | Result |"; echo "|---|---|---|---|"; } > results/summary.md

run_leg() {
  local name="$1" filter="$2" marker="$3" expected="$4"
  dotnet test tests --no-build --filter "FullyQualifiedName~$filter" --logger "console;verbosity=detailed" > "results/$name.log" 2>&1
  local rc=$?
  local observed result
  if [ $rc -eq 0 ] && grep -qF "$marker" results/markers.txt; then
    observed="test passed, marker '$marker' present"; result="OK"
  else
    observed="exit code $rc, marker present: $(grep -cF "$marker" results/markers.txt)"; result="FAIL"; fail=1
  fi
  echo "| $name | $expected | $observed | $result |" >> results/summary.md
}

bug="newer same-name run is aborted at once, never reaches its target"
ui="cancel on the UI thread: newer run reaches its target"
fix="cancel off the UI thread, own-run abort: newer run reaches its target"
run_leg bug-fade          Bug_Fade_CancelledOffUiThread          "MARKER BUG Fade secondCancelled=True secondDoneWithoutAFrame=True"           "FadeToAsync: $bug"
run_leg bug-translate     Bug_Translate_CancelledOffUiThread     "MARKER BUG Translate secondCancelled=True secondDoneWithoutAFrame=True"      "TranslateToAsync: $bug"
run_leg control-ui-fade   Control_Fade_CancelledOnUiThread       "MARKER CONTROL-UI Fade secondCancelled=False secondDoneWithoutAFrame=False"  "FadeToAsync, $ui"
run_leg control-ui-translate Control_Translate_CancelledOnUiThread "MARKER CONTROL-UI Translate secondCancelled=False secondDoneWithoutAFrame=False" "TranslateToAsync, $ui"
run_leg control-no-token  Control_Fade_NeverCancelled            "MARKER CONTROL-NOTOKEN Fade secondCancelled=False secondDoneWithoutAFrame=False" "FadeToAsync, first has no token: newer run reaches its target"
run_leg fix-fade          Fix_Fade_OwnRunAbort                   "MARKER FIX Fade secondCancelled=False secondDoneWithoutAFrame=False"         "FadeToAsync, $fix"
run_leg fix-translate     Fix_Translate_OwnRunAbort              "MARKER FIX Translate secondCancelled=False secondDoneWithoutAFrame=False"    "TranslateToAsync, $fix"
live="cancel off the UI thread, no second run: first ends on the pump that drains the queued abort, value strictly between start and target"
run_leg control-live-fade ControlLive_Fade_QueuedAbortEndsFirst "MARKER CONTROL-LIVE Fade firstCancelled=True endedOnPump=True" "FadeToAsync, MAUI as shipped, $live"
run_leg fix-live-fade     FixLive_Fade_OwnRunAbortEndsFirst "MARKER FIX-LIVE Fade firstCancelled=True endedOnPump=True" "FadeToAsync, own-run abort, $live"
run_leg fix-live-translate FixLive_Translate_OwnRunAbortEndsFirst "MARKER FIX-LIVE Translate firstCancelled=True endedOnPump=True" "TranslateToAsync, own-run abort, $live"

cat results/summary.md
exit $fail
