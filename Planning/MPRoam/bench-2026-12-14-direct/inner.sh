# env: NAT=open|cone|sym  FW="rules run in the nat namespace"  SFW=1 (server side drops unknown UDP to direct ports)
#      SRV=server|server_old CLI=cli|cli_old T=seconds EV="script run beside" NAME=log name  LINE=extra server-line parts
export PATH=$PATH:/usr/sbin HOME=$S/home DOTNET_CLI_TELEMETRY_OPTOUT=1
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up
ip netns add nat; ip netns add srv
ip link add c0 type veth peer name n0 netns nat
ip link add s0 netns srv type veth peer name n1 netns nat
ip addr add 192.168.50.2/24 dev c0; ip link set c0 up; ip route add default via 192.168.50.1
N="ip netns exec nat"; V="ip netns exec srv"
$N ip link set lo up; $N ip addr add 192.168.50.1/24 dev n0; $N ip link set n0 up; $N ip addr add 10.7.0.1/24 dev n1; $N ip link set n1 up
$V ip link set lo up; $V ip link set s0 name p0; $V ip link add s0 type bridge; $V ip link set p0 master s0 up; $V ip addr add 10.7.0.2/24 dev s0; $V ip link set s0 up; $V ip route add default via 10.7.0.1
for a in 10.9.9.50 10.9.9.9 10.9.9.7 10.9.9.8; do $V ip addr add $a/32 dev lo; done
$N ip route add 10.9.9.0/24 via 10.7.0.2
$N sysctl -qw net.ipv4.ip_forward=1
tc qdisc add dev c0 root netem delay 20ms limit 5000; $N tc qdisc add dev n0 root netem delay 20ms limit 5000
case $NAT in cone) $N iptables -t nat -A POSTROUTING -o n1 -j MASQUERADE;; sym) $N iptables -t nat -A POSTROUTING -o n1 -p udp -j MASQUERADE --random-fully; $N iptables -t nat -A POSTROUTING -o n1 -j MASQUERADE;; esac
$N iptables -A INPUT -i n1 -p udp -j DROP
[ -n "$FW" ] && eval "$FW"
$V sysctl -qw net.ipv4.ip_local_port_range="61000 65000"
[ -n "$SFW" ] && { $V iptables -A INPUT -p udp -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT; $V iptables -A INPUT -i s0 -p udp --dport 61000:65535 -j DROP; }
# SNAT=1: the server takes no unsolicited UDP at all, as behind a NAT (STUN servers live in the same namespace)
[ -n "$SNAT" ] && { $V iptables -A INPUT -i s0 -p udp -d 10.9.9.50 -j DROP; $V iptables -A INPUT -p udp -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT; $V iptables -A INPUT -i s0 -p udp ! --dport 3478 -j DROP; }
[ -n "$NOSTUN" ] && $V iptables -I INPUT -i s0 -p udp --dport 3478 -j DROP
[ -n "$FRONT" ] && (cd $S; $V python3 $S/front.py $FRONT > $S/logs/$NAME.front &)
[ -n "$IF2" ] && { ip netns add nat2; M="ip netns exec nat2"; ip link add c1 type veth peer name n0 netns nat2; ip link add p1 netns srv type veth peer name n1 netns nat2
$V ip link set p1 master s0 up; ip addr add 192.168.51.2/24 dev c1; ip link set c1 up; ip route add default via 192.168.51.1 metric 200
$M ip link set lo up; $M ip addr add 192.168.51.1/24 dev n0; $M ip link set n0 up; $M ip addr add 10.7.0.3/24 dev n1; $M ip link set n1 up; $M ip route add 10.9.9.0/24 via 10.7.0.2
$M sysctl -qw net.ipv4.ip_forward=1; tc qdisc add dev c1 root netem delay 30ms limit 5000; $M tc qdisc add dev n0 root netem delay 30ms limit 5000
$M iptables -t nat -A POSTROUTING -o n1 -p udp -j MASQUERADE $([ "$IF2" = sym ] && echo --random-fully); $M iptables -t nat -A POSTROUTING -o n1 -j MASQUERADE; $M iptables -A INPUT -i n1 -p udp -j DROP; }
# counters at the client: everything UDP, and STUN
iptables -N cnt; iptables -A OUTPUT -o c0 -p udp -j cnt; iptables -A cnt -p udp --dport 3478; iptables -A cnt
L=$S/logs/$NAME; $V python3 $S/gen.py & $V python3 $S/stun.py 10.9.9.7 10.9.9.8 > $L.stun &
cd $S/${SRV:-server}; $V env ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_PUBLIC_IP=10.7.0.2 MOZ_ROAM_ENABLED=true MOZ_ROAM_SEED=benchseed MOZ_MPROAM_TCP_PORTS="993 4381" MOZ_ROAM_DEBUG=1 dotnet DirtySocksASP.dll 2>&1 | python3 $S/stamp.py > $L.server &
for k in $(seq 60); do $V curl -s -m 1 -o /dev/null http://10.7.0.2:6889/version && break; sleep .25; done
STUN=$(for i in $(seq 20 40); do printf "10.9.9.$i:3478,"; done)10.9.9.7:3478,10.9.9.8:3478
cd $S/${CLI:-cli}
env MOZ_CLI_STUN=$STUN MOZ_CLI_SERVER="${LINE:-http://10.7.0.2:6889/#seed=benchseed&ws=/mproam&tcp=993&tcp=4381}" MOZ_CLI_TRANSPORT=MZRoam MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 MOZ_ROAM_DEBUG=${DBG:-0} dotnet MozVPN_CLI.dll 2>&1 | python3 $S/stamp.py > $L.client &
t0=$(date +%s.%N)
for k in $(seq 100); do curl -s -m 2 -o /dev/null --socks5-hostname 127.0.0.1:26075 -X POST -d x http://127.0.0.1:8000/ && break; sleep .1; done
echo "[$NAME] first request done after $(echo "$(date +%s.%N)-$t0"|bc) s"
[ -n "$EV" ] && (eval "$EV") &
snap() { iptables -nvxL cnt | awk 'NR==3{s=$1} NR==4{printf "udp out %d pkts, stun %d\n",$1,s}'; }
sleep ${T:-8}; snap
[ -n "$T2" ] && { sleep $T2; snap; }
# several programs at once: do streams use the direct link?
for i in 1 2 3 4 5 6; do curl -s -m 3 -o /dev/null -w '%{size_download} ' --socks5-hostname 127.0.0.1:26075 http://127.0.0.1:8000/ & p="$p $!"; done; wait $p; echo bytes
echo "stun requests answered: $(wc -l < $L.stun)"
grep -aE "NAT\]|\[MPRoam\] (Direct|No direct|UDP seems|The direct|The server did)|\[Net\]|Exception|punch" $L.client | grep -v Route | cut -c1-190 | head -${LINES_:-14}
