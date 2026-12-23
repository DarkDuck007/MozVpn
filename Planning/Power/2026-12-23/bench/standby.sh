export S=$(cd "$(dirname "$0")" && pwd)
exec timeout -s KILL ${TMO:-170} unshare -Urnm -pf --kill-child --mount-proc bash $S/standby_inner.sh
