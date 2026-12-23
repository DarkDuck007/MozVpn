# server: push.py serve GAPS... : one connection, a line at each gap. client: push.py read: latency of every line through SOCKS.
import socket,sys,time,struct
if sys.argv[1]=='serve':
    l=socket.socket(); l.setsockopt(1,2,1); l.bind(('0.0.0.0',8077)); l.listen()
    while True:
        c,_=l.accept(); c.setsockopt(6,1,1); c.recv(1)
        try:
            for g in sys.argv[2:]:
                time.sleep(float(g)); c.sendall(f"{time.time():.4f}\n".encode())
        except OSError: pass
        c.close()
s=socket.create_connection(('127.0.0.1',26075)); s.sendall(b'\5\1\0'); s.recv(2)
s.sendall(b'\5\1\0\1'+socket.inet_aton('127.0.0.1')+struct.pack('>H',8077)); f=s.makefile('rb'); h=f.read(4); f.read({1:6,4:18}.get(h[3]) or f.read(1)[0]+2); s.sendall(b'x'); r=[]
try:
    for line in f: r.append((time.time()-float(line))*1000)
    print("push latency ms:",' '.join(f"{x:.0f}" for x in r),"(closed in order)",flush=True)
except OSError as e: print("push latency ms:",' '.join(f"{x:.0f}" for x in r),"then",e,flush=True)
