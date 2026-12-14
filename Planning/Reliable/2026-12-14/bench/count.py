import socket,struct,threading
s=socket.socket(); s.setsockopt(1,2,1); s.bind(('127.0.0.1',8001)); s.listen(64)
def h(c):
    n=0
    try:
        while True:
            c.sendall(b''.join(struct.pack('>Q',i) for i in range(n,n+4096))); n+=4096
    except OSError: pass
while True: threading.Thread(target=h,args=(s.accept()[0],),daemon=True).start()
