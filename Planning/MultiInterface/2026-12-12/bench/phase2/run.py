#!/usr/bin/env python3
# run.py label [host=oc1|de2] [cli=dir] [hj=0|1] [paths=all|w|c] [force=stream|udp] [d=secs] [u=secs] [n=conns] [lat=1] [proto=mpr|mzr] [env=K:V,...]
import os,sys,subprocess,time,socket,threading,signal,struct
B='/tmp/claude-1000/s/790579952006/scratchpad'; W='wlan1'; C='enx3e47d133e76b'
a=dict(x.split('=',1) for x in sys.argv[2:]); lab=sys.argv[1]
host={'oc1':'oc1.realiteam.art','de2':'de2.realiteam.art'}[a.get('host','oc1')]
ip={'oc1':'168.110.52.213','de2':'130.61.42.12'}[a.get('host','oc1')]
e=dict(os.environ,MOZ_CLI_TRANSPORT='MZRoam',MOZ_CLI_SOCKS='26075',MOZ_CLI_HTTP='26085',MOZ_ROAM_DEBUG='1',MOZ_CLI_HIGH_JITTER=a.get('hj','0'))
r='seed=moztest-seed-77'
if a.get('proto','mpr')=='mpr': r+=f'&ws=wss://{host}/mproam'+('&tcp=26993' if a.get('tcp','0')=='1' else '')
e['MOZ_CLI_SERVER']=f'http://{ip}:26889/#{r}'
p=a.get('paths','all'); e['MOZ_PATHS']='all'
if p=='w': e['MOZ_PATHS_EXCLUDE']=C
if p=='c': e['MOZ_PATHS_EXCLUDE']=W
if 'force' in a: e['MOZ_MPROAM_FORCE']=a['force']
for kv in filter(None,a.get('env','').split(',')): k,v=kv.split(':',1); e[k]=v
log=open(f'{B}/bench/cli-{lab}.log','w')
cli=subprocess.Popen(['dotnet',f"{B}/{a.get('cli','cli0')}/MozVPN_CLI.dll"],env=e,stdout=log,stderr=log,stdin=subprocess.DEVNULL)
def conn(t=10):
    s=socket.create_connection(('127.0.0.1',26075),timeout=t); s.sendall(b'\5\1\0'); s.recv(2)
    s.sendall(b'\5\1\0\1'+socket.inet_aton('127.0.0.1')+struct.pack('>H',28000)); x=s.recv(10)
    if len(x)<2 or x[1]: raise OSError('socks refused')
    return s
def small():
    t=time.time(); s=conn(); s.sendall(b'POST / HTTP/1.0\r\nContent-Length: 1\r\n\r\nx'); d=b''
    while True:
        b=s.recv(4096)
        if not b: break
        d+=b
        if d.endswith(b'ok'): break
    s.close(); return (time.time()-t)*1000
ok=False
for _ in range(60):
    try: small(); ok=True; break
    except OSError: time.sleep(.4)
def dev():
    r={}
    for l in open('/proc/net/dev').read().splitlines()[2:]:
        n,d=l.split(':'); d=d.split(); r[n.strip()]=(int(d[0]),int(d[8]))
    return r
def cpu():
    f=open(f'/proc/{cli.pid}/stat').read().rsplit(')',1)[1].split(); return (int(f[11])+int(f[12]))/100
def phase(m,secs,n):
    got=[0]; stop=[False]; alive=[0]
    def w():
        try:
            s=conn(15); z=b'\0'*65536; alive[0]+=1
            s.sendall(b'GET /z HTTP/1.0\r\n\r\n' if m=='D' else b'POST / HTTP/1.0\r\nContent-Length: 99999999999\r\n\r\n')
            while not stop[0]:
                k=len(s.recv(262144)) if m=='D' else s.send(z)
                if not k: break
                got[0]+=k
            s.close()
        except OSError as x: pass
        if not stop[0]: alive[0]-=1
    for _ in range(n): threading.Thread(target=w,daemon=True).start()
    out=[];ws=[];cs=[];lat=[]
    def L():
        time.sleep(3)
        while not stop[0]:
            try: lat.append(small())
            except OSError: lat.append(9999)
            time.sleep(.15)
    if a.get('lat'): threading.Thread(target=L,daemon=True).start()
    g=0;d=dev();c0=cpu();t=time.time(); ix=0 if m=='D' else 1
    for i in range(secs):
        time.sleep(1); now=time.time(); dt=now-t; t=now; g1=got[0]; d1=dev()
        out.append((g1-g)*8/1e6/dt); ws.append((d1[W][ix]-d[W][ix])*8/1e6/dt); cs.append((d1[C][ix]-d[C][ix])*8/1e6/dt); g=g1; d=d1
    stop[0]=True; k=3; avg=lambda x: sum(x[k:])/max(1,len(x[k:]))
    lat.sort()
    print(f"{lab:26s} {m} AVG {avg(out):5.0f}  (wifi {avg(ws):4.0f} + cell {avg(cs):4.0f} wire)  min {min(out[k:]):4.0f}  cpu {(cpu()-c0)/secs*100:3.0f}%  alive {alive[0]}/{n}"+(f"  lat p50 {lat[len(lat)//2]:.0f} p90 {lat[int(len(lat)*.9)]:.0f} max {lat[-1]:.0f}" if lat else '')+"  | "+' '.join(f'{x:.0f}' for x in out),flush=True)
try:
    if not ok: print(lab,'DID NOT CONNECT')
    else:
        if a.get('lat'): l=sorted(small() for _ in range(15)); print(f"{lab:26s} idle latency p50 {l[7]:.0f} p90 {l[13]:.0f} ms")
        n=int(a.get('n','8'))
        for m in a.get('seq','DU'):
            s=int(a.get('d' if m=='D' else 'u','10'))
            if s: phase(m,s,n); time.sleep(float(a.get('gap','1')))
finally:
    cli.terminate()
    try: cli.wait(5)
    except Exception: cli.kill(); print('cli had to be killed')
