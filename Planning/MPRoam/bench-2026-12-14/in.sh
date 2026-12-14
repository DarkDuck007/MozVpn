export PATH=$PATH:/usr/sbin:/sbin S=${S:?set S to a work folder}; export HOME=$S/home DOTNET_CLI_TELEMETRY_OPTOUT=1
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up; ip netns add srv
ip link add w0 type veth peer name w1 netns srv; ip addr add 10.1.0.2/24 dev w0; ip link set w0 up
ip -n srv addr add 10.1.0.1/24 dev w1; ip -n srv link set w1 up; ip -n srv link set lo up; ip route add default via 10.1.0.1
ethtool -K w0 tso off gso off 2>/dev/null
[ -n "$CQ" ] && { tc qdisc add dev w0 root handle 1: $CQ || exit 1; }
[ -n "$CQ2" ] && { tc qdisc add dev w0 parent 1:1 $CQ2 || exit 1; }
[ -n "$SQ" ] && { ip netns exec srv tc qdisc add dev w1 root handle 1: $SQ || exit 1; }
[ -n "$SQ2" ] && { ip netns exec srv tc qdisc add dev w1 parent 1:1 $SQ2 || exit 1; }
ip netns exec srv python3 $S/bench/gen.py >/dev/null 2>&1 &
cd $S/$SRV; ip netns exec srv env ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_ROAM_ENABLED=true MOZ_ROAM_SEED=b MOZ_MPROAM_TCP_PORTS="993 4381 7070" MOZ_CC_DEBUG=$CCD dotnet DirtySocksASP.dll > $S/bench/srv-$L.log 2>&1 &
sleep 4
cd $S/$CLI; env MOZ_MPROAM_FORCE=${FORCE-stream} MOZ_ROAM_DEBUG=1 MOZ_CLI_SERVER="http://10.1.0.1:6889/#seed=b&ws=/mproam&tcp=993&tcp=4381&tcp=7070$ROT" MOZ_CLI_TRANSPORT=MZRoam MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 dotnet MozVPN_CLI.dll > $S/bench/cli-$L.log 2>&1 &
python3 $S/bench/t.py "$L"
