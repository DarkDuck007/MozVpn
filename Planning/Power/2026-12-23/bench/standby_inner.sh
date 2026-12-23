# env: S, MODE=reliable|mzroam|mproam|mproam_noudp, CLI, SRV, W=window seconds, WARM
export PATH=$PATH:/usr/sbin HOME=$S/home DOTNET_CLI_TELEMETRY_OPTOUT=1
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up
ip netns add srv; V="ip netns exec srv"
ip link add c0 type veth peer name s0 netns srv
ip addr add 10.7.0.9/24 dev c0; ip link set c0 up; ip route add default via 10.7.0.2
$V ip link set lo up; $V ip addr add 10.7.0.2/24 dev s0; $V ip link set s0 up; $V ip route add default via 10.7.0.9
for a in 10.9.9.7 10.9.9.8; do $V ip addr add $a/32 dev lo; done
tc qdisc add dev c0 root netem delay 40ms limit 5000; $V tc qdisc add dev s0 root netem delay 40ms limit 5000
for c in OUTPUT INPUT; do iptables -N c$c; done
iptables -A OUTPUT -o c0 -j cOUTPUT; iptables -A INPUT -i c0 -j cINPUT
for c in cOUTPUT cINPUT; do iptables -A $c -p udp; iptables -A $c -p tcp --syn; iptables -A $c -p tcp; done
[ "$MODE" = mproam_noudp ] && iptables -A OUTPUT -o c0 -p udp -j DROP
L=$S/logs/idle_$NAME; $V python3 $S/gen.py & $V python3 $S/svc.py & $V python3 $S/stun.py 10.9.9.7 10.9.9.8 > $L.stun &
cd $S/${SRV:-server}; $V env ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_PUBLIC_IP=10.7.0.2 MOZ_ROAM_ENABLED=true MOZ_ROAM_SEED=benchseed MOZ_MPROAM_TCP_PORTS="993 4381" dotnet DirtySocksASP.dll > $L.server 2>&1 &
for k in $(seq 80); do $V curl -s -m 1 -o /dev/null http://10.7.0.2:6889/version && break; sleep .25; done
T=MZRoam; LINE="http://10.7.0.2:6889/#seed=benchseed"
case $MODE in reliable) T=LiteNet; LINE="http://10.7.0.2:6889/";; mproam*) LINE="$LINE&ws=/mproam&tcp=993&tcp=4381";; esac
cd $S/${CLI:-cli_old}
rm -f $L.standby; env MOZ_CLI_STANDBY_FILE=$L.standby MOZ_CLI_STUN=10.9.9.7:3478,10.9.9.8:3478 MOZ_CLI_SERVER="$LINE" MOZ_CLI_TRANSPORT=$T MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 $XENV dotnet MozVPN_CLI.dll > $L.client 2>&1 &
C=$!
for k in $(seq 150); do curl -s -m 2 -o /dev/null --socks5-hostname 127.0.0.1:26075 -X POST -d x http://127.0.0.1:8000/ && break; sleep .1; done
[ $k = 150 ] && { echo "[$NAME] never connected"; tail -n 15 $L.client; exit 1; }

$V python3 $S/push.py serve $GAPS &
sleep ${WARM:-6}
python3 $S/push.py read > $L.push & 
ask(){ curl -s -m 25 -o /dev/null -w "%{time_total}" --socks5-hostname 127.0.0.1:26075 -X POST -d x http://127.0.0.1:8000/; }
python3 $S/sniff.py 15 > $L.awake
[ -n "$NOSTANDBY" ] || touch $L.standby
sleep ${SETTLE:-32}
snap0=$(cat /proc/$C/status | awk '/^voluntary/{print $2}'); u0=$(awk '{print $14+$15}' /proc/$C/stat)
python3 $S/sniff.py ${W:-60} > $L.quiet
u1=$(awk '{print $14+$15}' /proc/$C/stat)
r1=$(ask); sleep 3; rm -f $L.standby; r2=$(ask); sleep 4; r3=$(ask)
echo "[$NAME] awake: $(cat $L.awake)"; echo "[$NAME] quiet: $(cat $L.quiet)"
echo "[$NAME] cpu $(( (u1-u0)*10*1000/${W:-60}/1000 )) ms/s; request in standby $r1 s, on waking $r2 s, later $r3 s; $(cat $L.push); reconnects $(grep -c 'Reconnected\|econnecting' $L.client)"
grep -aiE "standby|error|exception" $L.client | head -${LOGN:-6}
