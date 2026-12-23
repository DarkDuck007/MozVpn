export B=$(cd "$(dirname "$0")/.." && pwd) V=$(cd "$(dirname "$0")" && pwd); export S=$B TMPDIR=$V/tmp; mkdir -p $V/log $V/tmp
exec timeout -s KILL ${TMO:-240} unshare -Urnm -pf --kill-child --mount-proc bash $V/outer_inner.sh
