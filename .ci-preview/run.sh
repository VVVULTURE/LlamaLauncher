#!/usr/bin/env bash
# Runs the app under Xvfb with the fake tools and takes screenshots of each state.
set -x
APPDIR="$1"
OUT="$2"
mkdir -p "$OUT"
export PATH=/tmp/fake/bin:$PATH
Xvfb :99 -screen 0 1440x900x24 -nolisten tcp &
sleep 2
export DISPLAY=:99
"$APPDIR/LlamaLauncher" > "$OUT/app-stdout.log" 2>&1 &
sleep 14
shot() { import -window root "$OUT/$1.png"; }
click() { xdotool mousemove "$1" "$2" click 1; }
shot 01-startup
click 1180 760; sleep 2; shot 02-selected
click 710 482; sleep 1.5; shot 03-loading
sleep 12; shot 04-prompt
sleep 11; shot 05-generating
sleep 8; shot 06-generating-later
sleep 14; shot 07-idle
click 1278 470; sleep 2; shot 08-tune-sheet
xdotool key Escape; sleep 1
click 1402 27; sleep 3; shot 09-setup
xdotool key Escape; sleep 2
click 70 877; sleep 2; shot 10-log
click 70 610; sleep 1
click 710 482; sleep 3; shot 11-stopped
cp /tmp/fake/config.ini "$OUT/" 2>/dev/null || true
