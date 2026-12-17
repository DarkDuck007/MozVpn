# Minimal RFC 3489/5389 binding responder on several addresses; logs each request.
import socket,struct,select,sys
ss=[]
for ip in sys.argv[1:]:
    s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); s.bind((ip,3478)); ss.append(s)
n=0
while True:
    for s in select.select(ss,[],[])[0]:
        d,a=s.recvfrom(2048)
        if len(d)<20: continue
        n+=1; print("STUN",n,a,flush=True)
        ip=socket.inet_aton(a[0]); magic=d[4:8]
        at=struct.pack('>HHBBH',1,8,0,1,a[1])+ip
        x=struct.pack('>HHBBH',0x20,8,0,1,a[1]^struct.unpack('>H',magic[:2])[0])+bytes(p^q for p,q in zip(ip,magic))
        s.sendto(struct.pack('>HH',0x101,len(at+x))+d[4:20]+at+x,a)
