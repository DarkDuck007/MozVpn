# A lost server session, as after a long sleep: everything drops at D, the server restarts (its sessions are gone), and the
# network is back at D+U. env: T=LiteNet|MZRoam LINE TUN=1 DNSP=1 (resolver is another local program) CLI SRV D U AFTER CUT (iptables args)
export PATH=$PATH:/usr/sbin HOME=$S/home DOTNET_CLI_TELEMETRY_OPTOUT=1
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up
ip netns add srv; V="ip netns exec srv"
ip link add c0 type veth peer name s0 netns srv
ip addr add 11.7.0.9/24 dev c0; ip link set c0 up; ip route add default via 11.7.0.2
$V ip link set lo up; $V ip addr add 11.7.0.2/24 dev s0; $V ip link set s0 up; $V ip route add default via 11.7.0.9
for a in 12.9.9.7 12.9.9.8 12.9.9.9 12.9.9.53; do $V ip addr add $a/32 dev lo; done
tc qdisc add dev c0 root netem delay 20ms limit 5000; $V tc qdisc add dev s0 root netem delay 20ms limit 5000
L=$S/logs/lost_$NAME; t0=$(date +%s.%N); el(){ printf "%.1f" $(echo "$(date +%s.%N)-$t0"|bc); }
$V python3 $S/gen.py 12.9.9.9 & $V python3 $S/stun.py 12.9.9.7 12.9.9.8 > $L.stun &
$V python3 $S/dns.py serve 12.9.9.53 4443 moz.test=11.7.0.2 stun.test=12.9.9.7 stun2.test=12.9.9.8 &
echo "nameserver 127.0.2.2" > $S/logs/resolv_$NAME; mount --bind $S/logs/resolv_$NAME /etc/resolv.conf
python3 $S/dns.py proxy 127.0.2.2 12.9.9.53 4443 > $L.dns &
srv(){ cd $S/${SRV:-server}; exec ip netns exec srv env ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_PUBLIC_IP=11.7.0.2 MOZ_ROAM_ENABLED=true MOZ_ROAM_SEED=benchseed MOZ_MPROAM_TCP_PORTS="993 4381" dotnet DirtySocksASP.dll >> $L.server 2>&1; }
[ -n "$SRVPRE" ] && eval "$V $SRVPRE"
: > $L.server; srv & SP=$!
for k in $(seq 80); do $V curl -s -m 1 -o /dev/null http://11.7.0.2:6889/version && break; sleep .25; done
[ -n "$PRE" ] && eval "$PRE"
cd $S/${CLI:-cli}
env MOZ_CLI_STUN=stun.test:3478,stun2.test:3478 MOZ_CLI_SERVER="$LINE" MOZ_CLI_TRANSPORT=$T MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 $XENV dotnet MozVPN_CLI.dll 2>&1 | python3 $S/stamp.py > $L.client &
for k in $(seq 100); do curl -s -m 2 -o /dev/null --socks5-hostname 127.0.0.1:26075 http://12.9.9.9:8000/hi && break; sleep .1; done
[ $k = 100 ] && { echo "[$NAME] never connected"; tail -n 20 $L.client; exit 1; }
if [ -n "$TUN" ]; then
 D_=$(readlink -f $(command -v dotnet)); dotnet $S/cfg/cfgtool.dll $D_ $S/sb/sing-box 26075 15353 11.7.0.2 http://moz.test:6889/ > $L.json
 (sleep 1000 | sh $S/sb/moz-tun-run.sh 15353 0 $S/sb/sing-box run -c $L.json > $L.sb 2>&1) &
 for k in $(seq 50); do grep -q "sing-box started" $L.sb && break; sleep .1; done; sleep 1
fi
get(){ if [ -n "$TUN" ]; then curl -s -m ${1:-3} -o /dev/null http://12.9.9.9:8000/hi; else curl -s -m ${1:-3} -o /dev/null --socks5-hostname 127.0.0.1:26075 http://12.9.9.9:8000/hi; fi; }
get && echo "[$NAME] works at start$([ -n "$TUN" ] && echo ' through the TUN')" || echo "[$NAME] does not work at start"
$V curl -s -m 1 -o /dev/null http://11.7.0.2:6889/version; sleep ${D:-3}
CUT=${CUT:--j DROP}; a=$(el); iptables -I OUTPUT -o c0 $CUT; iptables -I INPUT -i c0 $CUT
[ -n "$NOKILL" ] || { sleep 2; kill $SP; sleep 1; kill -9 $SP 2>/dev/null; pkill -9 -f DirtySocksASP.dll; sleep 1; srv & }
while [ $(echo "$(el)-$a < ${U:-28}"|bc) = 1 ]; do sleep .2; done
[ -n "$ATBACK" ] && eval "$ATBACK"
iptables -D OUTPUT -o c0 $CUT; iptables -D INPUT -i c0 $CUT; b=$(el); r=
while [ $(echo "$(el)-$b < ${AFTER:-45}"|bc) = 1 ]; do get 2 && { r=$(echo "$(el)-$b"|bc); break; }; sleep .2; done
[ -n "$r" ] && echo "[$NAME] recovered $r s after the network came back" || echo "[$NAME] NOT recovered within ${AFTER:-45} s"
[ -n "$POST" ] && eval "$POST"
grep -aE "econnect|giving up|timed out|resolve|Resource temp|Name or service|not known|failed|gave|Interfaces for|forgetting|session" $L.client | cut -c1-170 | tail -n ${LINES_:-9}
echo "    dns proxy: $(grep -c ' ok$' $L.dns) answered, $(grep -vc ' ok$' $L.dns) failed; stun requests $(wc -l < $L.stun)"
