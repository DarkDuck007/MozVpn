set -e; export PATH=$PATH:/usr/sbin HOME=/tmp/claude-1000/s/491028523466/scratchpad/bench/home DOTNET_CLI_TELEMETRY_OPTOUT=1; S=/tmp/claude-1000/s/491028523466/scratchpad; mkdir -p $HOME
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up
ip netns add srv
for x in "w 1 100 ${W:-delay 5ms rate 50mbit}" "c 2 200 ${C:-delay 30ms rate 20mbit}"; do set -- $x; n=$1; i=$2; m=$3; shift 3
 ip link add ${n}0 type veth peer name ${n}1 netns srv
 ip addr add 10.$i.0.2/24 dev ${n}0; ip link set ${n}0 up
 ip -n srv addr add 10.$i.0.1/24 dev ${n}1; ip -n srv link set ${n}1 up
 ip route add default via 10.$i.0.1 dev ${n}0 metric $m
 tc qdisc add dev ${n}0 root netem $* limit 300; ip netns exec srv tc qdisc add dev ${n}1 root netem $* limit 300
done
ip -n srv link set lo up; ip -n srv addr add 10.9.9.9/32 dev lo
ip netns exec srv python3 $S/bench/gen.py & 
cd $S/${SRV:-server}; ip netns exec srv env ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_ROAM_ENABLED=true MOZ_ROAM_SEED=benchseed MOZ_MPROAM_TCP_PORTS="993 4381 7070" MOZ_ROAM_DEBUG=1 dotnet DirtySocksASP.dll > $S/bench/server.log 2>&1 &
sleep 4
cd $S/cli; R="seed=benchseed"; [ "$PROTO" = mpr ] && R="$R&ws=/mproam&tcp=993&tcp=4381&tcp=7070&rotate=${ROT:-30-120}"
[ -n "$PRE" ] && eval "$PRE"
env MOZ_CLI_HIGH_JITTER=$HJ MOZ_PATHS=$PATHS MOZ_PATHS_EXCLUDE=$EXCL MOZ_CLI_SERVER="http://10.9.9.9:6889/#$R" MOZ_CLI_TRANSPORT=MZRoam MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 MOZ_ROAM_DEBUG=1 dotnet /tmp/claude-1000/s/491028523466/scratchpad/livecli/out/livecli.dll > $S/bench/client.log 2>&1 &
for k in $(seq 40); do curl -s -m 2 -o /dev/null --socks5-hostname 127.0.0.1:26075 -r 0-0 -X POST -d x http://127.0.0.1:8000/ && break; sleep .5; done
[ -n "$EV" ] && (eval "$EV") &
python3 $S/bench/sample.py ${T:-15} ${P:-4}
