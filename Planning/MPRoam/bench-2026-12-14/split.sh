# The downstream address dies 8 s into a 34 s download and returns after 12 s. $S: work folder with srv3/ cli3/ bench/.
export PATH=$PATH:/usr/sbin:/sbin HOME=$S/home
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up; ip netns add srv
ip link add w0 type veth peer name w1 netns srv; ip addr add 10.1.0.2/24 dev w0; ip link set w0 up
ip -n srv addr add 10.1.0.1/24 dev w1; ip -n srv addr add 10.1.0.3/24 dev w1; ip -n srv link set w1 up; ip -n srv link set lo up
tc qdisc add dev w0 root netem delay 15ms limit 20000; ip netns exec srv tc qdisc add dev w1 root netem delay 15ms rate 100mbit limit 2000
ip netns exec srv python3 $S/bench/gen.py >/dev/null 2>&1 &
cd $S/srv3; ip netns exec srv env ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_ROAM_ENABLED=true MOZ_ROAM_SEED=b MOZ_MPROAM_TCP_PORTS="993 4381 7070" dotnet DirtySocksASP.dll > $S/bench/split-srv.log 2>&1 &
sleep 4
cd $S/cli3; env MOZ_MPROAM_FORCE=stream MOZ_ROAM_DEBUG=1 MOZ_CLI_SERVER="http://10.1.0.1:6889/#seed=b&ws=/mproam&tcp=993&tcp=4381&tcp=7070&down=10.1.0.3" MOZ_CLI_TRANSPORT=MZRoam MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 dotnet MozVPN_CLI.dll > $S/bench/split-cli.log 2>&1 &
(while ! grep -aq "Down.* up via" $S/bench/split-cli.log; do sleep .2; done; sleep 10
 ip netns exec srv iptables -I INPUT -d 10.1.0.3 -j DROP; ip netns exec srv iptables -I OUTPUT -s 10.1.0.3 -j DROP; date +"   address down %T"
 sleep 12; ip netns exec srv iptables -F; date +"   address back %T") &
SEQ=D SECS=34 CONNS=4 python3 $S/bench/t.py split
grep -aE "closed:|connections per interface" $S/bench/split-cli.log | tail -12
