#!/usr/bin/env bash
# One launch runs every cell, so a failure to start is caught by the missing STARTED line.
set -u -o pipefail

package=com.example.c33repro
artifacts="artifacts/android"
mkdir -p "$artifacts"

adb logcat -G 16M

apk=$(ls app/C33Repro/bin/Release/*/android-x64/*-Signed.apk | head -1)
timeout 300 adb install -r "$apk" > "$artifacts/install.txt" 2>&1 || { sleep 10; timeout 300 adb install -r "$apk" > "$artifacts/install.txt" 2>&1; } || { echo "Install failed"; cat "$artifacts/install.txt"; exit 1; }

adb logcat -c
timeout 60 adb shell am start -W -n "$package/com.example.c33repro.MainActivity" > "$artifacts/am-start.txt" 2>&1

waited=0
while [ "$waited" -lt 120 ]; do
    adb logcat -d -s C33:I | grep -q 'C33 DONE' && break
    sleep 2
    waited=$((waited + 2))
done

adb logcat -d > "$artifacts/logcat.txt"
adb shell am force-stop "$package"
