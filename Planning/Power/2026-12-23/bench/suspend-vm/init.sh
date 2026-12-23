#!/bin/bash
export PATH=/usr/bin:/usr/sbin HOME=/root DOTNET_CLI_TELEMETRY_OPTOUT=1 TERM=dumb; mount -t proc p /proc; mount -t sysfs s /sys; mount -t tmpfs t /run; mount -t tmpfs t /tmp
exec > /dev/ttyS0 2>&1 < /dev/null; echo 1 > /proc/sys/kernel/printk
modprobe virtio_net; modprobe tun; sleep .3; N=$(ls /sys/class/net | grep -v lo | head -1); ip link set lo up
netup(){ ip link set $N up; ip addr replace 11.7.0.9/24 dev $N; ip route replace default via 11.7.0.2; }; netup
el(){ printf "%.1f" $(echo "$(cut -d' ' -f1 /proc/uptime)-$1" | bc); }; now(){ cut -d' ' -f1 /proc/uptime; }
echo "nameserver 127.0.2.2" > /etc/resolv.conf; B=/bench; cd /tmp
python3 $B/dns.py proxy 127.0.2.2 12.9.9.53 4443 > /tmp/dns & 
for k in $(seq 60); do curl -s -m 1 -o /dev/null http://11.7.0.2:6889/version && break; sleep .5; done
(cd $B/$CLI; MOZ_CLI_STUN=stun.test:3478,stun2.test:3478 MOZ_CLI_SERVER="$LINE" MOZ_CLI_TRANSPORT=$T MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 exec dotnet MozVPN_CLI.dll) 2>&1 | python3 $B/stamp.py > /tmp/client &
for k in $(seq 100); do curl -s -m 2 -o /dev/null --socks5-hostname 127.0.0.1:26075 http://12.9.9.9:8000/hi && break; sleep .2; done
dotnet $B/cfg/cfgtool.dll /dotnet/dotnet $B/sb/sing-box 26075 15353 11.7.0.2 http://moz.test:6889/ > /tmp/sb.json
(sleep 10000 | sh $B/sb/moz-tun-run.sh 15353 0 $B/sb/sing-box run -c /tmp/sb.json > /tmp/sb 2>&1) &
for k in $(seq 80); do grep -q "sing-box started" /tmp/sb && break; sleep .1; done; sleep 1
get(){ [ "$(curl -s -m ${1:-3} -o /dev/null -w '%{http_code}' http://12.9.9.9:8000/hi)" = 200 ]; }
get && echo "RESULT [$NAME] works through the tunnel at start" || { echo "RESULT [$NAME] does not work at start"; tail -n 6 /tmp/client; tail -n 6 /tmp/sb; tail -n 3 /tmp/dns; }
clocks(){ python3 -c "import time;print(abs(round(time.clock_gettime(time.CLOCK_BOOTTIME)-time.clock_gettime(time.CLOCK_MONOTONIC),1)))"; }
sleep 4
for s in ${SLEEPS//,/ }; do
 curl -s -m 200 --limit-rate 1000 -o /dev/null http://12.9.9.9:8000/ & D=$!   # something open while it falls asleep
 sleep 1; c0=$(clocks); ip link set $N down; rtcwake -m mem -s $s > /dev/null 2>&1; c1=$(clocks); sleep ${WIFI:-4}; netup; t=$(now); r=
 while [ $(echo "$(now)-$t < 45" | bc) = 1 ]; do get 2 && { r=$(el $t); break; }; sleep .2; done
 echo "RESULT [$NAME] suspended $(echo "$c1-$c0"|bc) s, network back ${WIFI:-4} s after waking: $([ -n "$r" ] && echo "works again after $r s" || echo "STUCK for 45 s")"
 kill $D 2>/dev/null; sleep 3
done
grep -aE "econnect|session|Connected|asleep|giving|failed|resolve" /tmp/client | cut -c1-170 | tail -n 12 | sed "s/^/LOG [$NAME] /"
sync; echo o > /proc/sysrq-trigger; sleep 5
