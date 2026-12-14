# Cuts the link for OUT seconds during a download. $S holds srv2/ and cli2/ (dotnet publish of server and CLI; SRV/CLI pick others)
# and bench/ with count.py and gen.py. Run: S=... OUT=24 PUBENV=X unshare -Urnm -pf --kill-child --mount-proc bash outage.sh
export PATH=$PATH:/usr/sbin:/sbin S=${S:?set S to a work folder}; export HOME=$S/home
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up; ip netns add srv
ip link add w0 type veth peer name w1 netns srv; ip addr add 10.1.0.2/24 dev w0; ip link set w0 up
ip -n srv addr add 10.1.0.1/24 dev w1; ip -n srv link set w1 up; ip -n srv link set lo up; ip route add default via 10.1.0.1
N="ip netns exec srv"; FQ="fq maxrate 20mbit limit 20000 flow_limit 1000"
for p in "" "$N"; do d=w0; [ -n "$p" ] && d=w1; $p tc qdisc add dev $d root handle 1: netem delay 10ms limit 20000; $p tc qdisc add dev $d parent 1:1 $FQ; done
$N python3 $S/bench/count.py & $N python3 $S/bench/gen.py >/dev/null 2>&1 &
cd $S/${SRV:-srv2}; $N env ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_PUBLIC_IP=10.1.0.1 $PUBENV=10.1.0.1 dotnet DirtySocksASP.dll > $S/bench/rel-srv.log 2>&1 &
sleep 4
if [ "$1" = multi ]; then shift; dotnet $S/multi/out/multi.dll "$@"; exit; fi
cd $S/${CLI:-cli2}; env MOZ_CLI_SERVER=http://10.1.0.1:6889/ MOZ_CLI_TRANSPORT=LiteNet MOZ_CLI_PUBLIC_IP=10.1.0.2 MOZ_CLI_SOCKS=26075 MOZ_CLI_HTTP=26085 dotnet MozVPN_CLI.dll > $S/bench/rel-cli.log 2>&1 &
python3 - <<'P'
import socket,struct,time,subprocess,os
UP=3+float(os.environ.get('OUT','24'))
def conn():
    s=socket.create_connection(('127.0.0.1',26075),timeout=15); s.sendall(b'\5\1\0'); s.recv(2)
    s.sendall(b'\5\1\0\1'+socket.inet_aton('127.0.0.1')+struct.pack('>H',8001)); h=s.recv(4,256); assert len(h)==4 and h[1]==0; s.recv({1:6,4:18}[h[3]],256); return s
for _ in range(60):
    try: s=conn(); break
    except Exception: time.sleep(.3)
s.settimeout(60); buf=b''; want=0; t0=time.time(); cut=back=False; bad=0; last=t0; total=0
def link(args): subprocess.run('tc qdisc change dev w0 root handle 1: netem delay 10ms limit 20000 '+args,shell=True,check=True)
try:
  while time.time()-t0<UP+25:
    t=time.time()-t0
    if t>3 and not cut: cut=True; link('loss 100%'); subprocess.run('ip netns exec srv tc qdisc change dev w1 root handle 1: netem delay 10ms limit 20000 loss 100%',shell=True,check=True); print('link down at %.1fs, %d bytes so far'%(t,total))
    if t>UP and not back: back=True; link('loss 0%'); subprocess.run('ip netns exec srv tc qdisc change dev w1 root handle 1: netem delay 10ms limit 20000 loss 0%',shell=True,check=True); print('link up at %.1fs'%t)
    s.settimeout(1)
    try: d=s.recv(65536)
    except socket.timeout: continue
    if not d: print('stream closed at %.1fs'%(time.time()-t0)); break
    total+=len(d); buf+=d; k=len(buf)//8
    if k:
        v=struct.unpack('>%dQ'%k,buf[:k*8]); buf=buf[k*8:]
        for x in v:
            if x!=want:
                bad+=1
                if bad<=3: print('CORRUPT at %.1fs: expected %d got %d (gap %d bytes)'%(time.time()-t0,want,x,(x-want)*8))
            want=x+1
except OSError as e: print('error',e,'at %.1fs'%(time.time()-t0))
print('total',total,'mismatches',bad)
up=t0+UP
s.close()
while time.time()<up: time.sleep(.1)
if not back: link('loss 0%'); subprocess.run('ip netns exec srv tc qdisc change dev w1 root handle 1: netem delay 10ms limit 20000 loss 0%',shell=True,check=True); print('link up at %.1fs'%(time.time()-t0)); up=time.time()
for _ in range(60):
    a=time.time()
    try:
        n=conn(); n.settimeout(5); d=n.recv(8,256); assert d==bytes(8),d; print('new stream delivers data %.1fs after the link came back'%(time.time()-up)); break
    except Exception as e: last=repr(e); time.sleep(.2)
else: print('new stream fails',last)
n.close(); time.sleep(float(os.environ.get("SETTLE","12")))
def tx(): return int(open('/sys/class/net/w0/statistics/rx_bytes').read())
a=tx(); time.sleep(3); print('idle traffic after closing: %d B/s'%((tx()-a)/3))
P
grep -aE "Closed|connected|Recon|Disconnect|Peer con|LiteNetError|Internal server|Starting udp|socks5://" $S/bench/rel-cli.log | head -${LINES_:-30}; echo "-- server:"; grep -aE "Closed|Peer|exception" $S/bench/rel-srv.log | tail -12
