# Packets on c0 and how often a sleeping radio would have to wake up (a packet after more than 2 s of silence).
import socket,sys,time,struct
s=socket.socket(socket.AF_PACKET,socket.SOCK_DGRAM,socket.htons(3)); s.bind(('c0',0)); s.settimeout(.5)
end=time.time()+float(sys.argv[1]); n=u=wakes=0; last=0; at=[]; start=time.time()
while time.time()<end:
    try: d,a=s.recvfrom(65535)
    except socket.timeout: continue
    if a[1]!=0x0800: continue
    if b'\x0a\x07\x00\x02' not in (d[12:16],d[16:20]): continue
    t=time.time(); n+=1; u+= d[9]==17
    if t-last>2: wakes+=1; at.append(f"{t-start:.0f}{'u' if d[9]==17 else 't'}")
    last=t
el=time.time()-start
print(f"packets/h {n*3600/el:.0f} (udp {u*3600/el:.0f}), radio wake-ups/h {wakes*3600/el:.0f}  [{n} packets, {wakes} wake-ups in {el:.0f} s at {' '.join(at[:24])}]")
