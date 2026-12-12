import subprocess,time
t=time.time(); ps=[subprocess.Popen("head -c 25000000 /dev/zero | curl -s -o /dev/null --socks5-hostname 127.0.0.1:26075 -X POST -H 'Expect:' -H 'Content-Length: 25000000' --data-binary @- http://127.0.0.1:8000/",shell=True) for _ in range(4)]
[p.wait() for p in ps]; print(f"UPLOAD 100 MB {800/(time.time()-t):.1f} Mbit/s")
