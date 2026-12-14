#!/bin/sh
# run.sh label cli srv ; env CQ / SQ = qdisc args of client / server egress, SEQ, SECS, CONNS
export L=$1 CLI=$2 SRV=$3; exec unshare -Urnm -pf --kill-child --mount-proc bash $S/bench/in.sh
