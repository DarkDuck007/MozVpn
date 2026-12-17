export S=$(cd "$(dirname "$0")" && pwd)
exec timeout ${TMO:-110} unshare -Urnm -pf --kill-child --mount-proc bash $S/innerR.sh
