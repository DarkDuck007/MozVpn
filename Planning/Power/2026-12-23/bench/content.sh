export S=$(cd "$(dirname "$0")" && pwd)
exec timeout ${TMO:-115} unshare -Urnm -pf --kill-child --mount-proc bash $S/content_inner.sh
