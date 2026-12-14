export PATH=$PATH:/usr/sbin:/sbin S=${S:?set S to a work folder}; export HOME=$S/home DOTNET_CLI_TELEMETRY_OPTOUT=1
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up; ip netns add srv
for x in "w 1 100" "c 2 200"; do set -- $x; n=$1; i=$2
 ip link add ${n}0 type veth peer name ${n}1 netns srv; ip addr add 10.$i.0.2/24 dev ${n}0; ip link set ${n}0 up
 ip -n srv addr add 10.$i.0.1/24 dev ${n}1; ip -n srv link set ${n}1 up; ip route add default via 10.$i.0.1 dev ${n}0 metric $3
done
ip -n srv link set lo up; ip -n srv addr add 10.9.9.9/32 dev lo
W="netem delay 8ms limit 20000"; FQ="fq maxrate 20mbit limit 20000 flow_limit 1000"; C="netem delay 30ms rate 30mbit limit 300"
tc qdisc add dev w0 root handle 1: $W; tc qdisc add dev w0 parent 1:1 $FQ; tc qdisc add dev c0 root $C
ip netns exec srv tc qdisc add dev w1 root handle 1: $W; ip netns exec srv tc qdisc add dev w1 parent 1:1 $FQ; ip netns exec srv tc qdisc add dev c1 root $C
ip netns exec srv python3 $S/bench/gen.py >/dev/null 2>&1 &
cd $S/$SRV; ip netns exec srv env ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_ROAM_ENABLED=true MOZ_ROAM_SEED=b MOZ_MPROAM_TCP_PORTS="993 4381 7070" MOZ_CC_DEBUG=$CCD dotnet DirtySocksASP.dll > $S/bench/srv-$L.log 2>&1 &
sleep 4
cd $S/$CLI; env MOZ_PATHS=all MOZ_MPROAM_FORCE=${FORCE-stream} MOZ_ROAM_DEBUG=1 MOZ_CLI_SERVER="http://10.9.9.9:6889/#seed=b&ws=/mproam&tcp=993&tcp=4381&tcp=7070$ROT" MOZ_CLI_TRANSPORT=MZRoam MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 dotnet MozVPN_CLI.dll > $S/bench/cli-$L.log 2>&1 &
python3 $S/bench/t.py "$L"
