#!/bin/sh
# usage: VAR=.. run.sh ; everything dies with the pid namespace
exec unshare -Urnm -pf --kill-child --mount-proc bash /tmp/claude-1000/s/491028523466/scratchpad/bench/inner.sh
