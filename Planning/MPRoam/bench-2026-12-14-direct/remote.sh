# r.sh label net(open|sym|noudp|nostun) secs [ENV=..]  ; client in a transient unit, so cgroup rules can shape only it
cd /var/tmp/mozcli; L=$1; N=$2; T=$3; shift 3; U=mozclitest; G="-m cgroup --path system.slice/$U.service"
sudo systemctl stop $U 2>/dev/null; rm -f cli-$L.log
SERVER=${SERVER:-http://168.110.52.213:6893/#seed=moztest-direct&ws=/mproam&tcp=6894&tcp=6895}
sudo systemd-run -q --collect --unit=$U --uid=$(id -u) -p MemoryMax=170M -p WorkingDirectory=$PWD -E MOZ_CLI_STUN=@/var/tmp/mozcli/stunlist.txt -E "MOZ_CLI_SERVER=$SERVER" -E MOZ_CLI_TRANSPORT=MZRoam -E MOZ_CLI_SOCKS=26175 -E MOZ_CLI_HTTP=26185 "${@/#/--setenv=}" sh -c "sleep 2; exec dotnet MozVPN_CLI.dll > cli-$L.log 2>&1"
sleep .5; R=""
add() { sudo iptables "$@" && R="$R|$*"; }
case $N in
 sym) add -t nat -I POSTROUTING $G -p udp -j MASQUERADE --random-fully;;
 noudp) add -I OUTPUT $G ! -o lo -p udp ! --dport 53 -j DROP;;
 nosrv) add -I OUTPUT $G -d 168.110.52.213 -p udp -j DROP;;
 nostun) for p in 3478 3479 19302 5349; do add -I OUTPUT $G -p udp --dport $p -j DROP; done;;
esac
sleep 2; for i in $(seq 60); do curl -s -m 2 -o /dev/null --socks5-hostname 127.0.0.1:26175 -X POST -d x $GENURL && break; sleep .2; done
sleep $T
echo "== $L ($N)"; grep -aE "NAT\]|\[MPRoam\] (Direct|No direct|UDP seems|The direct|The server did)|\[Net\] (UDP|The net)|Exception" cli-$L.log | grep -av "Stream route" | cut -c1-165 | head -12
if [ -n "$BENCH" ]; then for k in 1 2 3; do
 for i in 1 2 3 4; do curl -s -m $BENCH -o /dev/null -w '%{size_download}\n' --socks5-hostname 127.0.0.1:26175 $GENURL & done | awk -v t=$BENCH '{s+=$1} END {printf "  down %.1f MB/s\n", s/t/1e6}'; done
 head -c 60000000 /dev/zero > /dev/null; timeout 30 sh -c "head -c 60000000 /dev/zero | curl -s -o /dev/null -w '  up %{speed_upload} B/s\n' --socks5-hostname 127.0.0.1:26175 -H 'Expect:' --data-binary @- $GENURL"
fi
sudo systemctl stop $U
echo "$R" | tr '|' '\n' | while read -r r; do [ -n "$r" ] && sudo iptables $(echo "$r" | sed 's/-I /-D /'); done
