#!/bin/sh
# ns.sh label hj cli srv "netem args" ["tbf args"]   one UDP path, in its own namespaces
export L=$1 HJ=$2 CLI=$3 SRV=$4 NE="$5" ; exec unshare -Urnm -pf --kill-child --mount-proc bash /tmp/claude-1000/s/790579952006/scratchpad/bench/nsin.sh
