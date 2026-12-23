export S=$(cd "$(dirname "$0")" && pwd)
exec timeout ${TMO:-115} unshare -Urnm -pf --kill-child --mount-proc bash $S/tput_inner.sh
