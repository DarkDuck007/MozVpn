# env: T LINE CLI SRV RATE DLY POLICE  -> download, upload, small requests; client CPU per MB
export PATH=$PATH:/usr/sbin HOME=$S/home DOTNET_CLI_TELEMETRY_OPTOUT=1
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up
ip netns add srv; V="ip netns exec srv"
ip link add c0 type veth peer name s0 netns srv
ip addr add 11.7.0.9/24 dev c0; ip link set c0 up; ip route add default via 11.7.0.2
$V ip link set lo up; $V ip addr add 11.7.0.2/24 dev s0; $V ip link set s0 up; $V ip route add default via 11.7.0.9
for a in 12.9.9.7 12.9.9.8 12.9.9.9; do $V ip addr add $a/32 dev lo; done
lim=$(( ${RATE:-200} * ${DLY:-20} / 4 + 100 ))
tc qdisc add dev c0 root netem delay ${DLY:-20}ms rate ${RATE:-200}mbit limit $lim; $V tc qdisc add dev s0 root netem delay ${DLY:-20}ms rate ${RATE:-200}mbit limit $lim
L=$S/logs/tput_$NAME; $V python3 $S/gen.py 12.9.9.9 & $V python3 $S/stun.py 12.9.9.7 12.9.9.8 > $L.stun &
cd $S/${SRV:-server}; $V env ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_PUBLIC_IP=11.7.0.2 MOZ_ROAM_ENABLED=true MOZ_ROAM_SEED=benchseed MOZ_MPROAM_TCP_PORTS="993 4381" dotnet DirtySocksASP.dll > $L.server 2>&1 & SP=$!
for k in $(seq 80); do $V curl -s -m 1 -o /dev/null http://11.7.0.2:6889/version && break; sleep .25; done
cd $S/${CLI:-cli}
env MOZ_CLI_STUN=12.9.9.7:3478,12.9.9.8:3478 MOZ_CLI_SERVER="${LINE:-http://11.7.0.2:6889/}" MOZ_CLI_TRANSPORT=${T:-LiteNet} MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 $XENV dotnet MozVPN_CLI.dll > $L.client 2>&1 & C=$!
P="--socks5-hostname 127.0.0.1:26075"; U=http://12.9.9.9:8000
for k in $(seq 100); do curl -s -m 2 -o /dev/null $P $U/hi && break; sleep .1; done; sleep 6
cpu(){ awk '{print $14+$15}' /proc/$C/stat; }; sc(){ awk '{print $14+$15}' /proc/$(pgrep -f DirtySocksASP.dll | tail -1)/stat; }
c0=$(cpu); s0=$(sc); w=0; for i in $(seq 40); do sleep .15; curl -s -m 5 -o /dev/null -w '%{time_total}\n' $P $U/hi; done | sort -n > $L.small; c1=$(cpu)
d=$(curl -s -m 8 -o /dev/null -w '%{size_download}' $P $U/); c2=$(cpu)
head -c 400000000 /dev/zero | curl -s -m 8 -o /dev/null -w '%{size_upload}' $P -H 'Expect:' --data-binary @- $U/up > $L.up; c3=$(cpu)
p=; for i in 1 2 3 4 5 6 7 8; do curl -s -m 6 -o /dev/null -w '%{size_download}\n' $P $U/ >> $L.par & p="$p $!"; done; wait $p; c4=$(cpu); s4=$(sc)
sleep 1; echo "[$NAME] small median $(awk 'NR==20{printf "%.0f",$1*1000}' $L.small) p90 $(awk 'NR==36{printf "%.0f",$1*1000}' $L.small) ms ($(( (c1-c0)*10/40 )) ms cpu each) | down $((d*8/8000000)) Mbit ($((d?(c2-c1)*10000000/d:0)) ms/MB) | up $(( $(cat $L.up)*8/8000000 )) Mbit | 8 parallel $(awk '{s+=$1}END{printf "%.0f",s*8/6e6}' $L.par) Mbit | cpu client $(( (c4-c0)*10 )) server $(( (s4-s0)*10 )) ms"
rm -f $L.par
