# A CDN: own address, HTTP only. argv: "nows" answers WebSocket upgrades with 403.
import socket,threading,sys
nows='nows' in sys.argv
def pump(a,b):
    try:
        while (d:=a.recv(65536)): b.sendall(d)
    except OSError: pass
    for s in (a,b):
        try: s.shutdown(2)
        except OSError: pass
def serve(c,peer):
    h=b''
    while b'\r\n\r\n' not in h:
        d=c.recv(65536)
        if not d: return
        h+=d
    print(h.split(b'\r\n')[0].decode(),peer[0],flush=True)
    if nows and b'upgrade: websocket' in h.lower(): c.sendall(b'HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n'); c.close(); return
    s=socket.create_connection(('10.7.0.2',6889)); first,rest=h.split(b'\r\n',1)
    s.sendall(first+b'\r\nCF-Connecting-IP: '+peer[0].encode()+b'\r\n'+rest)
    threading.Thread(target=pump,args=(s,c),daemon=True).start(); pump(c,s)
l=socket.socket(); l.setsockopt(1,2,1); l.bind(('10.9.9.50',8080)); l.listen(64)
while True:
    c,p=l.accept(); threading.Thread(target=serve,args=(c,p),daemon=True).start()
