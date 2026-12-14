import sys,os,socket,struct,threading,time
L=sys.argv[1]; n=int(os.environ.get('CONNS','8')); secs=int(os.environ.get('SECS','20'))
def conn(t=10):
    s=socket.create_connection(('127.0.0.1',26075),timeout=t); s.sendall(b'\5\1\0'); s.recv(2)
    s.sendall(b'\5\1\0\1'+socket.inet_aton('127.0.0.1')+struct.pack('>H',8000)); x=s.recv(10)
    if len(x)<2 or x[1]: raise OSError('refused')
    return s
def small():
    t=time.time(); s=conn(); s.sendall(b'POST / HTTP/1.0\r\nContent-Length: 1\r\n\r\nx'); d=b''
    while not d.endswith(b'ok'):
        b=s.recv(4096)
        if not b: break
        d+=b
    s.close(); return (time.time()-t)*1000
for _ in range(80):
    try: small(); break
    except OSError: time.sleep(.3)
else: print(L,'DID NOT CONNECT'); sys.exit()
time.sleep(1.5)
def phase(m):
    got=[0]; stop=[False]; z=b'\0'*65536; lat=[]
    def w():
        try:
            s=conn(15); s.sendall(b'GET /z HTTP/1.0\r\n\r\n' if m=='D' else b'POST / HTTP/1.0\r\nContent-Length: 99999999999\r\n\r\n')
            while not stop[0]:
                k=len(s.recv(262144)) if m=='D' else s.send(z)
                if not k: break
                got[0]+=k
            s.close()
        except OSError: pass
    for _ in range(n): threading.Thread(target=w,daemon=True).start()
    def lt():
        time.sleep(2)
        while not stop[0]:
            try: lat.append(small())
            except OSError: lat.append(9999)
            time.sleep(.2)
    threading.Thread(target=lt,daemon=True).start()
    out=[];g=0;t=time.time()
    for _ in range(secs):
        time.sleep(1); now=time.time(); out.append((got[0]-g)*8/1e6/(now-t)); g=got[0]; t=now
    stop[0]=True; lat.sort(); k=secs//4; a=out[-k:]
    print(f"{L:18s} {m} first5 {sum(out[:5])/5:5.0f} last{k} {sum(a)/k:5.0f} Mbit/s  small p50 {lat[len(lat)//2]:.0f} p90 {lat[int(len(lat)*.9)]:.0f} ms | "+' '.join(f'{x:.0f}' for x in out),flush=True)
for m in os.environ.get('SEQ','DU'): phase(m); time.sleep(2)
