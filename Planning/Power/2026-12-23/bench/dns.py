# dns.py serve IP PORT name=ip...   : DNS over TCP on a port other than 53 (stands in for a DoH upstream)
# dns.py proxy LISTEN_IP UP_IP PORT : UDP :53 stub that asks that upstream (stands in for warp-svc on 127.0.2.2)
import socket,struct,sys,threading,time
def rd(c,n):
    b=b''
    while len(b)<n:
        d=c.recv(n-len(b))
        if not d: raise OSError('eof')
        b+=d
    return b
if sys.argv[1]=='serve':
    t=dict(a.split('=') for a in sys.argv[4:]); s=socket.create_server((sys.argv[2],int(sys.argv[3])))
    def one(c):
        try:
            q=rd(c,struct.unpack('>H',rd(c,2))[0]); i=12; l=[]
            while q[i]: l.append(q[i+1:i+1+q[i]].decode()); i+=q[i]+1
            typ=struct.unpack('>H',q[i+1:i+3])[0]; name='.'.join(l).lower(); ip=t.get(name) if typ==1 else None
            a=q[:2]+b'\x81'+(b'\x80' if name in t else b'\x83')+struct.pack('>HHHH',1,1 if ip else 0,0,0)+q[12:i+5]
            if ip: a+=b'\xc0\x0c'+struct.pack('>HHIH',1,1,1,4)+socket.inet_aton(ip)
            c.sendall(struct.pack('>H',len(a))+a)
        except OSError: pass
        finally: c.close()
    while True: threading.Thread(target=one,args=(s.accept()[0],),daemon=True).start()
s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); s.bind((sys.argv[2],53)); t0=time.time()
def ask(q,a):
    try:
        c=socket.create_connection((sys.argv[3],int(sys.argv[4])),5); c.settimeout(5); c.sendall(struct.pack('>H',len(q))+q)
        s.sendto(rd(c,struct.unpack('>H',rd(c,2))[0]),a); ok='ok'
    except OSError as e: ok=str(e)
    print(f"{time.time()-t0:6.1f} {q[13:30]!r} {ok}",flush=True)
while True: q,a=s.recvfrom(2048); threading.Thread(target=ask,args=(q,a),daemon=True).start()
