# one line per second: download rate seen by curl's file-less reader and per-interface wire rate
import sys,time,subprocess,threading
secs=int(sys.argv[1]); par=int(sys.argv[2]); got=[0]
import os
if os.environ.get('LAT'):
    time.sleep(5); t=[]
    for _ in range(30):
        a=time.time(); subprocess.run(['curl','-s','-o','/dev/null','--socks5-hostname','127.0.0.1:26075','-X','POST','-d','x','http://127.0.0.1:8000/']); t.append((time.time()-a)*1000); time.sleep(.05)
    t.sort(); print(f'LAT p50 {t[15]:.0f} ms  p90 {t[27]:.0f} ms')
ps=[subprocess.Popen(['curl','-sN','--socks5-hostname','127.0.0.1:26075','http://127.0.0.1:8000/z'],stdout=subprocess.PIPE) for _ in range(par)]
def rd(p):
    while True:
        b=p.stdout.read1(1<<16)
        if not b: break
        got[0]+=len(b)
for p in ps: threading.Thread(target=rd,args=(p,),daemon=True).start()
def dev():
    r={}
    for l in open('/proc/net/dev').read().splitlines()[2:]:
        n,d=l.split(':'); r[n.strip()]=int(d.split()[0])
    return r
l=got[0]; d=dev(); out=[]
for i in range(secs):
    time.sleep(1); n=got[0]; e=dev()
    mb=(n-l)*8/1e6; out.append(mb)
    print(f"{i+1:3d}s app {mb:6.1f}  w0 {(e.get('w0',0)-d.get('w0',0))*8/1e6:6.1f}  c0 {(e.get('c0',0)-d.get('c0',0))*8/1e6:6.1f} Mbit/s",flush=True)
    l,d=n,e
t=out[5:]; print(f"AVG(after 5s) {sum(t)/max(1,len(t)):.1f} Mbit/s; alive={sum(p.poll() is None for p in ps)}/{par}")
for p in ps: p.kill()
