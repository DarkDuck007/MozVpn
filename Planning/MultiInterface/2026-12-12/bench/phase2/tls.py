# tls.py host secs conns D|U iface[,iface]
import socket,ssl,sys,threading,time
host,secs,conns,mode,ifs=sys.argv[1],float(sys.argv[2]),int(sys.argv[3]),sys.argv[4],sys.argv[5].split(',')
ip=socket.gethostbyname(host); cnt={i:0 for i in ifs}; stop=False; err=[]; ctx=ssl.create_default_context()
def run(i):
    try:
        s=socket.socket(); s.setsockopt(socket.SOL_SOCKET,25,i.encode()); s.settimeout(8); s.connect((ip,443)); s=ctx.wrap_socket(s,server_hostname=host)
        s.sendall((f"GET /dl HTTP/1.1\r\nHost: {host}\r\n\r\n" if mode=='D' else f"POST /ul HTTP/1.1\r\nHost: {host}\r\nContent-Length: 99999999999\r\n\r\n").encode())
        z=b'\0'*65536; b=bytearray(1<<18)
        while not stop:
            n=s.recv_into(b) if mode=='D' else s.send(z)
            if not n: break
            cnt[i]+=n
        s.close()
    except OSError as e: err.append(f'{i}:{e}')
for i in ifs:
    for _ in range(conns): threading.Thread(target=run,args=(i,),daemon=True).start()
time.sleep(2); a=dict(cnt); t=time.time(); time.sleep(secs); b=dict(cnt); t=time.time()-t; stop=True
r={i:(b[i]-a[i])*8/1e6/t for i in ifs}
print(f"{host} TLS {mode} x{conns}: "+"  ".join(f"{i[:5]} {v:.0f}" for i,v in r.items())+f"  SUM {sum(r.values()):.0f} Mbit/s", err[:2] if err else '',flush=True)
import os; os._exit(0)
