export PATH=$PATH:/usr/sbin:/sbin S=/tmp/claude-1000/s/790579952006/scratchpad; export HOME=$S/bench/home DOTNET_CLI_TELEMETRY_OPTOUT=1; mkdir -p $HOME
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up; ip netns add srv
ip link add w0 type veth peer name w1 netns srv; ip addr add 10.1.0.2/24 dev w0; ip link set w0 up; ip -n srv addr add 10.1.0.1/24 dev w1; ip -n srv link set w1 up; ip route add default via 10.1.0.1
tc qdisc add dev w0 root netem $NE; ip netns exec srv tc qdisc add dev w1 root netem $NE; ip -n srv link set lo up
[ -n "$POL" ] && ip netns exec srv tc qdisc replace dev w1 root tbf $POL
ip netns exec srv python3 $S/bench/gen.py >/dev/null 2>&1 &
cd $S/$SRV; ip netns exec srv env ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_ROAM_ENABLED=true MOZ_ROAM_SEED=b MOZ_CC_DEBUG=1 MOZ_T_BDP=$BDP dotnet DirtySocksASP.dll > $S/bench/ns-srv-$L-$SRV.log 2>&1 &
sleep 3
cd $S/$CLI; env MOZ_CLI_HIGH_JITTER=$HJ MOZ_CLI_SERVER="http://10.1.0.1:6889/#seed=b" MOZ_CLI_TRANSPORT=MZRoam MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 dotnet MozVPN_CLI.dll > $S/bench/ns-cli-$L-$SRV.log 2>&1 &
python3 $S/bench/nstest.py "$L $CLI hj=$HJ" ${T:-14}
python3 $S/bench/nsin_tail.py $S/bench/ns-srv-$L-$SRV.log
